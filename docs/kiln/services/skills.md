# kiln.skills: the game's skill tree for mods, and Kiln talent trees

Two ways for a mod to add talents:

- **A. Nodes in the game's own skill tree.** The game's skill-tree screen draws them, the game's skill points pay for
  them, and the game runs their effects. New nodes and links go into the game's `SkillTreeResource`, with texts per
  language, icons, effects (the program and config values of an existing node, Kiln programs, buffs and perks through
  kiln.gamedata) and ability unlocks. The game has **256 native unlock slots and 100 level slots**. Kiln stores extra
  unlocks as **shadow nodes**. The game's SKILLS page has room for 256 nodes in total, including shadow nodes; since
  0.2.0-dev.33 Kiln's `skills.page_overflow` [shows up to 4096](#order-and-the-caps) on the clients it is qualified for.
  Since 0.2.0-dev.32.37
  (kiln#236) a mod also **edits the game's own nodes in place** (moves, re-links, re-costs, gives levels or another effect,
  hides them; [below](#editing-the-games-own-nodes-since-020-dev3237)) and can start **a section of its own** on the same
  SKILLS page ([entry nodes](#a-mod-section-on-the-skills-page-entry-nodes-since-020-dev3237)). Since 0.2.0-dev.33.4
  (kiln#283) it also moves, recolours, retexts and hides the page's spec labels, adds its own, and gives nodes or a
  whole section their own colour ([below](#the-skills-pages-labels-and-node-colours-since-020-dev334)).
- **B. Kiln talent trees.** A whole new tree that doesn't touch the game's: nodes on a grid, links, costs, levels,
  icons, texts and effects (attributes, buffs, game-node effects, programs, abilities, code). Its points are its own
  or a share of the game's. Kiln keeps each character's unlocks in its carried data (they follow the character between
  worlds, like the game's own skill nodes; [character-data.md](character-data.md)) and draws the tree as a screen in the
  game's look, opened from the pause menu or a key.

Evidence and layouts: `docs/re/abilities.md` §4 "Expanding the skill tree".

Since 0.2.0-dev.32.16, the screen's records map is read at the offsets captured from this build's own screen code.
Shadow-node screen writes also require captures of all three record bytes (level, low bits and unlocked). If a write
capture is missing, Kiln leaves the screen records alone and logs why; it does not disable the shadow table, tree
expansion, login guard or the read-only client view for that writer-only value. Native-list level reads and reset
snapshots use the reflected `UnlockedSkillNodes.knownSkillNodes` and `unlockLevel` fields and their lengths, rather than
compiled offsets or snapshot sizes. Missing reflection disables only those observations and is logged.

| Layer | Where |
|---|---|
| Symbols | `sigdb/symbols/server.d/skills.json` (shared by the client), client overlay `client.d/skills.json` (the screen) |
| C table | `native/services/skills/kiln_skills.h` (`kiln.skills` v1) |
| Native | `native/services/skills/` → `kiln/services/kiln-skills.dll` (`skills.cpp` service and hooks, `tree.cpp` the resource builder, `shadow.cpp` the shadow table) |
| Managed | `managed/services/Kiln.Skills/` → `kiln/host/Kiln.Skills.dll` (`GameTree`, `Skills`, `TalentTree`, ...; started by Kiln: `Kiln.SkillsStartup`) |
| Test | `mods/tests/skills-test/` (PASS / FAIL lines; fresh boot 55/0 with `shadownet.py`, the fake client for the client sync) |
| Sample | `mods/samples/SkillTreeSample/` (two nodes in the game's tree, the Kiln tree "Ember Arts"); `mods/samples/TalentLoadout/` (`ClientSkills.Unlock` and `ResetAll`, hosted worlds only; since 0.2.0-dev.32.9, mod API 0.2.37) |

The cost of the game's own nodes is also a registry field since 0.2.0-dev.32: `skills.cost` of `game:skill_<node id>`
([registries/skills.md](../modding/registries/skills.md)), with the nodes' levels, kind, class and unlocked ability
read-only. The nodes a mod adds here are not registry entries; their definition holds their cost.

## A. The game's own tree

### Data: `skills/*.json` in the mod folder
```json
{ "format": 1,
  "gameTree": { "nodes": [
    { "guid": "3e2f6a1b-7c48-4d95-a1e3-5b9c0d7e8f21", "name": "mymod_ember_ward",
      "type": "Attribute", "class": "Mage", "like": "0xcfa5985b", "from": ["0xcfa5985b"], "offset": [170, -40],
      "cost": 1, "configs": { "0x0a0c87e7": 2 },
      "texts": { "en": { "name": "Ember Ward", "description": "+2 Intelligence." }, "de": { "name": "Glutwehr" } } },
    { "guid": "4f307b2c-8d59-4ea6-b2f4-6cad1e8f9032", "name": "mymod_emberheart", "class": "Mage",
      "like": "0xa598792e", "maxLevel": 3, "from": ["mymod_ember_ward"], "offset": [150, 0], "cost": 1 } ] } }
```
kiln-skills.dll reads these files natively at boot, for every mod in the load order (the profile's mods, or the
`kiln/mods` drop-ins), before any world exists.

| Field | Meaning |
|---|---|
| `guid` | fixed; the node id is FNV-1a-32 of its 16 bytes (the game's own `SkillNodeId` rule). Never change a released one: saves keep the id |
| `name` | debug name; other Kiln nodes refer to the node by it |
| `type` | `PassiveSkill`, `Attribute`, `ActiveSkill`; default: the like node's. `Root` (since 0.2.0-dev.33.19): a mod section's own start, see [a mod's own root](#a-mods-own-root-a-sections-start-at-the-inner-ring-kiln355-since-020-dev3319) |
| `class` | `Warrior`, `Mage`, `Ranger`, `Neutral` (the screen's colour); default: the like node's |
| `position` / `near` + `offset` | absolute tree units (the game's tree spans about 1700..6500), or relative to a node (default: the first `from` node, offset `[140, 0]`) |
| `from` / `to` | links into / out of the node. A node is a game node's `"0x<id>"`, a node GUID, or a Kiln node's name. The game unlocks along links in both directions |
| `bidirectional` | the link flag the game stores (all 312 game links have it false) |
| `cost`, `maxLevel` | skill points (per level); `maxLevel` 0 = one unlock, 1..7 = levels (the game keeps a level in 3 bits). Default: the like node's |
| `like` | a node whose effect to copy: its `impactReference` program, config values and tooltip values, icons and (without `texts`) texts. Write your `texts` for what that node does: `0xcfa5985b` sits among the Mage nodes but its AttributeReference is Intelligence (`2609852d-…`), so a node copied from it raises Intelligence |
| `program` | another ImpactProgram (a Kiln program from tools/impact, or a game one) |
| `configs` / `scales` | `{"0x<configId>": number}`: number configs (Float, Sint32, Uint32, Bool) of the like node, or scale factors of its scaled configs. The tooltip value paired with a config follows |
| `tooltipValues` | Replace `%k` in the node's own description and per-level line. [Show a level total](#showing-a-level-total-without-adding-an-effect) without a donor or program. |
| `texts` | per language `{name, description, perLevel}`; also `displayName` / `description` for every language. Kiln hands them to the game's loca through kiln.content (`kc_nc_set_texts`); without it, the like node's texts show |
| `icon` / `iconFile` | The learned picture, also shown before learning unless you give a second picture. Use a UiTexture GUID or a PNG relative to the mod folder. |
| `iconInactive` / `iconInactiveFile` | Since 1.0, a separate UiTexture GUID or PNG to show before learning the node. Supply a grey picture if you want it grey. |
| `unlocksAbility` | the `Ability_*` item GUID the node unlocks (`activeSkillUnlockRef`; its ItemId follows) |
| `refs` | `{"0x<configId>": "<GUID>"}`: GUID configs of the effect (since 0.2.0-dev.32.37): an attribute node's AttributeReference `0x36f0ee47` (which attribute it raises), a BuffType or template reference (`0x893d42c6` kinds) |
| `attribute` / `amount` | shorthands (since 0.2.0-dev.32.37): `attribute` is `refs` `0x36f0ee47` (Strength, Constitution, Intelligence, Spirit, Dexterity, Endurance by name, any other attribute by its GUID); `amount` is `configs` `0x0a0c87e7`. Without `like` or `program`, `attribute` makes the node an attribute node: the game's attribute-node program `937e39f4` (its effect copied from a game node that has both configs) |
| `entry` | `true`: a mod section's start (since 0.2.0-dev.32.37): the node needs no link. See [entry nodes](#a-mod-section-on-the-skills-page-entry-nodes-since-020-dev3237) |

Kiln's code way is `GameTree.Define(new GameNodeDefinition { ... })` (same fields: `References`, `Attribute`, `Amount`,
`Entry`, `TooltipValues`), or `GameTree.DefineJson(json)`.

Set `IconInactive` or `IconInactiveFile` on a `GameNodeDefinition` or `GameNodeEdit`. For example, pair
`"iconFile": "icons/ember.png"` with `"iconInactiveFile": "icons/ember-grey.png"`. In a boot block or data pack
both paths start at the mod folder. In a direct call to `GameTree.Define` or `GameTree.Edit`, use absolute paths
or paths from the Kiln folder. Supply a valid game or registered texture when using a GUID.

If the client cache cannot serve a PNG or a registered GUID when the tree is built, that slot keeps the corresponding
picture from `like` (or the original node for an edit). With no donor that slot stays empty. Kiln passes through game
textures. It cannot tell a mistyped, unregistered GUID from a game's own texture. `GameTree.ReadBase()` reports the
original `Icon` and `IconInactive` GUIDs. On a server, `GameTree.Dump()` includes both GUIDs in the loaded tree.
PNGs are served locally on clients, so the server's pictures can differ. The two slots have been tested on a
sample tree. Their appearance on the game's SKILLS page still needs a client check.

The client chooses the picture locally. With a 33.x server a 1.0 client can show both pictures. A 33.x client
uses the one picture on an added node and refuses an edit containing an unknown key, even with a 1.0 server.
Keep edits that change the tree layout separate when supporting older installs. The usual layout checks still apply.

New config values that the like node doesn't have (e.g. a `BuffType` pointing at a kiln.gamedata buff clone) go
through kiln.gamedata's `skills` section on the new node's `0x` id. Its registry reads the expanded resource.

Since 0.2.0-dev.32 the skills registry adds nodes through this service too: a registry entry add (`Skills.AddLike(id, like, links,
...)`, a data pack's `{"registry": "skills", "entry": "add", ...}`) is a node definition here (`like` the game node, `from` its links,
`cost`), under the entry's stable GUID (its node id FNV-1a of it), built into the tree the next world reads like any other node.
It is its mod's node (the native slots go by mod) and is never in the cache of code definitions: the registry defines it again at
every start, so a node its mod no longer adds is gone (`define`'s `{"mod", "cache": false, "nodes"}`). A link the registry adds
between two game nodes (`skills.links` of a game node, at the start) is a link definition here (`define`'s `{"mod", "cache":
false, "links": [{"from": "0x<id>", "to": "0x<id>"}]}`: one more link record, in `from`'s outgoing and `to`'s incoming list; a
document's links replace its owner's earlier ones; a pair linked already stays as it is), built into the tree the next world
reads. A link the registry takes away is no definition: the registry writes both nodes' lists in the world's tree.

### Showing a level total without adding an effect

When your mod handles the effect, omit `like`, `program` and `attribute`. Give the node its own text and
one `tooltipValues` entry per `%k`. This three-level entry previews 4% at 0/3 and shows 4%, 8% and 12%
as the player buys levels. The line below the description keeps showing 4% per level.

```json
{ "format": 1, "gameTree": { "nodes": [
  { "guid": "b659ac6b-7ab5-448a-be69-df13151e07ff", "name": "rune_edge",
    "position": [7000, 4300], "entry": true, "cost": 1, "maxLevel": 3,
    "texts": { "*": { "name": "Rune Edge",
      "description": "Melee damage while Spellblade is active increases by <b>%k</b>.",
      "perLevel": "%k melee damage per level" } },
    "tooltipValues": [{ "perLevel": 0.04, "format": "percent" }] }
] } }
```

Use `{"perLevel": 1, "format": "integer"}` for 1, 2 and 3. Percent takes a fraction and rounds the
total to a whole percent. Each translated description and per-level line can be static or use the whole list
in order. Kiln starts at the first value again on each line. An explicit `like` still copies the donor's effect.

In C#, set `GameNodeDefinition.TooltipValues` to `[(0.04, GameNodeTooltipFormat.Percent)]`.
Check the client capability `skills.tooltip_values` (`SkillTreeCanvas.TooltipValuesCapability`) for level
updates. If it is off and custom text is available, the description keeps the level-one preview.

### Editing the game's own nodes (since 0.2.0-dev.32.37)
kiln#236 (cykel-far's Spellblade rework): re-lay out a whole branch of the game's tree and keep the game's own drawing,
unlock, refund and save. An edit changes a node of the game's tree **in Kiln's copy of the resource**, the same expanded
`SkillTreeResource` the nodes above go into: the game's own bytes never change, and every world (and every Kiln client)
builds its tree from the edited copy, so the SKILLS page draws the node where the edit put it, with its new links, cost,
levels, texts and icon, and draws no hidden node and no removed link.

```json
{ "format": 1,
  "gameTree": {
    "edits": [
      { "node": "0x81d8b64f", "position": [3047, 4256], "links": ["0xd9c5f716"], "maxLevel": 3, "cost": 2 },
      { "node": "0xcfa5985b", "attribute": "Strength", "amount": 2, "displayName": "Spellblade Edge", "description": "+2 Strength." },
      { "node": "0xbb3cba58", "hidden": true } ] } }
```
```csharp
GameTree.Edit(0x81d8b64f, n => { n.Position = (3047, 4256); n.Links = [0xd9c5f716]; n.MaxLevel = 3; n.Cost = 2; });
GameTree.Edit(new GameNodeEdit(0xcfa5985b) { Texts = ... }.SetAttribute(TalentAttributes.Strength, 2));
GameTree.Hide(0xbb3cba58);
foreach (var e in GameTree.Edits) Log.Info($"{e.DisplayName} 0x{e.Node:x8}: {e.State} {e.Error}");
```

| Field (C# `GameNodeEdit`) | What |
|---|---|
| `node` (`Node`) | the game node's `"0x<id>"`. A node a mod adds changes through its own definition (refused here) |
| `position` / `move` (`Position`, `Move`) | its new place in tree units, or moved by `[dx, dy]` (after other mods' moves). Kiln nodes placed `near` it follow |
| `cost` (`Cost`) | skill points, 0..65535 (per level for a node with levels) |
| `maxLevel` (`MaxLevel`) | 0 = one unlock, 1..7 = levels. A node that gets levels takes one of the game's 100 level slots: after the game's unused ones, the slots that hidden nodes and nodes edited to 0 freed. None left: the field is refused (a note), the rest applies |
| `type` / `class` (`Type`, `Class`) | as in a node definition; never `Root` (the game never stores a root in a character's list, so a taken one fails its join check) |
| `like` (`Like`) | another node's effect: its program, configs, tooltip values, icon and (without `texts`) texts. Type, class, cost and levels stay this node's |
| `program`, `configs`, `scales`, `refs` | the effect's program, number configs, scale factors, GUID configs (of the node's own effect, or of `like`'s) |
| `attribute` / `amount` (`Attribute`, `Amount`, `SetAttribute(Guid, amount)`) | as in a definition above: which attribute it raises and by how much. A node without the attribute configs gets the attribute program |
| `texts` / `displayName` / `description` / `perLevel` (`Texts`) | its own texts, through kiln.content as for added nodes (tags derived from the node id). An edit that gives no name (a `description` alone) keeps the node's name |
| `icon` / `iconFile` (`Icon`, `IconFile`) | a UiTexture GUID or a PNG (a data file's: relative to the mod folder) |
| `iconInactive` / `iconInactiveFile` (`IconInactive`, `IconInactiveFile`) | Since 1.0, change just the unlearned picture. The learned picture stays as it was. Mods can set the two slots independently. |
| `unlocksAbility` (`UnlocksAbility`) | the ability item it unlocks; `null` (`Guid.Empty`): none |
| `links` (`Links`) | its links in the game's tree become exactly these, each linked to the node (`[]`: all cut). A Kiln node that names it in its own `from` / `to` stays linked |
| `addLinks` / `removeLinks` (`AddLinks`, `RemoveLinks`) | links to add (a pair linked already, either way, stays as it is) or to take away (either way). A link may name a Kiln node, shadow nodes too: a link that touches a shadow node goes only into that node's own lists, as for added nodes |
| `hidden` (`Hidden`) | `true`: the node leaves the tree (its links go with it; the indices after it close up, all native ones stay below 256, and the game's native node slots grow by one). `false`: shown again (a later mod undoing an earlier one's hide) |

- **Several mods.** Edits of one node apply in mod-id order, then in the order each mod made them; a later edit's field
  wins and kiln.log names both mods (`node 0x...: cost of alpha's edit is replaced by beta's (mods apply in id order)`).
  Link operations go one mod after another in the same order; within one mod they do not depend on the order it made its
  edits in (a client runs a mod's code in its own order, a dedicated server reads the same edits back from its cache): first
  every `links` cuts its node's links, then every `removeLinks` goes, then the links of every `links` and `addLinks` go in, by
  node id. So a mod's own new link is never cut by another edit of the same mod, and every process builds the same links; a
  later mod's `links` still cuts an earlier mod's link. A mod's later code edit of a node replaces its earlier one.
- **One place per node.** A node a mod's own `skills/*.json` (or its boot definitions, or its baked
  `skills/<mod>.generated.json`) edits is that file's: a code edit of the same node by the same mod is refused with the reason
  (a dedicated server reads its files before its cache of code edits, so both sides build the same tree). Put the whole edit of
  a node in one place.
- **When.** As for added nodes (["When it takes effect"](#when-it-takes-effect)): the next world reads them. A dedicated
  server reads its tree before managed mods load, so put edits into `skills/*.json`; a code edit is cached
  (`kiln/data/skills/defined/<mod>.json`, `"edits"`) and in from the next start, and Kiln.Sdk's bake writes them into
  `skills/<mod>.generated.json` (`gameTree.edits`), in from the first. The cache is the last run's code (a mod's first code
  definition in a run starts its cache again) and names the mod's version: a cache of another version is not read.
- **Clients.** A Kiln client builds the same edited tree from the same definitions, so its SKILLS page and its unlock masks
  agree with the server's. Both sides send the layout of their tree in the join handshake (`kiln.skilltree`: every node's id by
  index with its levels, `GameTree.Resource(3, out check)`'s `"layout"`), and the server refuses a Kiln client whose tree is
  another ("This server's skill tree doesn't match your game's ..."), as it does for building materials: a node hidden or added
  on one side only (a mod's code edit that a dedicated server takes in from its next start, a shadow table only one side has)
  would put every unlock after it on another node. A client without Kiln has the game's own tree: the server lets it in only
  while its tree keeps the game's indices and level slots, whatever the mods' manifests say (kiln.log `game tree: clients
  without Kiln are refused (index 12 is node 0x..., the game's 0x... (a game node before it is hidden))`). Hidden nodes, native
  nodes a mod adds and a game level slot that another node uses now refuse it; edits that keep the indices (position, cost,
  links, effect, texts) and mod sections (shadow nodes have no mask bit) let it in: its screen shows the game's tree, and the
  server decides. `modSync: off` lets everyone in (the log says so).
- **Saves stay valid** (the repair at the join, [below](#saved-unlocks-of-nodes-that-are-gone-login-guard)): a saved level
  above an edited `maxLevel` is cut to it, and a saved node no root reaches any more (a hidden node on its path, a link
  taken away) is taken out; their points come back and the rest of the tree stays. The login guard repairs against whatever
  tree the worlds load, edited or the game's own, so **removing the mod** is the same case the other way: a level above the
  game's maxLevel is cut back, a node that only the mod's links reached is taken out, the rest stays (not the game's free reset
  of the whole tree). A **cost raise**, as with the skills registry's `cost`, can leave a character over their points: at the
  next join the guard gives back levels until the tree fits ([below](#a-tree-over-its-skill-points-since-100)).
  Kiln does not grant the difference: a save keeps no price, so a level taken before the raise and one taken after it look the
  same, and only a record of what each level was paid (Kiln.Rules' skill-cost record, per character) could tell them apart; see
  ["Open"](#kiln236-open) below.
- **A hidden node's id** is safe wherever the game still names it (an item sequence's `requiredSkill`, a buff, the camera):
  the game's IsUnlocked (server 27094742 `0x95e180`), NodeById (`0x956510`) and Reachable (`0x931210`) answer false for an
  id the tree does not have, and Reachable skips a link whose other end is gone (static read). So an ability gated on a
  hidden node is simply never unlocked.
- **The effect** is read when the node's impact starts (an unlock, a join), as for the registry's `amount`.
- `GameTree.Edits` lists every edit with its state (`defined`, `pending`, `in-tree`, `orphaned`, `error`) and `Notes` (a link
  with an unknown node, a level slot short, a field another mod replaced); kiln.log has the same, plus `<why>: N game
  node(s) edited by mods (K hidden, L game link(s) taken away); the login guard repairs saved trees by the game's own rules`.
- The round-trip check (`GameTree.Resource(0, out check)`) knows which nodes were edited: their fields may differ, a hidden
  one may be missing, and a game link may be gone only when an edit touched one of its nodes.
- **Lab** (`mods/tests/skills-edit-test`, server 27235125, 21 PASS, 0 FAIL; again 21/0 on a second start with its cache of code
  edits): the issue's example, a hidden node, an attribute edit and a two-node section from `skills/edit.json`; the layout the
  handshake compares and the rule for clients without Kiln (kiln.log `game tree: clients without Kiln are refused (index 66 is node
  0xa3ffbe6e, the game's 0xbb3cba58 (a game node before it is hidden))`); a code edit of a node the mod's file edits refused, one
  made after the world read its tree waiting (and cached with the mod's version, the refused one not). kiln.log: "first world: 8 game node(s) edited by mods (1 hidden, 4 game
  link(s) taken away)", "the server world's skill tree loaded 244 nodes and 310 links (expected 244 / 310, Kiln's resource)";
  the game's NodeById reads `0x81d8b64f` at (3047, 4256), cost 2, 3 levels at levelIndex 91; a save from before the edits
  (`0x81d8b64f`, `0xab7d6537`, the hidden `0xbb3cba58`) fails the game's own SkillUiRebuild, then its TreeConnected after the
  strip, and passes all three after Kiln's repair (`GameTree.Simulate`'s `Repair` step); the game's Reachable says yes for the
  section's entry node with nothing unlocked and no for the node behind it; the game's own unlock takes `0x81d8b64f` through its
  new link with `0xd9c5f716`, then a second level.
- Not yet seen in a real game: the edited SKILLS page on a client (no client in a lab). Host tests:
  `native/services/skills/tests/tree_edit_test.sh` (a made-up tree), and on the client's own resource
  `KILN_GAME=<client copy> python3 -m unittest discover -s tools/kfc/tests -p 'test_skilltree_*.py'` (the issue's own
  example read back by kfc's reflection decoder; a save from before the edit repaired, not reset).

### A mod section on the SKILLS page: entry nodes (since 0.2.0-dev.32.37)
kiln#236 asked for a mod's own tree as a tab of the game's SKILLS page. A real tab needs parts of the game's UI that Kiln has
not captured (["Open"](#kiln236-open) says which); until it does, a mod's tree is **a section of the same page**: its own
region of the canvas (e.g. beside the game's tree), started by an **entry node**, drawn by the game, paid with the game's
skill points, unlearned one rank at a time ("Modify Skill Tree", F) and reset at the Flame Altar like the game's own nodes,
and saved with the character.

```json
{ "guid": "0b9f6f5e-2d4f-4a43-9a43-6d3f2f8e1a01", "name": "sb_start", "entry": true, "position": [7000, 4300], "cost": 1,
  "like": "0xcfa5985b", "texts": { "en": { "name": "Spellblade", "description": "Start of the Spellblade path." } } },
{ "guid": "1c0e7a6f-3e50-4b54-ab54-7e4030f92b12", "name": "sb_edge", "from": ["sb_start"], "cost": 2, "maxLevel": 3,
  "attribute": "Strength", "amount": 1 }
```
- An entry needs no link in your file. A player with enough points should be able to learn it first. Kiln adds an
  incoming link from the nearest game root after position edits, unless your entry already has one. The page can
  draw that line. To choose a root yourself, name it in `from`. If edits remove all roots, Kiln warns by entry name.
  The shadow table still treats it as a start, but the page may say "Out of Reach".
- The whole section is **shadow nodes**, even with free native slots: the entry and every Kiln node linked to it
  through Kiln nodes, bridges to game nodes included (since 0.2.0-dev.33.4, kiln#286; see [below](#kiln286-bridges)). The new
  link stays out of the root's outgoing list so the game's native save checks never walk into the section. Without the
  shadow table (an unknown build) Kiln refuses such a section and logs the reason.
- An entry is never a `Root` in the resource. For a start drawn and treated like the game's own roots, define a
  [mod's own root](#a-mods-own-root-a-sections-start-at-the-inner-ring-kiln355-since-020-dev3319) (since 0.2.0-dev.33.19) and
  link the section to it.
- Links to other game nodes ("bridges", `from` or `to` a game node, or a registry `links` entry) are optional and
  **bidirectional** by default (since 0.2.0-dev.33.9, kiln#323; see [below](#kiln286-bridges)): learning the game node
  opens the section node, and learning the section node opens the linked game node (as long as the optional
  `skills/TreeConnected` hook is on; without it, both server and client SKILLS page keep bridges one-way `native -> shadow`
  so the page never offers an Unlock the server would refuse). A bridge never gives a section node a native slot
  (before 0.2.0-dev.33.4 it did, and those nodes could not be learned from the shadow node next to them: kiln#286), and an
  ordinary neighbour such as Evasion Attack does not become a prerequisite for an `entry`.
- `SkillTreeCanvas.CenterOn("sb_start")` glides the page to the section: a mod's "go to my tree" button.

### A mod's own root: a section's start at the inner ring (kiln#355, since 0.2.0-dev.33.19)
kiln#355 (cykel-far): a 13th spec wedge whose start sits on the inner ring with the game's twelve roots, rather than an
`entry` node hanging on the nearest one. Define a node with `"type": "Root"` and link your section to it:

```json
{ "format": 1,
  "gameTree": {
    "nodes": [
      { "guid": "35500000-0000-4000-8000-000000000001", "name": "sb_root", "type": "Root", "position": [4000, 3355],
        "like": "0xcfa5985b", "color": "#b04cff",
        "texts": { "en": { "name": "Spellblade", "description": "Start of the Spellblade path." } } },
      { "guid": "35500000-0000-4000-8000-000000000002", "name": "sb_first", "from": ["sb_root"], "position": [4000, 3132],
        "cost": 1, "attribute": "Strength", "amount": 1 },
      { "guid": "35500000-0000-4000-8000-000000000003", "name": "sb_edge", "from": ["sb_first"], "offset": [0, -180], "cost": 2,
        "maxLevel": 3, "attribute": "Intelligence", "amount": 1 } ] } }
```
```csharp
GameTree.Define(new GameNodeDefinition
{
    Guid = new Guid("35500000-0000-4000-8000-000000000001"), Name = "sb_root", Type = "Root", Position = (4000, 3355),
    Like = "0xcfa5985b", Color = new Color(0xb0, 0x4c, 0xff),
});
GameTree.Define(new GameNodeDefinition
{
    Guid = new Guid("35500000-0000-4000-8000-000000000002"), Name = "sb_first", From = ["sb_root"], Position = (4000, 3132),
    Cost = 1, Attribute = new Guid("64810163-59a0-4b55-82b9-5bb6290b22d7"), Amount = 1,  // Strength
});
```
`[4000, 3355]` is about 645 tree units straight out from the centre (4000, 4000): the ring the game's roots sit on, with the
first node about 868 out, as the game's spec nodes are. Pick your wedge's angle: `SkillTreeCanvas.Nodes` lists the game's roots
(`Type` `SkillNodeType.Root`) with their positions. `like` gives the root that node's icon (here a Mage Intelligence node;
`like` one of the game's roots for their look). A [label](#the-skills-pages-labels-and-node-colours-since-020-dev334) names the
wedge like the game's own.

- **A root is never taken, as the game's own aren't.** It has no cost, no levels and no effect that runs, and it is never in a
  character's list, so nothing about it is saved. Its neighbours can be learned from the start, like the nodes next to a game
  root, and the respec walk starts at it. `cost` other than 0, `maxLevel`, `entry`, `unlocksAbility` and the effect fields
  (`program`, `configs`, `scales`, `refs`, `attribute`, `amount`, `tooltipValues`) are refused with the reason; `like` still
  gives it another node's icon and texts, and `color` / `linkColor` colour its section as an entry's do. It needs a `position`
  (or `near` + `offset`, or a link). In C#, `Cost` is left out of the definition unless you set it.
- **Its section** is the root and every Kiln node linked to it through Kiln nodes: all shadow nodes, as an entry's section
  (it needs the shadow table; on a build without it, Kiln refuses the root and what hangs only on it, and logs
  why). An `entry` linked with a mod's root starts there and gets no line from the nearest game root.
- **In the resource** it is a real `Root` (type 0, cost 0), so the SKILLS page draws it and treats its neighbours as the
  game's. Its own link lists stay empty: the game's root walk (the join check and an unlearn; server 27094742 `0x93f880`)
  follows a root's lists into the other end's mask bit with no bound on its index. The links are in the tree's link list (the
  page draws them), in the other end's list when that end is a shadow node, and in Kiln's shadow table. `verify` refuses a
  root with links in its own lists. Kiln's Reachable hook answers false for it (the game's own says true for any root) and
  NodeSet refuses it, so it can never be bought.
- **Linked with a game node** (`from` / `to` a game node, or a `links` entry), the root is a [bridge](#kiln286-bridges) from a
  node every player has: the game node can be learned from the start while `skills/TreeConnected` is hooked, and an unlearn or
  the join check counts the root as learned. Without the hook the bridge stays one-way, as kiln#323's do (the page shows no
  Unlock there).
- **Removing the mod** leaves every save valid: no root was ever stored; the section's shadow levels stay in carried data,
  not applied, their points free; a game node that only the root's bridge reached is taken out at the next join and its
  points come back.
- **No Kiln limit** on how many: each mod may define its own. The game's page keeps 32 roots (the game uses 12), so 20 mods'
  roots fit; past that,
  [`skills.page_overflow`](#the-skills-page-past-256-nodes-skillspage_overflow-since-020-dev33) keeps them all on qualified
  clients. Without it the page keeps the first 32 it reads and stops there (never past its table): every root still draws and
  opens the nodes next to it, but the page's respec check misses the others, so it may refuse to unlearn a node that hangs only
  on one. The server's check is unaffected. kiln.log says so (a warning on such a client, a note on a dedicated server).
- `SkillTreeCanvas.Nodes` lists it with `Type` `SkillNodeType.Root`, as the game's roots.
- `GameTree.Simulate` runs on a scratch copy with no player, so it stays the game's own check there (as for kiln#323's bridges):
  a game node only a root's bridge reaches is not connected in a simulation.

### kiln#236: open
What the issue asked that this release does not do, and what each would take:
- **A real tab on the SKILLS page.** The page (`skills/TreePage`) draws the world's one `g38_skilltree::SkillTree`, made in
  world setup from one resource (`0x926890(alloc, resource system, GUID)`), and every player has one `PlayerSkillsUi` (256
  mask bits by index). A second tree in a tab needs, on a client: (1) the menu's tab list: the crafting screens' top bar is a
  provider Kiln already draws its own entries in (`Tabs(u8 hud, List*)`, [game-ui.md](../../re/game-ui.md) "Entity screen
  navigation", `Ui.OpenEntityScreenSession`), but the player's own menu (where SKILLS is) is not captured as a case of it;
  (2) how the page picks its tree (the world's singleton, or a pointer in the page's state block that `SkillTreeCanvas`
  already finds), so Kiln can hand it a second `SkillTree` built from a Kiln resource; (3) that tree's state and input: no
  second `PlayerSkillsUi`, so the shadow table by id (as sections use now), and the server's `player_skilltree` taking the
  second tree's ids from `UnlockSkillAction` the shadow way; (4) the Flame Altar's Reskill view, the altar's own UI. None of
  it can be proven without a real client (labs have no UI). Ascension's "Paragon" tab patches the UI bundle of one game build.
- **A cost raise over a character's points.** Kiln does not grant the difference: points are derived (spent = today's prices
  of what is taken) and a save keeps `(id, level)` only, so a level taken before the raise and one taken after it look the same.
  The login guard gives back only as many levels as the new prices need ([below](#a-tree-over-its-skill-points-since-100)).
  Keeping the old price takes a per-character record of what each level was paid (Kiln.Rules' skill-cost record, `cost_ledger.h`, does this for
  `PlayerRules.SkillCost`): a row for every level of a raised node taken while the raise applies, the levels without one
  taken at the old price at the first join after it (the difference as a discount), rows clamped to the price when the raise
  ends; and the join check's total (`SkillPointsTotal`), which only the game's check and kiln.progression's program read today.
- **`TalentEffect.GameNode` of a node that only unlocks an ability** (the double jump `0xffd5f940`: no program). The ability is
  gated by the item sequence's `requiredSkill`, the game's IsUnlocked of that node, on the server and in the client's own
  prediction, so it needs an IsUnlocked answer per player for a game node, sent to the player's client like the shadow table.
  Until then: edit the game's node into the mod's section (move it, link it to the section) so the player takes the node itself.
- **A Kiln `TalentTree` as a section.** `Requires` (empty: an entry node), `Cost`, `MaxLevel`, `Icon`, the texts and the
  `Attribute`, `GameNode` and `Program` effects map onto a section directly; `Buff`, `Ability`, `Callback` and
  `LevelledProgram` effects, `RequireAll`, `PointsSpentRequired`, `LevelRequired` and a tree's own points have nothing in the
  game's tree. A bridge that drops them silently would surprise; define the section with `GameTree.Define` (an `entry` node
  and `from` links) instead.
- **The skills registry's `maxLevel` and links added after the start** stay read-only / `RestartRequired`. The mechanism is
  here now (an edit at the start, the save repair), but mapping them needs the registry schema's `readOnly` and `applies`, its
  generated code and a per-mod edit definition like the registry's links (`registry_skill_links_native`).
- **Attributes by id.** `attribute` / `SetAttribute` take the attribute's GUID (its AttributeReference) or one of the six
  primaries by name. With typed attribute ids (`AttributeId`, the attribute catalog) a `SetAttribute(AttributeId, amount)`
  overload passes `AttributeId.Guid` (the game's GUID, or a stand-in with the same id), so the file format does not change.

### When it takes effect
- Each world's `g38_skilltree::SkillTree` reads the resource **once**, in its loader. Kiln builds the expanded
  resource right before that loader runs and serves it as an override of the game's resource (kiln.assets). The game
  then builds its node map, link map, index map and id list from it itself. Lab: "the server world's skill tree
  loaded 261 nodes and 330 links (expected 261 / 330, Kiln's resource): node map 261 of 1024, link map 330 of 1024,
  index map 261 of 1024, id list 261 of 512".
- **Dedicated server:** managed mods load after the world has read its tree, so put game-tree nodes in
  `skills/*.json`. A definition from code is cached (`kiln/data/skills/defined/<mod>.json`) and is in from the next
  start, as long as the mod is in the load order. A mod built with Kiln.Sdk has its `GameTree.Define` nodes at the
  first start: the build bakes them into `skills/<mod>.generated.json`, and a node the code defines again as baked is
  left in the tree ([../modding/baked.md](../modding/baked.md)).
- **Client:** mods load in the main menu, so code definitions are in time for every world. One build serves every
  world of the process (the hosted server world and the client world must agree). Definitions that change while a
  world holds the tree wait for the next world (`status.pending`).
- Nodes stay in a running world until it ends. A definition that goes away (mod unloaded) is left out of the next
  world, and the login guard refunds it there.
- **A mod that replaces the whole tree** (an asset override of the `SkillTreeResource`): Kiln's nodes go into its tree (since
  0.2.0-dev.33.33). When that tree is removed, reloaded or followed by another mod's while the game runs, they go into the
  one that is served then, at the next world load.

### Order and the caps
- **SKILLS page (kiln#274).** The game's page keeps **256 nodes, 512 links, 32 roots and 8 links per node** in its
  own UI state block. Since 0.2.0-dev.33 the client feature `skills.page_overflow` shows **every node of the tree, up
  to 4096**, with its links, hover card, learn and unlearn, respec check, gamepad pick and cost badge
  ([below](#the-skills-page-past-256-nodes-skillspage_overflow-since-020-dev33)). Without it (a game build it is not
  qualified for, a fault, a dedicated server's own count) the page holds 256: with 243 game nodes, 13 additions fit, and
  at 264 nodes at least eight are missing, possibly game nodes with their links and hover targets. Kiln logs a warning
  when a client serves a tree its page cannot show (with the feature on: past 4096), and a dedicated server logs a note
  past 256 for clients without it; the full resource is always kept. Moving all 243 nodes with `gameTree.edits` uses no
  additional slots. `skills.shadow_ui` updates levels and unlocks on the screen; it does not change how many nodes the
  page holds.
- **Reading the counts.** Use `GameTreeStatus.Nodes` for the total. `GameTreeStatus.FreeNodes` counts unused native
  unlock slots. For example, 243 game nodes and 13 shadow nodes fill the game's inline array while leaving 13 native
  unlock slots free. A fourteenth shadow node needs `skills.page_overflow` to show all 257 nodes on the page.
- `PlayerSkillsUi` (the replicated component that every "is X unlocked" check and the screen read) keeps **256 mask
  bits by tree index** and **100 level bytes by levelIndex**. Svn 1287369 uses 243 nodes and levelIndex 0..90. That
  leaves **13 native slots, 9 of them for nodes with levels**.
- **Who gets a native slot** is a pure function of the definitions: client and server have to agree without talking, whatever
  order they load their mods in. Mods with few nodes go first, then by mod id, then by node id, and a node gets a slot only once
  it hangs on a game node or a native node. So a mod stays whole; adding a mod displaces only nodes of mods with more nodes than it has,
  at most as many as it brings; no slot stays free while a linked node waits for one. Nothing is remembered between runs: a remembered
  order would differ between client and server. New nodes go behind the game's 243 in that order, with the shadow nodes behind them by id.
- **Sections take no slot (since 0.2.0-dev.33.4, kiln#286).** The entry node and every Kiln node linked to it through Kiln
  nodes (links to game nodes end the walk; they do not break it) are shadow nodes, however many native slots are free and
  whichever of them link to game nodes. Keeping sections in shadow storage leaves the 13 native slots for other mods, and
  avoids mixed-storage edges even if `TreeConnected` falls back to one-way bridges ([The shadow table](#the-shadow-table-nodes-past-the-caps)).
  A tree with no `entry` node is allocated as before.
- **Shadow nodes:** every node past that (up to 4096 nodes in all; past 4096 a node is refused: "the skill tree is full") is a
  shadow node; see below. A Kiln node linked only to shadow nodes becomes one too: the game's own walkers would never reach it.
- Without the shadow hooks (an unknown build), nodes past the caps are refused (`definitions`: `error`), and the rest
  of the tree works.

### When the mod list moves a node (a character keeps its unlock and level)
A node can still be native in one mod list and a shadow node in another. Native unlocks live in the character's save, shadow unlocks in its
carried data, so a move crosses between them. Both directions keep the unlock and the level.

| Direction | What happens | kiln.log |
|---|---|---|
| Native to shadow | The login guard finds the id in the save, takes it out of the list and moves it into the table. Kiln.Skills keeps what came from the save for the session, so neither the table's first load nor a client's older carried copy, taken a moment later, can overwrite it, and writes it to the carried data, now its only record. A refund or respec afterwards counts | `shadow node 0x... of entity N: level 0 -> 2 (moved from the save)`, `shadow table: <player> has N shadow node(s), K of them moved from the character's save at this join` |
| Shadow to native | The carried entry of a node that is native in this tree goes to the game's own list once the game has set the tree up, one level at a time, through the game's rules: linked and affordable, with the points the table no longer counts. Anchors first: a node waits while a node it hangs on (by the definitions' `from` / `to`) is still on its way, whatever order the carried data lists them in. Then the carried entry goes | `... K that are native nodes in this world's tree (their levels go to the game's own list)`, `node 0x... is a native node in this tree: level N is in the character's list now` |
| Can't be kept | Shadow to native when the game's rules refuse it: its anchor node isn't unlocked, or the points went elsewhere. The unlock is lost in this world, its points are free, and the entry goes. Plainly: a warning, never silence, with what decided it: the points, or the anchor that couldn't come back | `[W] node 0x... (level N) is a native node in this tree, and it can't be taken back: <reason>. Its unlock is lost here and its points are free again`. Reasons: `needs 1 skill point(s), 0 available ...; the character's tree here spends S of its T points on other nodes (...)`, `it hangs on 0x..., which can't be taken back either` |
| Over budget | Shadow nodes that cost more than the character has are reset for free, the native tree stays; any native node that depended solely on those reset shadow bridges is locked so its points return too (kiln#323) | `the tree costs N of M points with its K shadow node(s)` |
| A native node whose unlocked path ran through a node that became shadow | When the mod is still present and `skills/TreeConnected` is on (since 0.2.0-dev.33.9, kiln#323), the login guard waits briefly for carried `gameShadow` and keeps the game node connected through the shadow bridge. When the mod is removed (or the shadow bridge is absent / `TreeConnected` is off), the login guard's repair takes the now-disconnected native node out at the join (and what hangs only on it); their points are free again and the rest of the tree stays (without the login guard the game resets the whole tree, free) | `player entity N joined with a tree the game's join check would reset whole ...: ... are taken out so it passes` |

### The shadow table (nodes past the caps)
A shadow node is in the game's tree resource. The game's NodeById finds it even when the page runs out of space.
Its unlock state never enters `UnlockedSkillNodes`, `PlayerSkillsUi` or the character save, so the character
stays valid on vanilla servers. Kiln keeps it per player and hooks the game's own skill functions:

| Game function (server 1287369 / client 26430625) | Call sites (server / client) | What the hook does |
|---|---|---|
| IsUnlocked `0x94c480` / `0xea5230` (id → index → mask bit) | 50 in 23 functions / 53 in 25: every IsSkillUnlocked native, item-sequence `requiredSkill` checks (`0x53b30`, `0x53c70`: 7 each), buffs, durability, mining, camera, `server_progress_scaling`, ... | a shadow id: the table's level > 0 |
| NodeSet `0x91fe90` / `0xe78d20` (unlock / unlearn in UnlockedSkillNodes) | 3 (unlock handler, unlearn ×2) + kiln.progression | a shadow id: the level moves in the table (only for a real player's list), never into the list |
| Reachable `0x91f990` / `0xe78960` | 1 (the unlock handler) | a shadow id: its links (game or shadow neighbours) against the masks and the table; a locked native id with a learned shadow bridge neighbour: `true` while `TreeConnected` is on (kiln#323) |
| TreeConnected `0x96f8b0` / `0xec7a10` (optional, kiln#323) | 2 (unlearn, LoginCheck) + kiln.progression | combined native + shadow connectivity for a real player with shadow nodes: keeps shadow-bridged native nodes valid across unlearn and join, and prevents unlearning a bridge or anchor that would strand either side. Inside `LoginCheck`, only native nodes are required to be reached so an orphaned shadow entry never wipes the native tree. On a game tree with nodes past position 255 the game's check answers first (kiln#395, "A game tree another mod made bigger than 256 nodes" below). Fails soft independently of the shadow table |
| PointsSpent `0x9222f0` / `0xe7b170` | 3 (unlock cost check, login budget check, respec cost) / 4 (+ the screen's points) | adds the table's costs, except inside the game's join check, which judges the native tree alone |
| Reset `0xb9a00` / `0x2ce370` (respec, and the free reset when the join check fails) | 2 (both in player_skilltree) | clears the table when the game's list was reset. kiln.log: `(respec)` for a paid one, `(the game's join check reset the tree)` for the free one |
| LoginCheck `0xe00b0` / `0x2f4110` (already the login guard) | 1 | waits up to 5 s for carried `gameShadow` only when a shadow bridge in this tree could keep an unreached saved native node (kiln#323); moves shadow ids found in the save into the table; repairs disconnected native nodes against the combined native + shadow graph; PointsSpent counts native nodes only while it runs; when it rejects the tree as not linked to a root, the guard takes out the unlinked nodes and has the game ask again (kiln#395, [below](#saved-unlocks-of-nodes-that-are-gone-login-guard)); on any rejection that stands, kiln.log says why |
| skilltree_ui `0x318540` (client) | the program | after the game's update: the shadow nodes' records (level `+0x41`, unlocked `+0x43`) in G38UiPlayData's node map |

**Count: 8 hooks on the client, 7 on the server (including optional `TreeConnected` when shadow nodes are present), plus the tree loader. No byte patches.** The rest needs no hook:
- inline readers by design:
  - SkillUiRebuild and the level check only see UnlockedSkillNodes, which never holds a shadow id;
  - links that touch a shadow node stay out of native nodes' `incomingLinks`/`outgoingLinks` (they live in the shadow node's own lists and the global link list drawn by the SKILLS page), so the game's native walkers never index past 255. Kiln's `Reachable`, `NodeSet`, `TreeConnected` and `save_repair.h` handle the shadow <-> native bridge edges in both directions when `TreeConnected` is active (kiln#323); when `TreeConnected` is unavailable, both server and client SKILLS page (`page_overflow_logic.h`) fall back to one-way `native -> shadow` bridges.
- inline readers that skip shadow nodes:
  - the per-class spent sums `0x922690` (one caller, 0x218780);
  - the camera's SkillModifier test `0x91afd0` (only reached when camera data names a node: don't point camera
    settings at a shadow node).
- the save and replication: untouched (vanilla format).

The game's own rules apply to shadow nodes, through its own handler:
- cost check (with shadow costs counted);
- links, levels (more levels only while below `maxLevel`);
- unlearning one node charges its cost in respec items, and refuses (undoes) without them;
- an unlearn may not cut another node off: a shadow node another shadow node or bridged native node hangs on stays, and with `TreeConnected` active a native node a shadow node hangs on stays too (once an alternate path is learned, either bridge end can be unlearned cleanly).
- the respec cost counts shadow nodes;
- when the join check rejects the native tree, the game's free reset clears the shadow nodes too: they hang on it.

<a id="kiln286-bridges"></a>
#### A section with bridges to game nodes (kiln#286, 0.2.0-dev.33.4)
cykel-far's section (22 nodes, an `entry`, 3 bridges from neighbouring specs) had 13 of its nodes in native slots, because a
node got a slot once it hung on a game node, and the entry and the nodes next to it stayed shadow nodes. A player who came in
through the entry could learn the shadow nodes, but a native node whose learned neighbours were all shadow nodes stayed "not
learnable": the link to that neighbour is only in the shadow node's own lists, and the game's Reachable (and the connectivity
walk of an unlearn and of the join check) follow native lists only. Their repro: entry E (shadow), S from E, N from S, N linked
to a game node so it gets a slot; learn E, then S, and N is locked.

- **The fix: a section never has a native node (option c).** Shadow nodes answer for their links to game nodes themselves (the
  Reachable hook reads the node's `from` / `to` lists, a game neighbour's state from the masks), so a bridged section works as
  written with all of it in the table: from the entry, or from a bridge's game node.
- **Bidirectional bridges (option a, implemented in 0.2.0-dev.33.9, kiln#323).** On 0.2.0-dev.33.8, a shadow bridge to a
  game node (`{ "from": "spellblade", "to": "game:EvasionAttack" }`, whether authored on the node or via `links`) showed
  `Unlock` on the client SKILLS page (because the page walks the global link list undirected), while clicking it did nothing
  on the server (because `Reachable` for a native node only walked native link lists). Since 0.2.0-dev.33.9, shadow <-> game
  bridges work in both directions by default:
  - **Unlock (`Reachable`):** when a locked native node has a learned shadow neighbour and `skills/TreeConnected` is hooked,
    `Reachable` returns `true` (and `PlayerRules.SkillCost` discounts apply as usual). Already-unlocked / maxed native nodes
    stay `false`.
  - **Unlearn (`TreeConnected` & `NodeSet`):** Kiln hooks `skills/TreeConnected` (same game function as
    `players/SkillTreeConnected`, gated by `skills.functions` independently of `skills.shadow`) to walk the combined native + shadow graph.
    Unlearning another native node succeeds while the bridged game node stays anchored through the shadow section; unlearning
    the shadow bridge itself is refused if it would strand the game node, and succeeds as soon as an alternate native path is
    learned. Unlearning a native anchor that solely supports a shadow node is likewise refused.
  - **Join & login repair (`LoginCheck` & `save_repair.h`):** when a joining character's `UnlockedSkillNodes` holds a native
    node that could be kept connected by a shadow bridge in this world's tree, `LoginCheck` returns the game's own "not ready
    yet" (`out[0] = 1`) for up to 5 s while carried `gameShadow` loads (0 ms wait when no bridge could rescue any node, or for
    vanilla saves and lab entities). `save_repair.h` (`plan_combined`) then repairs against the combined graph, keeping bridged
    game nodes while the mod is present and cleanly stripping only now-disconnected game nodes (returning their points, keeping
    the rest of the tree) if the mod is removed or the shadow node is absent. Inside `LoginCheck`, `TreeConnected` requires only
    native nodes to be reached so an orphaned shadow entry can never wipe a valid native tree. If `Kiln.Skills`'s over-budget
    check resets the shadow table after join, any native node left disconnected without those shadow nodes is locked via
    `Progression.Lock(..., force: true)` so its points return.
  - **Fallback consistency:** `skills/TreeConnected` is optional and fails soft without disabling the shadow table. If it is
    unresolved, fails to install, or faults at runtime, both the server's `Reachable` and the client SKILLS page
    (`page_overflow_logic.h`, both inline `<= 256` and sidecar `> 256` reachability and respec paths) disable `shadow -> native`
    bridges together so the UI never offers a broken `Unlock` or `Unlearn` button while one-way `native -> shadow` bridges
    (`#286`) keep working. Joined remote clients follow the server's live bridge state via handshake property
    `kiln.skilltree.bridges` and `GameShadowMessage`, defaulting to one-way on vanilla or pre-33.9 servers.
  - **Verification:** host tests (`tests/unlock_cost_test.sh`, `tests/tree_edit_test.sh`, `tests/canvas_test.sh` /
    `test_page_overflow.cpp`). In a real game, learned nodes of a tree with 69 links to shadow nodes stay over later
    sessions ([below](#the-skills-page-past-256-nodes-skillspage_overflow-since-020-dev33)); a game node reached only through
    a shadow node, and the repair after the mod is removed, have not been reported yet.
- **Per-node `"shadow": true` (option b):** not added. A section is shadow all through now, so there is nothing to opt out of
  there; in a plain mod a forced shadow node would leave its native neighbours waiting for their own native anchors, the shape
  this change keeps out of sections. It can come with a mod that needs it.
- **Unchanged:** a tree with no `entry` node still allocates native slots as before; past the caps its leftover nodes are
  still shadow nodes, and with `TreeConnected` active any link between a shadow node and a native node works in both directions.
- **Characters from 0.2.0-dev.33.3 or older.** At the first join on 0.2.0-dev.33.4+ the login guard moves every section node the
  save holds (the ones that had native slots) into the shadow table, level kept ("Native to shadow" above). On 0.2.0-dev.33.4–33.8
  a game node the character took through such a node was repaired out because native walks stopped at shadow nodes; since
  0.2.0-dev.33.9 (kiln#323), `plan_combined` keeps it connected through the migrated shadow nodes while `TreeConnected` is on, and
  still cleanly repairs only that node out if the mod is removed or `TreeConnected` is off (host test `tree_edit_test.cpp`).
  Where other mods have nodes past the caps, the slots the section gives up go to them, and those nodes move from shadow to native
  ("Shadow to native", or "Can't be kept" when their anchor isn't unlocked). Not run in a game.

Kiln.Skills (managed):
- keeps each character's table in its carried character data (`"gameShadow"`; it goes with the character:
  [character-data.md](character-data.md));
- loads it into the native table when the player is in game, without the entries of nodes this tree doesn't have (not
  applied, their points are free here; they stay in the data and apply again on a world that has the nodes). An entry of a node that
  is native in this tree goes to the game's list, and what the login guard moved out of the save stays ("When the mod list moves a node");
- saves what the game's unlock path changed, and loads the table again when the character's copy comes in from its client;
- checks the shadow nodes' budget itself, once the game has set the tree up: a tree that costs more than the character has
  with them loses the shadow nodes, free, and keeps its native nodes (kiln.log "the tree costs N of M points with its K shadow
  node(s)"), locking any native node left disconnected solely by those reset shadow bridges so its points return too. The game's
  own check can't do this: it would reset the native tree too;
- keeps the player's client up to date over channel `kiln:skills` (their screen and their client-side queries read the levels).
  This is level-triggered: each step, a player whose current peer hasn't got the table's current state gets it, as soon as the
  peer is ready. A player is in game before their client's Kiln handshake is done, so anything sent at load goes nowhere, and
  a reload that changes nothing sends nothing (see "Client findings"). The client keeps a message until its local player is known
  and clears its table when the connection ends: the same entity id on the next server must not show another session's state;
- runs the shadow nodes' effects. The game's `handle_skill_impacts` only walks UnlockedSkillNodes, so Kiln spawns
  each node's program with the components the game gives its own skill impacts:
  - `SkillIdComponent` (the program reads the node's config values through it);
  - `ImpactHierarchy` = the player;
  - `DespawnLink` to the player;
  - for nodes with levels, `Level {storage = {level, 99}}`.

Which player a hook's call is about comes from the component address it is given: each server step, kiln.skills maps the
`PlayerSkillsUi` and `UnlockedSkillNodes` addresses of every entity with `PlayerState` (the joined players, and a
player-template entity such as a lab's `1_Player`) to that entity. Since 0.2.0-dev.29.16 it no longer walks the whole
entity map for them every step (`player_scan.h`; on a player's world kiln-skills' Pre took about 0.9 ms of every server
step, 3.1 s a minute, most of it in this walk):
- the players' records (kiln.players `raw_slot`, read on that step) give the joined players every step, so a player
  who joins is mapped at the same step as before;
- the entities the last walk found are checked again every step; one that is gone, or lost `PlayerState`, drops out;
- the walk runs again when the world's entity count moved, at most every 8 steps, and every 128 steps whatever happens.

Every entity used has `PlayerState` at that step. What can be missing, for up to 8 steps after the entity count moved
(128 at most), is a `PlayerState` entity with no player record created since the last walk. Without kiln.players'
records (the service missing, or reading the game log only) every step walks, as before. When the server world
stops, kiln.log says how often it walked: `shadow: the players' skill components were found with N walk(s) of the
entity map in M server step(s); the players' records (kiln.players) were read on K of them`. Host test:
`native/services/skills/tests/run.sh` (also how many walks a minute of steps takes: 29 without entity churn, 450 with
churn every step, against 3600).

Fail soft: the hooks are all or nothing. Without every server hook, or (on a client) without the screen hook,
shadow nodes are left out of the build. They are hidden and inert, the first 256 indices stay the same on both sides,
and the game's tree works.

Clients: a mod whose nodes end up as shadow nodes, or that adds game-tree nodes at all, declares `"clients": "mod"`
(the client must build the same tree from the same files). Kiln.Network refuses players without it.

### Skill unlock cost (`PlayerRules.SkillCost`, 0.2.0-dev.31.33)
kiln.skills' table gains eight members, appended (check `header.size`): `cost_set`, `cost_paid`, `cost_paid_set`,
`cost_discount`, `cost_client`, `cost_seq`, `cost_wait`, `cost_forget` (`kiln_skills.h`; pure part `cost_ledger.h`, host
test `tests/test_cost_ledger.cpp`). Kiln.Rules drives them; mods use `PlayerRules.SkillCost` ([rules.md](rules.md)).
- **How the game's unlock goes** (static, S `0xbbc60`; docs/re/progression.md section 3): Reachable (the link check),
  then `PointsSpent + the node's price (SkillNodeById + 0x84, a u16) <= the player's points` (skipped for a price of 0
  or the world's free-skills flag), then NodeSet. All three run on one thread, and all three are hooked already (the
  shadow table's hooks).
- **With a factor:** Reachable notes the node and its discount (the price less the price times the factor, rounded up);
  that thread's next PointsSpent of the same player takes it off once, so the cost check sees the cheaper price; a
  NodeSet that succeeds records the level with its discount in the player's record. Each PointsSpent of the player
  afterwards answers the game's sum less the discounts of what is still taken (the game's own unlocked test per node; a
  shadow node by its level). The join check judges game nodes only, with their discounts. Unlearning gives back the
  discount of the level that went (kept for the game's undo, which sets the level again when the respec items lack; a
  new unlock's Reachable drops it); a respec or the join check's reset clears the record. Kiln's own NodeSet calls (no
  Reachable before them) pay the game's price, except Kiln's own unlock (below).
- **Kiln's own unlock** (`Progression.Unlock` without force, the admin `skill_unlock` op; since 0.2.0-dev.32.11): kiln.progression
  runs its link check and sums inside `shadow_scope`, where Reachable notes nothing, so it asks `cost_unlock` (appended
  after `cost_forget`; check `header.size`): the price one more level costs the player through the game's unlock now (the
  node's price less the discount Reachable would note: the same function, so no second formula), and with `note` the
  discount is noted for the scoped NodeSet of that node that follows on the same thread, which records the level exactly
  as the game's unlock does. A note ends at that NodeSet and at any `shadow_scope` change (an unlock its cost check
  refused leaves nothing behind); a note outside the player's own scope is refused. A forced unlock asks nothing and still
  pays the game's price, unrecorded. Host test `tests/unlock_cost_test.sh` (shadow.cpp's own hooks over a fake game: no
  rule, factor 0.5, 0, a refused factor above 1, a forced unlock, a note that is never used, the game's own unlock
  unchanged).
- **A row per level.** The record keeps one row per level of a node, lowest first, and fits them to the node's level at
  every unlock and unlearn (the level the game's list holds, S `0x91fe90`; a shadow node's from the table): a level
  taken without the record (Kiln's own unlock, another world) is a 0 row, and rows above the node's level (a reset or an
  unlearn on another world or in a solo game) are replaced, never added to. PointsSpent counts a node's rows up to its
  level now (PlayerSkillsUi's level byte at the node's levelIndex, as the game's own sum, S `0x9222f0`), and
  `cost_discount` tells a client the same count.
- **The join check waits for the record.** The game judges a joining player's tree once (S `0xd4780` calls `0xe00b0`):
  if it ran before Kiln.Rules gave the player's record, levels taken under a factor would count at the game's price,
  and a tree over budget would lose levels it had paid for. With `cost_wait` on (Kiln.Rules turns it on at its start; any factor or saved
  record does too), the login guard answers the game's own "not ready yet" (`out[0] = 1`, as while the player's knowledge
  loads, S `0xe01e8`) until `cost_paid_set` gave the player's record, for up to 10 s (a joined player only: an entity of
  the players' records; a lab's player-template entity is judged at once, as before); the caller (S `0xd4886`, C
  `0x2e88e6`) skips that player for the step, keeps `initialized` at 0 and asks again. kiln.log: `the game's join check of
  entity N waited M ms for the player's paid record`, or after 10 s a warning that it judges without it. `cost_forget` at
  the leave (and a world stop) makes the next player with that entity wait for theirs.
- **A hosting game's own player** has the server world's id (one table entry): its server record and factor count on its
  own screen too, and `cost_client` leaves them alone.
- **The record outlives the factor:** a level taken under a factor keeps its discount after the factor ends; a node in
  the record counts its later levels too (at their price then), so an unlearn takes back the right one.
- **A Kiln client** gets the factor and the server's sum (`cost_discount`) through the rules channel (`cost_client`): its
  screen's PointsSpent subtracts the sum, its own prediction of an unlock the pending discount.
- Keys are per world and entity, as the shadow table's: Kiln.Rules sets a player's record at the join from the saved
  one (`cost_paid_set`) and forgets it at the leave (`cost_forget`; entity ids are reused).
- **Lab** (`mods/tests/powers-test`, a spawned player character with 0 points asking through the game's own unlock input):
  a 2-point node refused at the game's price and at half, taken when free, still free after the rule ended and after an
  unlearn the game undid, cleared by a respec; a query between them changes no sum. Since the review (the row per level, the
  join check's wait): two levels of the 3-level node `0xa598792e` taken free count as paid by the node's level, an unlearn
  the game undid keeps both, level 3 at the game's price is refused after the rule, the respec clears them (25 PASS, 0 FAIL).
- **Unverified in a real game:** a real player's unlock, a Kiln client's screen, what a vanilla client's screen does
  under a factor, and the join check's wait for the record at a real join (a lab's spawned character never runs the join
  check: it has no skill-point total, and it is never held: only a joined player's check waits).

### Saved unlocks of nodes that are gone (login guard)
- The game's character save stores unlocked nodes by id and level (the `player_character` block: count, then
  `(u32 id, u8 level)`). The character lives in the player's own `character<N>.ksd`; a dedicated server sends it back
  at saves.
- At each join the game checks the tree (`initialized` is not saved): rebuild, every node linked to a root (native lists), levels
  within `maxLevel`, native costs within the total. It waits for the skill-point knowledge first. Any failure means a free reset
  of the **whole tree**, and kiln.log says which: "the game's join check rejected a character's tree (N nodes): some nodes are
  not linked to a root (an admin force unlock?)", "a node id the tree does not know", "a level above a node's maxLevel" or "it costs
  more than the character's skill points".
- If an id is unknown to the tree (a mod that is gone), the rebuild would fail.
- kiln.skills hooks that check: it removes only the unknown ids. Their points come back (points are derived, never
  stored) and the rest of the tree stays. Records: `strips()`, `GameNodesRefundedEvent`, kiln.log "player entity N
  joined with K skill node(s) the tree does not know ...: removed".
- **The repair** (since 0.2.0-dev.32.37): the guard then makes the list pass the game's own check against the tree the
  worlds load, edited or the game's own (a hidden node, a link taken away, a `maxLevel` changed, or a mod with such edits
  removed since the save), by the game's own rules (read on server 27094742, `save_repair.h`, host-tested): `LevelsValid` (`0x981600`) wants 1 <= level <=
  maxLevel for every unlocked node with levels, so a level above it is cut to it; `TreeConnected` (`0x9815b0`, its walk
  `0x93f880`) walks from every Root over each node's outgoing then incoming links (direction ignored), only into unlocked
  nodes (a node with levels at level 1 or more, one without levels whenever listed), and every unlocked node must be
  reached, so an unlocked node the walk does not reach is taken out. Nothing else changes. Recorded as the strip is
  (`GameNodesRefundedEvent`: a cut level is its node with the levels taken back); kiln.log "player entity N joined with a
  tree the game's join check would reset whole ...: ... are taken out so it passes". A list the game's check accepts is never
  touched, so on a tree no mod edits only a save made under edits (or an admin's forced unlock, below) is.
- **A "not linked" from the check itself** (kiln#395, since 0.2.0-dev.33.27): the repair above keeps a node that may hang on a
  game node past position 255, which Kiln can't see, and another mod's own check knows none of Kiln's bridges. So the
  check can still say no, and the game would reset the whole tree. Then the guard takes out what the list alone shows cut off
  (or, if that is nothing, what the game's walk without shadow nodes and unlisted unseen ones does; "the list alone" can't see a node past 255
  that only the other mod knows, so a branch such a node does hold goes too), answers the game's own "not ready yet",
  and the game asks the check again next step. Each round takes out at least one node, so it ends; if neither finds one, the
  "no" stands. It also stands after 4 rounds, for a mod that puts the nodes back before every check. Only this cause: not an unknown id, a level or points. Nothing changes when another loader has patched the
  reset call. Recorded as the repair is, and kiln.log says "the game's join check says N learned node(s) of a joining
  character are not linked to a root, so they are taken out and the check is asked again".
- On a vanilla server the game's own reset happens. Shadow nodes never reach the character file, so that only
  concerns native Kiln nodes.
- A tree the game accepted stays. An admin's `/skill <player> unlock <node> force` can make one it won't accept: kiln.progression
  says so in the result ("forced: this tree is not linked to a root, so at this character's next join Kiln's login guard takes out
  what no root reaches (without it the game resets the whole tree)"). Since 0.2.0-dev.32.37 the repair takes out only the
  forced nodes no root reaches (before, the game reset the whole tree, as vanilla does). A forced path has to include every link
  to stay (one such tree left out the double jump node `0xffd5f940`, and `0x4475e8dd` hangs on it). A forced tree over its points
  gives back levels the same way as any other ([below](#a-tree-over-its-skill-points-since-100)).

#### A tree over its skill points (since 1.0.0)
A mod that made skills cheaper is gone, or a node's cost went up: the character's tree now costs more than their skill points.
The game would reset the whole tree for free. The login guard gives back **one level at a time** instead, and the game's own
join check judges the tree again each step, until it passes. The rest of the tree stays.

- **What goes first:** the node farthest from a root, then the last one learned. A node with several levels loses its top one.
  A node leaves the tree only when nothing learned hangs on it. A node that would give no points back (a free one, or one paid
  from a mod's [point pool](#named-point-pools-gametreedefinepool-pool)) stays, unless it hangs on a node that has to go. When
  only such nodes are left to choose from, the one with the least hanging on it goes.
- **Nodes past the game's caps:** a game node that holds one of a mod's own shadow nodes goes last of all. The shadow node then
  goes with it (`GameNodesRefundedEvent` names both).
- **How long it takes:** one level a server step, about 30 a second, while the player is still joining. A tree 60 levels over
  its points waits about two seconds.
- **A copy first:** before anything changes, the tree as it was is written to `kiln.log` and to
  `kiln/data/kiln.skills/trees/<date>-<time>-<n>.txt` (node id and level per line). The line "player entity N joined with a
  skill tree over its points" says which file is whose.
- **What is reported:** `GameNodesRefundedEvent` and `strips()` say which nodes and how many levels, and the player reads "Your
  skills now cost more than your skill points, so N skill levels were given back" (in their own language on a Kiln 1.0 client;
  a vanilla or older client gets it in chat, in the server's language).
- **A mod that wants the whole reset** can do it from that event (`Progression.Respec`, [recipe](#respec-and-loadout-mods-a-recipe)).
- Only the server needs this Kiln. A vanilla server, or an older Kiln, resets the whole tree as before. If Kiln can't take a
  step (the game's sum can't be read), the game's own reset happens and `kiln.log` says why.
- Host-tested (`tests/test_trim_afford.cpp`, `trim_afford.h`); **not confirmed in a real game**.

### What vanilla clients see
They draw from their own 243-node tree. The screen ignores mask bits past its own count (its loop is bounded by
the id-list count), but its points sum would read past its node array, and a hidden node moves every index after it. So
since 0.2.0-dev.32.37 the server refuses clients without Kiln by itself while its tree puts the game's nodes at other places
(a native node a mod adds, a hidden game node, a game level slot another node uses; kiln.log `game tree: clients without Kiln
are refused (...)`), whatever the mods' manifests say (`modSync: off` lets them in). Before, mods that add game-tree nodes had to
declare `clients: "mod"`, and still should (their content needs Kiln on the client anyway). A tree whose edits keep the indices
(places, costs, links, effects, texts) or whose mod sections are shadow nodes lets them in.

### On a joined client: the local player's tree
`ClientSkills` (since 0.2.0-dev.31.13, mod API 0.2.22, `Kiln.Skills`; native `kiln.skills.client`,
`native/core/abi/services/kiln_skills_client.h`) reads the local player's skill tree as the game client itself holds it:
the tree's layout, the player's unlocked nodes and levels, and their skill points. It works on a joined client, where
`Progression` and `GameTree`'s tree reads have no server world, and on a hosting player's own client. The reads change
nothing: to unlock, unlearn or reset from the client, see [the next section](#from-the-local-players-client-unlock-unlearn-reset).
Thanks XHL (BD Manager), whose reference named the screen's data.

| Member | What |
|---|---|
| `ClientSkills.Available` | the view works here |
| `Points` | `ClientSkillPoints`: `Player`, `Total`, `Spent` (shadow nodes included), `Available` (total minus spent, at least 0: the screen's "available"), `UnlockedNodes`, `TreeNodes`, `Step`, `Age`; null before the first copy |
| `Nodes` | every node by tree index: `ClientSkillNode` `Id`, `Index`, `Type`, `ClassAlignment` (as on the server: 0 Warrior, 1 Mage, 2 Ranger, 3 Neutral), `Cost`, `MaxLevel`, `Level`, `Unlocked`, `Shadow`, `UiX`, `UiY`, `Incoming`, `Outgoing`, `Spent` |
| `Unlocked` | the nodes with a level above 0 |
| `Links` | `ClientSkillLink` `Id`, `From`, `To`, `Bidirectional` |
| `Find(id)` | one node, or null |

The client reads the loaded skill tree (`ClientSkills.Nodes` can include nodes absent from `SkillTreeCanvas.Nodes`)
and what the game's skill-screen program (`skilltree_ui`) fills every client step
for the local player from the replicated character data (`PlayerSkillsUi`: the unlock masks and levels): one record per
node with its level and unlocked flag (Kiln's screen hook writes the shadow nodes' records from the table the server sent),
the points spent (the game's own `PointsSpent`, which Kiln's hook makes count shadow nodes) and available. The total comes
from the player's replicated attributes. What the server changes (an unlock, a respec, the points of a level-up) shows on
the client's next update of its player, as on the game's screen. Any thread: every read answers from the copy of the
client world's last step, taken while some mod read it in the last 5 seconds; the first read after a pause answers from the
previous copy (or none).

```csharp
// a skill-point summary on a joined client: "4 of 30 skill points left (26 spent, 11 nodes)"
if (ClientSkills.Available && ClientSkills.Points is { } p)
{
    Log.Info(p.ToString());
    foreach (var n in ClientSkills.Unlocked.OrderByDescending(n => n.Spent).Take(3))
        Log.Info($"  0x{n.Id:x8} {n.Type} {(n.MaxLevel > 0 ? $"{n.Level}/{n.MaxLevel}" : "unlocked")}: {n.Spent} points");
    // locked nodes linked from one the player has, that the points cover (the game's own rules decide at the unlock)
    var nodes = ClientSkills.Nodes.ToDictionary(n => n.Id);
    var next = ClientSkills.Links.Where(l => nodes.TryGetValue(l.From, out var f) && f.Unlocked && nodes.ContainsKey(l.To))
        .Select(l => nodes[l.To]).Where(n => !n.Unlocked && n.Cost <= p.Available).Distinct().Count();
    Log.Info($"  {next} node(s) to take next");
}
```

Capability `skills.client_view` (sigdb, `client.d/skills-client-view.json`); off (a dedicated server, an unqualified
build, a fault), every member but `Available` throws `KilnUnavailableException` naming it. TestKit:
`KilnHarness.ClientSkills` (`AddNode`, `Link`, `Unlock`, `Lock`, `Total`, `Loaded`). C: `kiln.skills.client` v1 (`state`,
`nodes`, `links`; any thread). Evidence: [docs/re/progression.md section 8](../../re/progression.md#8-the-local-players-tree-on-a-game-client-since-020-dev3113).

### From the local player's client: unlock, unlearn, reset
`ClientSkills.Unlock(node)`, `ClientSkills.Unlearn(node)` and `ClientSkills.ResetAll()` (since 0.2.0-dev.32.9, mod API
0.2.37, `Kiln.Skills`; native `kiln.client.skill_input` v1 in kiln-core, `native/core/abi/services/kiln_client_skill_input.h`)
send one skill request for the local player **through the player's own input, exactly as the game's skill screens send
it**, in a hosted world: successive requests work, each confirmed by the hosted world's consumed version. A joined client
is refused (row `client.skill_input` is off there, reason `session`): Kiln has no per-action acknowledgement path for it.
The hosted world's server handles the request as the player's own click: it checks the node, its
links and the skill points, and pays the Runes an unlearn or a reset costs from the bag, the base's chests (and Kiln's
respec sources), or refuses. Kiln adds no rule: what to unlock is the mod's choice (a talent loadout manager, kiln#175).
This is the path for a real player; `GameTree.GameRequest` refuses a player with a client (the game's queued input replaces
a server-side write) and stays a clientless lab tool.

| Member | What |
|---|---|
| `ClientSkills.CanRequest` | a game client whose build Kiln proved the path on (row `client.skill_input`); never throws |
| `Unlock(node)`, `Unlearn(node)`, `ResetAll()` | queue one request: `ClientSkillRequestResult` (`Ok`, `Reason`, `Refusal`: `ClientSkillRefusal` `None`, `Busy`, `Stale`, `ModUnloaded` or `Rejected`; `Request`); node 0 throws; the row off throws `KilnUnavailableException` |
| `ClientSkillRequest` | `Id`, `Action` (`ClientSkillAction`: `Unlock`, `Unlearn`, `ResetAll`), `Node`, `State` (`ClientSkillRequestState`, below), `IsFinal`, `Version` (what Kiln wrote), `Messages` (distinct observation steps since writing, not proof of delivery), `ConfirmedByHost` (only `Consumed`), `Cancel()` (queued only) |
| `RequestHoldMessages` 60, `RequestQueueMilliseconds` 10000 | observation grace without confirmation (not an acknowledgement) and the queue's timeout |

**One request at a time for the whole client** (every mod shares it): wait until `IsFinal`, then send the next one. A final
state is never "unlocked": read the tree (`ClientSkills.Find`, `Unlocked`) afterwards; the client shows the server's tree a
few steps late.

| State | Meaning |
|---|---|
| `Queued` | waiting: the player's own last skill action may not have reached the server yet, or the game's input is not running (a loading screen); `TimedOut` after 10 s |
| `Sent` | in the local player's input; every input message carries it |
| `Consumed` | a host: the hosted world's server ran it (its consumed version is the request's): paid and done, or refused |
| `Applied` | reserved for a joined client (the skill data the server sends back, `PlayerSkillsUi`, changed after the request went out); not reached while joined requests are refused |
| `Delivered` | unchanged for 600 observation steps on a host, without confirmation; despite its name, delivery and execution remain unknown and it does not authorize replacing the action |
| `Superseded` | the player's own skill action replaced it before confirmation (or the player respawned); it may or may not have run, including on a host if the consumed-version sample was missed |
| `TimedOut`, `Cancelled` | queued too long; cancelled while queued, its mod unloaded, its client world stopped |

How it works (the evidence: [docs/re/abilities.md, "The client side of a skill request"](../../re/abilities.md#the-client-side-of-a-skill-request)):
the game's skill screens post `UnlockSkillEvent` (skill 0: reset all) or `UnlearnSkillEvent` into the client world; after
the step's input message, the client's input action writer writes the local player's event into
`ClientPlayerInput.data.unlockSkillAction` {skillId, unlearnSkill, resetAllSkills, versionData}, stamped with the client
world's step; every later message carries the record, and the server's `player_skilltree` runs the action once when its
version differs from the one it consumed last (it stores the version even when it refuses). Kiln writes the same four
fields at kiln.client's observation of the local input writer (the point building input and game input use), right before
the step's message copies the record, with the version **the step before**: a number the game never stamps (its next stamp
is this step's), so the player's own click in the same frame and Kiln's request never share a version (the server would
drop the second). It writes only while the record's last action is zero or a fresh consumed-version sample from the
same hosted session equals it. Even an empty hosted record waits for that sample before choosing its version. Sixty local visits are not an acknowledgement: a stalled server can drop the older queued
inputs and take only the newest. Neither `Applied` (an uncorrelated skill-data change) nor `Delivered` permits replacing
an action. Joined submits refuse before installing any hook or writing anything. Host/joined mode comes from the live session, never from the presence of a fresh sample. The producer also
waits for a matching live client world, kiln.ui's `Play`/`InGame` screen, a living/ready `NetworkActor` (not `Dead` or
`Spawning`), and no `Teleport` component. Its offsets, component hashes and enum values come from kiln.types by name;
missing reflection or UI screen support keeps this producer unavailable. It never writes a request twice.
The action offsets come from the build's reflection (kiln.types), checked against sigdb's captures
of the game's own stores (`client.d/client-skill-input.json`, feature `client.skill_input_sites`), and the stamp's getter
must be the one the observation reads; a build where any of that does not hold leaves the row off with the reason, and
nothing is written.

```csharp
// a saved loadout applied again: reset, then the saved nodes, one request at a time
// (the server unlocks a node only next to one the player has: apply in passes until a pass changes nothing)
async Task Apply(IReadOnlySet<uint> saved)
{
    if (!Client.IsHosting) { Log.Info("Joined loadouts need a safe acknowledgement path first."); return; }
    if (!ClientSkills.CanRequest) { Log.Info(Capabilities.Why(ClientSkills.RequestCapability)); return; }
    await Done(ClientSkills.ResetAll());
    for (var pass = 0; pass < 12; pass++)
    {
        var have = ClientSkills.Unlocked.Select(n => n.Id).ToHashSet();
        var missing = saved.Where(id => !have.Contains(id)).ToList();
        foreach (var id in missing) await Done(ClientSkills.Unlock(id));
        if (missing.Count == 0 || ClientSkills.Unlocked.Count == have.Count) break;
    }
}
async Task Done(ClientSkillRequestResult r)
{
    if (r.Request is not { } q) { Log.Info(r.Reason!); return; }
    while (!q.IsFinal) await Client.NextTick();
    for (var i = 0; i < 10; i++) await Client.NextTick();  // the tree the server sends back
}
```

The whole sample: `mods/samples/TalentLoadout` (Ctrl+Shift+7 saves the nodes you have, Ctrl+Shift+8 applies them).
kiln.log names each request's states (`client.skill_input: request 4 sent: unlock node 0xc01ee111 in player 72's input,
version 5321`, then `... consumed ...` on a host, or `... delivered ...` after 600 observation steps without confirmation).
Builds: game client 27054636 and 27063612 (the old client 26430625 has the same code, but kiln.client's input observation
is off there). **Not checked in a real game yet**: host tests of the rules against a stand-in client and
server with the game's rules, and static checks of the three clients; tell us what you see. C: `kiln.client.skill_input`
v1 (`submit`, `status`, `cancel`; any thread; the first submit hooks the input observation if nothing did yet).

### The reset's price (`SkillRespec.Price`, since 0.2.0-dev.32.11)
Kiln has no paid respec of its own. A mod that charges for a respec reads what the game's reset (the Flame Altar's)
would charge and where it would take it from, and charges with `Items.Take` itself. Kiln.Blocks, server, tick thread,
read-only.

| `SkillRespecPrice` | What |
|---|---|
| `Item`, `ItemDisplayName`, `DisplayName`, `DisplayNameSource` | the reset's item: the game's own (its payer's constant, sigdb `respec/item`; Runes). `DisplayName` is the item's never-empty player-facing name; its source follows the usual game text, Kiln catalog, mod text, derived-name chain |
| `Count` | what the reset charges now: `PointsSpent` narrowed to its payer's unsigned 16-bit argument, or 0 when the world's free-skills flag is on or nothing is spent. A modded tree above 65,535 spent points wraps exactly as the game's reset does (65,536 spent means a count of 0); `PointsSpent` still exposes the full sum |
| `PointsSpent` | the points spent as the reset sums them: Kiln shadow nodes included, a level taken under `PlayerRules.SkillCost` counted as paid |
| `FreeSkills` | the world's free-skills flag, read with the game's own function (sigdb `respec/FreeSkills`); null when it did not resolve. Off on every shipped build Kiln has read (server 26430253 / 27054986, clients 26430625 / 27054636 / 27063612) |
| `Sources` | `SkillRespecSource(Kind, Entity, Holds, Take)` for each source holding the item, in the payer's order: `Bag` (the player), `BaseChest` (the Magic chests of the base the player stands in, only with the right to use the base's storage), `Link` (the player's respec links, `CraftSourceOptions.Respec`, as Kiln's payment takes them: BeforeStationOutputs then AfterStationOutputs links, registration order, every container once, the filter allowing the item). `Take`: what the game would take there for `Count`; 0 everywhere when the sources are short (the game takes nothing then) |
| `Available`, `Affordable` | what the sources hold together; whether it covers `Count` |
| `BaseChestsPay`, `LinksPay` | the base's Magic chests pay (the player's right), the links pay on this server (`crafting.respec_sources`) |
| `Ok`, `Reason` | no price for an entity that is not a player in game, or before the player's points read |

Each source also has a never-empty `DisplayName` and `DisplayNameSource`: the game's renamed-container text, else the
entity's existing template-name chain, else a readable kind/entity name (`Bag` for the player's bag). Names are captured
with the price on the tick thread; displaying a source later does not read the entity or require the tick thread.
Missing optional name services do not hide price data.

Native: `KilnStationsApi.respec_sources` (kiln-items, appended; `KilnRespecPayInfo`, `KilnRespecSource`). Host test:
`native/services/items/tests/respec_price_logic_test.sh`; the sigdb probe on static copies: `respec_price_sigdb_test.py`.

### Respec and loadout mods: a recipe
Kiln gives the data; the mod decides the policy (free or paid, where) and does the work. All three APIs, no
`GameTree.Simulate`, no peer-id bits:

```csharp
// server side, tick thread (a message handler or a command). `build`: the player's saved node id + level pairs.
async Task<string> Load(EntityId player, IReadOnlyList<SkillBuildNode> build, bool paid)
{
    // 1. who may choose the world's policy: the host's own character, or an admin (a dedicated server has no host)
    bool canSetPolicy = Game.IsHostPlayer(player) || Players.Find(player) is { IsAdmin: true };

    // 2. can the build be restored on top of the tree the player has now?
    var check = Progression.CheckBuild(player, build);
    if (check.Problem == SkillBuildProblem.NeedsReset)
    {
        // since 0.2.0-dev.33.2: is the build valid on the empty tree a reset leaves? Ask before the player pays or resets
        var afterReset = Progression.CheckBuildAfterReset(player, build);
        if (!afterReset.Ok) return afterReset.Reason;
        if (!paid)
        {
            // simplest fair rule: let the game charge its own price at the Flame Altar, then restore for free
            return "Reset your skills at a Flame Altar first, then load the build.";
        }
        // 3. or charge exactly what the game's reset would, from the same places, in the same order
        var price = SkillRespec.Price(player);
        if (!price.Affordable) return $"A reset costs {price.Count} {price.ItemDisplayName}; you have {price.Available}.";
        foreach (var s in price.Sources.Where(s => s.Take > 0))      // dry runs first: nothing moves unless all can
            if ((await Items.Take(s.Entity, price.Item, s.Take, dryRun: true)).Status != ItemsStatus.Done)
                return "The price could not be taken; nothing was charged.";
        foreach (var s in price.Sources.Where(s => s.Take > 0))
            await Items.Take(s.Entity, price.Item, s.Take);          // a failure here: give back what was taken
        await Progression.Respec(player);                            // the free reset; the price is paid
        check = Progression.CheckBuild(player, build);               // again, on the tree the reset left
    }
    if (!check.Ok) return check.Reason;

    // 4. restore: one Unlock per entry, in order, each after the last completed
    foreach (var node in check.Order)
    {
        var r = await Progression.Unlock(player, node);
        if (!r.Ok) return $"Stopped at {check.Order.Count} unlocks: {r.Reason}. Load again to finish.";
    }
    return "Build loaded.";
}
```

- `CheckBuildAfterReset(player, build)` answers "valid after a reset" without the reset, from the same game
  rules (see [Checking a build against an empty tree](progression.md#checking-a-build-against-an-empty-tree-checkbuildafterreset)):
  no `GameTree.Simulate` and no 256-step cap. Its `Order` is for the empty tree, so the recipe checks again after the reset.
- `CheckBuild` is read-only and answers for this step: run the order at once and stop at the first failed `Unlock`;
  loading again later finishes a partial restore without another reset (the tree is then a subset of the build).
- Keep one busy flag per player, not one for the whole server: unlocks complete two steps apart, so a big build takes
  seconds.
- `Game.IsHost` / `IsHostPlayer` replace the peer-id test; `SkillRespec.Price` replaces a hand-made price (bag only,
  without the base's chests, the links, shadow nodes or skill-cost discounts).

### The SKILLS page past 256 nodes: `skills.page_overflow` (since 0.2.0-dev.33)
kiln#274. The page's UI state block (`SkillTreePageState`, 0x5e08 bytes) has fixed arrays: 256 node entries, 32 roots,
512 links, 8 neighbours per entry and 256 visited ids for the respec walk. The game's `Init` fills them from the UI's
node records and stops at each cap, so a 264-node tree drew 256 nodes and `SkillTreeCanvas.Nodes` listed 256. Kiln
hooks eight of the page's functions (`skills/TreePageInit`, `Update`, `RootWalk`, `CanUnlearn`, `DrawNodes`,
`DrawNode`, `DrawLink`, `BestNode` in `sigdb/symbols/client.d/skills-page.json`) and keeps the game's state block the same size.

- **Within the caps** every hook passes straight to the game: the page is the game's own.
- **Another DLL's tree on the page** should appear even when the game tree exceeds a cap (not yet seen in a real
  game). Kiln calls the next `skills/TreePageUpdate` hook each frame. While Kiln serves the game tree it passes zero
  links so the game's update skips its link loop. A DLL can replace the lists with its own nodes and links. The
  game draws that tree within its usual limits of 256 nodes, 512 links, 32 roots and 8 neighbours per node.
  When the DLL calls `skills/TreePageInit` to restore the game tree, Kiln clears the old selection and should
  show the full game tree that frame.
- **Past any cap** the game's `Init` still runs, then Kiln keeps the whole tree in its own copy: every node's entry,
  the roots, the links and each node's neighbours (up to 4096 nodes and 16384 links). Each frame it projects every node as the game
  does, then runs the game's own per-node code for each of them through a few entries of the block: the hover test and
  `DrawNode` (icon, frame, unlock glow, click to learn), `DrawLink` for every link, `BestNode` for the cost badge, and
  the respec walk with `CanUnlearn` over the whole tree. Between frames the block holds only the nodes the page points
  at (the active, picked, selected, hovered and nearest ones), so the tooltip, the learn and unlearn input and the
  gamepad pick read the right node. Hover timing, the hover sound and the selection lock behave as in the game.
- **When the open tree changes**, Kiln keeps hover and selection by node ID for nodes that remain. A tree that
  shrinks under the caps returns to the game's own page. Learning and unlearning update each frame without a rebuild.
  After a world change or an idle page eviction, the page starts with fresh picks when its records are available.
- **A fault** (a read or write Kiln could not make) turns the feature off until the game restarts: the open page is
  rebuilt by the game's own `Init`, so it shows the first 256 nodes again, and kiln.log says so.

`SkillTreeCanvas.Nodes` lists every node while it is on (`KILN_SKILLS_CANVAS_MAX_NODES` is 4096). Capability
`skills.page_overflow` (class 4, client only) is qualified (static) on clients 27054636, 27063612, 27093864, 27234833 and
27410447. We measured hook behaviour on 27093864. On the other four builds the hooked functions and every function they
call are the same instructions (`native/services/skills/tests/page_overflow_sigdb_test.py`); 26430625 stays off.
The host emulator (`native/services/skills/tests/test_page_overflow.cpp`) compares frames under the caps, checks all
264 drawn nodes and their links, and exercises hover, learning and refunds on selected nodes beyond slot 256.
**Seen in a real game** (a mod author's report, 2026-12-26: client 27410447, 0.2.0-dev.33.36, hosted and joined to a dedicated
server): a tree of 320 nodes (243 of the game's and 77 shadow nodes, 69 added links) is drawn whole, nodes of both kinds
can be learned, and they are still there in later sessions. Refunds past 256 nodes have not been reported yet. The
game's request to centre the page on opening still finds only the first 256 nodes.

**A game tree another mod made bigger than 256 nodes** (kiln#395; not yet seen in a real game). Kiln builds on such a
tree: every game node goes into Kiln's copy byte for byte, whatever its position, and every node a mod adds is a shadow
node (the other mod's limit is not Kiln's to fill).

- **What Kiln can't see there.** The game has 256 bits for "learned", one per tree position, so only the other mod knows
  which game nodes past position 255 a character has learned (Kiln sees one only if the game's own list holds it).
- **The rule: Kiln never answers "not connected" for something it can't see.** On such a tree the game's (or the other
  mod's) own connectivity check answers first, and Kiln changes the answer in two cases only. A join's "no" becomes "yes"
  when a learned shadow node reaches game nodes the check doesn't, and nothing Kiln sees is cut off for certain. An unlearn's
  answer changes only when Kiln's own nodes decide it, whatever the unseen nodes are.
- **The login repair and the refund after an over-budget reset** take out only what is cut off either way. Doubtful nodes
  stay as they are, and kiln.log says so once. If the join check then says they are not linked, only the unlinked nodes are
  taken out and it is asked again (the guard's section above).
- **Not covered:** what the other mod's own check answers, and whether it runs at all, is that mod's code. A character
  that keeps nodes only a removed Kiln mod's shadow node held can still fail that check.
- A tree of 256 nodes or fewer has none of this: the same checks, the same answers as before.
- kiln.log notes it once when Kiln serves such a tree. A passive node shown as a plain ring is normal: the game has no
  picture for passive nodes.

### The purchase burst on the node bought: `skills.purchase_burst` (since 0.2.0-dev.33.17)
KR-G3ZC, found by Goose (author of Flameborn Skills). When a node is bought, the SKILLS page flashes a short highlight
(0.5 s) over it. The game draws that flash off the node: `skills/TreePageDrawNode` reads the entry's canvas-local
position (entry +4 / +8, the page's `pos × zoom`) for it, while the node itself, drawn just before, sits at the
screen-space centre the same function stores in the entry (+0xc / +0x10). The flash misses the node by the canvas'
screen origin and pan. Kiln changes the two displacement bytes of the flash's reads (`movss xmm1,[rdi+4]` …
`movss xmm0,[rdi+8]` become `[rdi+0xc]` / `[rdi+0x10]`; `skills/TreePageBurstX` / `Y` in
`sigdb/symbols/client.d/skills-burst.json`) once while kiln.skills loads, before the page can draw, through
kiln.internal.hooks v2 `patch_code`. kiln.hooks records them as Kiln's own change. The RE notes are in
[game-ui.md](../../re/game-ui.md#the-skills-pages-purchase-burst-kr-g3zc-clients-2643062527410447-020-dev3317-dis).

- **The switch.** On by default. To turn it off, set `"purchaseBurstFix": false` in `kiln/config/skills.json` (or the
  active profile's config directory) and restart the game. Off, the game's own flash is drawn, and the capability row
  says `policy` (switched off; its text adds when another mod's fix draws the flash on the node all the same).
- **The row.** `skills.purchase_burst` is available while the flash is drawn on the node: through Kiln's change, or
  through another mod's change Kiln found in place (kiln.log says which). Otherwise it is unavailable with the reason.
- **With Flameborn Skills (or any mod with the same fix).** Kiln checks all 13 bytes of the two reads first. If both
  bytes already read +0xc / +0x10 (the mod changed them first), Kiln leaves them as they are, writes one line in
  kiln.log, and records nothing as its own, so it never undoes them. Kiln's change goes in while the game starts, so
  it normally comes first, and the mod then finds the bytes already reading the centre. Goose says Flameborn now
  checks only these 13 bytes so the two can coexist; how Flameborn treats the fixed form is Flameborn's own check
  (not seen here), but the flash is on the node either way. When the game exits, kiln.skills puts back only the bytes
  it changed, and only while they still read what Kiln wrote: a byte someone changed since stays theirs.
- **Anything else refuses the fix**, and Kiln writes nothing: other bytes in the 13 (`conflict`, someone else hooked
  or patched them), other offsets in the exe file itself (`symbol-missing`), or no kiln.internal.hooks table
  (`service-missing`; Kiln never writes code directly). A `patch_code` failure is `faulted`; when the second byte
  fails, the first goes back.
- **With `skills.page_overflow`.** Its detour on DrawNode relocates at most 20 bytes of the function's start. The
  flash's reads are 0x39e bytes in. Past 256 nodes it writes the same +4 / +8 for its stand-in entries and runs the
  game's DrawNode, so the fixed flash lands on those nodes too.

Capability `skills.purchase_burst` (class 4, client only) is qualified (static) on clients 27054636, 27063612, 27093864,
27234833 and 27410447: DrawNode is the same instructions on all five, the flash's reads are 0x39e bytes in on each, and
the screen centre is stored on every path to them (`native/services/skills/tests/purchase_burst_sigdb_test.py`). On
26430625 DrawNode does not resolve, so the row stays off there. The rules (`purchase_burst_logic.h`) are checked
against a fake of the game's bytes (`test_purchase_burst.cpp`: applied, mod first, other shapes refused, restore),
through `native/services/skills/tests/purchase_burst_test.sh`. In-game confirmation is pending.

### The game's skill-tree page: highlights and the view (since 0.2.0-dev.32.14)
`SkillTreeCanvas` (`Kiln.Skills`; native `kiln.skills.canvas`, `native/core/abi/services/kiln_skills_canvas.h`) works on
the game's own skill-tree page on this client: it reads the nodes the page shows and where, puts a mod's highlights on
them, and moves the page's view with the game's own glide. It is for search mods (type a skill's name, its nodes light up
and the view glides to them) and guides. Client only, and nothing is sent: the page itself is not changed, apart from the
glide. How the game keeps the page (its draw function, the UI's state blocks, the glide's fields) comes from GreeneyeDS'
Find mod ([find-enshrouded](https://github.com/Greeneye0/find-enshrouded) `src/skills.cpp`, MIT); Kiln reads it again
through its own sigdb names, per game build.

| Member | What |
|---|---|
| `SkillTreeCanvas.Available` | the page can be read and moved here (a game client, a qualified build, nothing faulted); never throws |
| `IsOpen` | the page drew in the last quarter second (the Skills page, the Skills tab of the tabbed menu or the backpack, Reskill); never throws |
| `View` | `SkillTreeView`: `Zoom`, `Center` (canvas units), `Visible` (the view's rectangle, client pixels), `PixelsPerCanvasUnit`, `AgeMilliseconds`, `CanvasToScreen`, `ScreenToCanvas`; null while the page is closed |
| `Nodes` | `SkillTreeCanvasNode`: `Id`, `Type`, `Position` (the node's place on the canvas), `Screen` (client pixels), `Visible` (inside the view), `DisplayName` (never null), `DisplayNameSource`; empty while closed |
| `FindNodes(text)` | the nodes whose `DisplayName` contains the text, case ignored |
| `Highlight(id or ids or displayName, style)` | a `SkillTreeHighlight` on those nodes for the calling mod, in `SkillTreeCanvasResult.Highlight` |
| `Unhighlight(h)`, `ClearHighlights()`, `Highlights` | remove one, remove the calling mod's, list the calling mod's |
| `CenterOn(id or displayName or canvas point)`, `PanBy(pixels)` | the game's glide of the view (0.65 seconds), at the page's next draw |

```csharp
// a search box's result: every node of that name lights up and the view glides to them
SkillTreeCanvasResult Show(string name)
{
    if (!SkillTreeCanvas.Available) return new(SkillTreeCanvasRefusal.Unavailable, Capabilities.Why(SkillTreeCanvas.Capability));
    SkillTreeCanvas.ClearHighlights();
    var lit = SkillTreeCanvas.Highlight(name, SkillTreeHighlightStyle.Default with { Duration = TimeSpan.FromSeconds(8) });
    if (!lit.Ok) return lit;               // NotOpen: the page is closed; UnknownNode: no node of that name on it
    return SkillTreeCanvas.CenterOn(name); // the middle of every node of that name
}
```

**Refusals.** Every call that acts returns a `SkillTreeCanvasResult` (`Ok`, `Refusal`, `Reason`; an `IKilnResult`); none throws for a state of
the game: `NotOnClient` (a dedicated server), `Unavailable` (the row is off; `Reason` says why), `NotOpen` (the page is
closed, or was not drawn since the first read: try again on the next frame), `UnknownNode` (an id or a name that is not
on the open page), `InvalidArgument` (no nodes, an empty name, a point that is not finite), `ModUnloaded` (a late call:
code of a mod that already unloaded, from its own thread, a timer or an await; it does nothing; since 1.0). A name matches a node's
`DisplayName` exactly, case ignored; attribute nodes share names, so one name can be many nodes. `View` and `Nodes` throw
`KilnUnavailableException` naming `skills.canvas` when it is off; `Available` and `IsOpen` never throw.

**Highlights** belong to the mod that made them. They end when it unloads, when the client world changes (another world,
the main menu), at `Remove`/`Dispose`/`Unhighlight`, or after the style's `Duration` (fading in its last 0.6 seconds).
`SkillTreeHighlightStyle`: `Color` (its alpha is the strongest opacity), `Shape` (`Ring`, `Disc`, `Square`), `Size` (a
factor of Kiln's node size), `Pulse` (1.2 seconds a beat, as Find's), `Thickness` (pixels at the game's UI scale 1),
`Duration`; `SkillTreeHighlightStyle.Default` is a gold pulsing ring. Set `SkillTreeHighlight.Style` to change one in place.
Kiln draws them on its overlay over the page at the nodes' places every frame, so they follow the zoom and the glide,
and they are clipped to the view (a node outside it gets none). They are drawn over the game's hover card. Kiln's node
size is its own (72 UI units at zoom 1): the page's own node widths are in the game's UI bundle, which Kiln does not read
for this.

**The view.** `CenterOn` and `PanBy` ask the game's own glide: at the page's next draw Kiln writes where the view glides
from (the centre it showed), the new centre and target, and the start time on the UI's clock, as Find does. One glide
waits at a time: a newer one replaces it, and it is dropped after 2 seconds without a draw (the page closed). A mod's
waiting glide is dropped when it unloads.

**Where it comes from.** Every way to the tree ends in the page's draw function (`skills/TreePage`), which Kiln links.
While a mod read the page in the last 5 seconds (or has highlights), Kiln copies the page before each draw: it finds the
UI system behind a widget of an empty layer of its own (Find's probe; again only when the system it found no
longer checks out), walks the UI's state store for the
tree's block and its canvas block by the hashes and sizes the page passes for them (captured per build), and copies the
view's numbers and each node's id, type and `uiPosition`. The walk is bounded and allocates nothing (a chain that loops
or a store past Kiln's bounds is a fault), a failed read of the store's blocks is a fault, the glide is written only into
a canvas block the store lists in that frame, and a store that lists the canvas block only at another size than the one
measured (0x248 bytes, Find's) turns the row off with that size. A node shows at view origin + middle + pivot - scaled centre +
zoom × position (game UI units), mapped to client pixels with the game's UI scale (`kiln.ui.theme`) as `MapView` does.
Reads answer from that copy on any thread (`View.AgeMilliseconds`).

Capability `skills.canvas` (sigdb, `client.d/skills-canvas.json`): qualified on client 27063612, the build Find's
offsets are for, and on 27054636, 27093864, 27234833 and 27410447, where every name resolves to the same value and the page's code (its draw
function, the probe's functions, the state store's lookup and what they call) is the same instructions (checked statically);
26430625 has another layout and stays off. Off on a dedicated server and after a fault (until the game restarts). Not
yet tried in a real game: the probe, the walk, the copy, the glide and the highlights' place on the screen are proven
on static copies of the game and in host tests only (`native/services/skills/tests/canvas_test.sh`,
`managed/tests/Kiln.Players.Tests/SkillTreeCanvasTests.cs`). C: `kiln.skills.canvas` v1 (`state`, `nodes`, `glide`,
`cancel`; any thread). Thanks GreeneyeDS.

### The SKILLS page's labels and node colours (since 0.2.0-dev.33.4)
kiln#283 (cykel-far): move the page's spec labels (Survivor, Ranger, Wizard, ...), add a label for a mod section that
looks like the game's own, read the labels, and give nodes (or a whole section) their own colour. Kiln does not draw
look-alikes: the game draws everything, in its own font, size, opening fade and zoom. Kiln only changes the data the
page reads. **Client look only.** A vanilla client and the server never see any of it, and none of it is in the tree
resource, the save or the join check. The node's class still decides the rules.

```json
{ "format": 1,
  "gameTree": {
    "nodes": [ { "guid": "0b9f6f5e-2d4f-4a43-9a43-6d3f2f8e1a01", "name": "sb_start", "entry": true, "position": [7000, 4300],
                 "cost": 1, "like": "0xcfa5985b", "color": "#b04cff", "linkColor": "#8072ff" } ],
    "edits": [ { "node": "0x81d8b64f", "color": { "idle": "#6a3d8f", "activated": "#d08cff" } } ],
    "labels": [
      { "label": "0x65c29ce6", "direction": 20, "distance": 2000 },
      { "label": "0xd29d208f", "hidden": true },
      { "name": "spellblade", "text": { "*": "Spellblade", "de": "Zauberklinge" }, "position": [7000, 4000], "class": "Mage" },
      { "name": "hexer", "text": "Hexer", "direction": 300, "distance": 1800, "color": "#b04cff", "intensity": 1 } ] } }
```
```csharp
// read them: what the page draws now (the game's, changed ones and mods' own); off on a server and unqualified builds
if (Capabilities.Is(SkillTreeCanvas.LabelsCapability))
    foreach (var l in SkillTreeCanvas.Labels)
        Log.Info($"{l.DisplayName} at {l.Position} ({l.Direction} deg, {l.Distance}) {l.Source} {l.Mod}");
// from code: labels replace this mod's earlier code labels ([] takes them back); never baked
GameTree.DefineJson("""{"labels": [{"name": "spellblade", "text": "Spellblade", "position": [7000, 4000], "class": "Mage"}]}""");
GameTree.Define(new GameNodeDefinition { Guid = new Guid("0b9f6f5e-2d4f-4a43-9a43-6d3f2f8e1a01"), Name = "sb_start", Entry = true, Position = (7000, 4300), Color = new Color(0xb0, 0x4c, 0xff), LinkColor = new Color(0x80, 0x72, 0xff) });
GameTree.Edit(new GameNodeEdit(0x81d8b64f) { Color = new Color(0x6a, 0x3d, 0x8f), LinkColor = new Color(0x80, 0x72, 0xff) });
```

**Labels** (`gameTree.labels`, define's `"labels"`, a boot document's `"labels"`):

| Field | What |
|---|---|
| `label` | one of the game's labels, by its tag id `"0x<id>"` or its GUID (table below): that label changes. Without it, a new label |
| `name` | a new label's key in its mod (default: its text): the same name again replaces it |
| `text` | a string (every language) or `{"*": .., "en": .., ..}`, through kiln.content's texts like a node's. On a game label: its own text instead of the game's |
| `position` | `[x, y]` in tree units (a node's space). The game stores a whole degree around the tree's centre and a distance from its centre ring, so a label lands within half a degree of the point. Not together with `direction` / `distance` |
| `direction`, `distance` | the game's own form: whole degrees around the centre (0 along +x, 90 along +y; any number, kept in 0 to 359 as the game's own are) and tree units out from the ring (the game's: 1500 to 2100) |
| `class` | `Warrior`, `Mage`, `Ranger`, `Neutral` (`None`): the colour of the game's labels of that class, at their highest intensity. Neutral has no game label, so it takes the game's neutral key colour. A new label's default is Neutral |
| `color` | `"#rrggbb"` or `"#rrggbbaa"`, applied after `class`. Red, green and blue replace the colour, and alpha only when it is written |
| `intensity` | the colour's intensity (the game's labels use 0.7 and 1) |
| `primary` | which of the page's two opening fades it follows (the game's labels are all primary; a new one: true) |
| `hidden` | `true`: not drawn; `false`: shown again (undoing an earlier mod's hide) |

- **Several mods.** Changes to one game label apply in mod-id order, then definition order. A later field wins, as
  for edits. The game's labels keep their order (minus hidden ones), and new labels follow. A label that names no game
  label is logged once in kiln.log, and the rest still apply.
- **Texts.** A new label (and a game label given text) is drawn under a GUID made from the mod id and its name (or the
  game label's tag id): every client gets the same one. Its text goes to the game's loca through kiln.content, as a
  node's does. A game label without `text` keeps the game's text in every language.
- **When.** A file's labels are read at boot. Code labels (`GameTree.DefineJson`) take effect at the page's next frame,
  and a mod that unloads takes its labels with it. Nothing waits for a world.

The game's twelve labels (client 27234833, the same on 27054636, 27063612 and 27093864; all primary). The GUID is in
.NET text form:

| Label | Tag id | GUID | Direction | Distance | Colour | Intensity |
|---|---|---|---|---|---|---|
| Survivor | `0x1b1c2cd3` | `5e71966e-c9ea-40a0-aa94-6fce6b40aa1e` | 225 | 1800 | `#67b62c` | 0.7 |
| Beastmaster | `0x5c030681` | `d7bf218c-d705-4249-b3ec-8ed232a6ed8c` | 255 | 1700 | `#67b62c` | 1 |
| Ranger | `0x8fb8af89` | `05989a1e-f028-40b4-87c5-475577b34332` | 285 | 1850 | `#67b62c` | 1 |
| Assassin | `0x921b2acc` | `e68d76cf-969c-4a18-83f2-7f9ab50eff4d` | 315 | 1900 | `#67b62c` | 1 |
| Trickster | `0x862785d7` | `e95d023e-823b-4677-9d54-9827d9d0cd68` | 345 | 1650 | `#4088d5` | 0.7 |
| Wizard | `0x65c29ce6` | `0ca66911-85a4-4435-86f6-a5ba11637264` | 15 | 1900 | `#4088d5` | 1 |
| Healer | `0x423de6b6` | `3ed52660-8a5d-4c3c-a517-8de8c3e07be4` | 45 | 1600 | `#4088d5` | 1 |
| Battlemage | `0xd29d208f` | `231c6a9f-812d-4fbc-adca-9104b1a7bf6c` | 75 | 1500 | `#4088d5` | 0.7 |
| Tank | `0xe398c51e` | `be12dca4-2c75-481d-85dc-0b711c997ba2` | 105 | 1750 | `#c94c4c` | 0.7 |
| Warrior | `0xe16231ce` | `3bd57695-b735-4b2d-abc8-1baec95fa979` | 135 | 1850 | `#c94c4c` | 0.7 |
| Barbarian | `0x5f836483` | `072d6853-9b43-4ba7-b93f-398891f47f22` | 165 | 2100 | `#c94c4c` | 0.7 |
| Athlete | `0xbff96bd6` | `1c97fbbe-2631-4a18-a901-4c28df62675a` | 195 | 1800 | `#c94c4c` | 0.7 |

The centre is (4000, 4000) and the ring radius is 837 tree units, so a label's point is centre + (837 + distance) ×
(cos, sin)(direction). Kiln reads all three values from the game.

**Node colours** (`color` on a node definition or an edit; C# `GameNodeDefinition.Color`, `GameNodeEdit.Color`):
`"#rrggbb"` (or `#rrggbbaa`) sets the node's glow (idle: learnable but not learned; activated: learned) and its hover
card's tint. `{"idle", "activated", "key"}` sets them one by one. Red, green and blue replace the colour, alpha only
when written, and the game's intensity stays.
- **A section's colour.** A coloured `entry` node (or a [mod's root](#a-mods-own-root-a-sections-start-at-the-inner-ring-kiln355-since-020-dev3319), since 0.2.0-dev.33.19) colours its section: every Kiln node linked to it through Kiln nodes
  takes the entry's colour unless it has its own. Game nodes stop the spread. Where two sections touch, the nearer entry
  wins (ties go to the earlier entry). A node's own colour does not spread. An edit colours the game node it edits (the
  last mod's edit wins).
- The node's frame textures still follow its type. A colour-only edit leaves the tree resource unchanged.

**Incoming links.** Set `linkColor` on a node or edit (`GameNodeDefinition.LinkColor`, `GameNodeEdit.LinkColor`).
For a link from A to B, B supplies the colour even if you unlock A from B. An entry's `linkColor` supplies a section
default by the same nearest-entry rule, independently of `color`. A node can override either one or both.
The page still chooses the active, candidate or inactive style. Kiln tints its core and glow, keeping both intensities.
`"#8072ff"` preserves their separate alpha values and `"#8072ff80"` sets both to 128. In C#, alpha 255 preserves
the game's alpha. Leave the field out (C# `null`) when replacing your definition or edit to drop that override.
Check `Capabilities.Is(SkillTreeCanvas.LinkColorsCapability)` on the client for support.

**How.** The labels are the UI bundle's `menu.skilltree.classHints`. One function draws them (`skills/ClassHints`, once a
frame while the page is open), and nothing else reads them. Before it runs, when the mods' labels have changed, Kiln writes the game's rows as
the mods changed them, then the mods' own rows, into memory within reach of the bundle. It then points the list's header
(a self-relative offset and a count) at that copy. With no change left, Kiln puts the game's header back. The game draws
the copy as its own labels. For colours, the page picks a node's glow pair and its hover card's key colour by the class of
the node's page record. Around the draw of a coloured node (`skills/TreePageDrawNodeVisual`, `skills/TreePageDrawTooltip`),
Kiln puts the node's colour in that class's slot of the bundle and restores the game's colour right after the call. All
of this runs on the UI thread. If the game loaded the bundle's few bytes read-only (a plain `PAGE_READONLY` private page),
Kiln makes only the page holding them writable, once per bundle, and logs it. Any other protection turns the row off.

`SkillTreeCanvas.Labels` (`SkillTreeCanvasLabel`: `TagId`, `GameTagId`, `Label`, `Position` in canvas units,
`Direction`, `Distance`, `Color`, `Intensity`, `Primary`, `Source` (`Game`, `ChangedByMod`, `Mod`), `Mod`,
`DisplayName` (never null: the game's text, else the mod's, else `skill_label_<tag>`), `DisplayNameSource`) lists what
the page draws: the game's labels as mods changed them (hidden ones left out), then the mods' own. It works whether or
not the page is open. It is empty while the game has not loaded its UI data yet. It throws
`KilnUnavailableException` naming `skills.labels` when that row is off or on a dedicated server.
C: `kiln.skills.canvas` v2 `labels(out, capacity, out_count)` (`KilnSkillsCanvasLabel`, 120 bytes).

The class 4 client capabilities `skills.labels`, `skills.node_colors`, `skills.link_colors` and `skills.tooltip_values`
in `client.d/skills-look.json` are statically qualified on 27054636, 27063612, 27093864, 27234833 and 27410447. Labels
and node colours were measured on 27093864 and links and tooltip values on 27234833. Across all five builds every
constant matches, and the hooked functions and what they call are the same instructions
(`native/services/skills/tests/look_sigdb_test.py`). 26430625 stays off. A row is lowered on an unqualified build, a
missing name, a hook or tap that does not install, or a fault (a read or write Kiln could not make, until the game
restarts: the page draws the game's own, or level-one text for `skills.tooltip_values`). Host tests:
`native/services/skills/tests/test_look.cpp` (the game's twelve labels: moves, recolours, retexts, hides, new labels,
several mods, sections' colours, incoming link tints and tap lifecycle),
`native/services/skills/tests/tree_edit_test.cpp` (level-scaled description expansion, tag publishing and simulated tap
selection), `managed/tests/Kiln.Players.Tests/SkillTreeCanvasTests.cs` and
`managed/tests/Kiln.Players.Tests/GameTreeEditTests.cs`. **Seen in a real game** (a mod
author's report, 2026-12-26: client 27410447, 0.2.0-dev.33.36): all twelve of the game's labels moved with `direction` and
`distance` are drawn at their new places in the game's font, colour and opening fade, also while the page is zoomed and
panned. Not yet tried in one: a label's colour, text, `hidden`, new labels, and the node and link colours.

For links a checked tap runs inside `skills/TreePageDrawLink` after the game selects the destination and style.
That also covers the stand-in entries used by `skills.page_overflow` on trees over 256 nodes. The renderer gets
a private copy of the selected style for this draw. The shared bundle stays unchanged.

## B. Kiln talent trees

### Data (the same `skills/*.json`, key `"trees"`)
```json
{ "format": 1, "trees": [ {
  "id": "mymod:ember", "name": { "en": "Ember Arts", "de": "Glutkünste" }, "description": { "en": "..." },
  "points": { "start": 1, "perLevel": 1 },          // or { "share": 0.5 }: half the game's skill-point total
  "menu": { "en": "Ember Arts" }, "key": "K", "respec": true,
  "nodes": [
    { "id": "kindle", "name": { "en": "Kindle" }, "description": { "en": "+1 Intelligence per level." },
      "col": 1, "row": 0, "cost": 1, "maxLevel": 3, "icon": "icons/kindle.png",
      "effects": [ { "attribute": "Intelligence", "amount": 1 } ] },
    { "id": "skin", "col": 2, "row": 1, "cost": 2, "requires": ["kindle"], "effects": [ { "gameNode": "0xa598792e" } ] },
    { "id": "step", "col": 1, "row": 2, "requires": ["hearth", "skin"], "pointsSpent": 3, "level": 10,
      "effects": [ { "buff": "MyMod_Warmth", "refresh": 30 }, { "ability": "mymod:flame-step" } ] } ] } ] }
```
Kiln loads the trees of every loaded mod at its first service tick (`Kiln.SkillsStartup`); a data-only mod needs no
code. Code may also call `Skills.LoadTrees()` (the calling mod's folder) or `Skills.Register(tree)`.

| Node field | Meaning |
|---|---|
| `id`, `name`, `description`, `icon` | the save key (never change), texts per language, a PNG relative to the mod folder |
| `col`, `row` | grid cell (0..31), drawn top-left first |
| `cost`, `maxLevel` | points per level; levels 1..99 |
| `requires`, `requireAll` | nodes of this tree: any one of them (all, with `requireAll`) taken first; drawn as links |
| `pointsSpent`, `level` | tiers: points spent in this tree; the character level |

| Effect | What runs (server, while the node is taken; re-applied at joins and level changes) |
|---|---|
| `{"attribute": "Strength", "amount": n}` | the game's attribute-node program (`937e39f4`, the "+1 Strength" kind) with n × level on the player. Names: Strength, Constitution, Intelligence, Spirit, Dexterity, Endurance (`TalentAttributes`; matched in the lab per attribute component). Lab: "Strength 1 -> 3 (+2 from the talent)", back to 1 at lock |
| `{"gameNode": "0x<id>"}` | a game node's effect for this player: its program with its own config values (`SkillIdComponent`), as the game runs it for its own unlocks; the node is not unlocked in the game's tree |
| `{"program": "<guid>", "configs": {...}}` | any Impact program kept running on the player (root = the player) |
| `{"gameNode": "0x<id>"}`, levels | since 0.2.0-dev.32.37 a game node with levels also gets the game's `Level {.., storage = {level, 99}}` component, with the talent's level (at most the node's last), so its scaled configs grow with it (as the game's own skill impacts and Kiln's shadow nodes); a node that only unlocks an ability has no program and runs nothing here |
| C#: `TalentEffect.LevelledProgram(program, "0x<config id>")` | the same, with the node's level in that float config; it starts again when the level changes (what building blocks' talents use) |
| `{"buff": "<GUID or clone name>", "refresh": s}` | a game buff or a kiln.gamedata buff clone (`buffs.add`), applied for refresh + 5 s and renewed every refresh. It ends within that time after a lock (Kiln can't take a game buff off early) |
| `{"ability": "<id>"}` | a Kiln.Abilities ability only players with this node may cast (`AbilityCastEvent` canceled with "needs the talent ...") |
| C#: `TalentEffect.Callback(apply, remove)` | code, as the tree's mod, on the tick thread |

Perks: a perk is an item's, so a talent gives one through a buff, a program or code. A perk clone's own effect is a
buff (`impactValues.BuffType`), and its program can run through `program`.

### C#
```csharp
Skills.Register(new TalentTree
{
    Id = "mymod:talents", Name = UiText.Of(("en", "Talents"), ("de", "Talente")),
    Points = TalentPoints.Own(start: 1, perLevel: 1),            // .ShareOfGame(0.5), .Custom(holder => n)
    MenuEntry = "Talents", Key = "K",
    Nodes =
    [
        new TalentNode { Id = "a", Name = "Strong", Column = 0, Row = 0, Effects = [TalentEffect.Attribute(TalentAttributes.Strength, 2)] },
        new TalentNode { Id = "b", Name = "Lucky", Column = 1, Row = 1, Requires = ["a"], MaxLevel = 2,
                         Effects = [TalentEffect.Callback(ctx => Give(ctx.Player), ctx => Take(ctx.Player))] },
    ],
    OnChanged = c => Log.Info($"{c.Holder} {c.Kind} {c.Node}"),
});
// server, tick thread
var h = Skills.HolderOf(player);                                  // TalentHolder(SteamId, Entity) { Character }; HolderOf(characterKey) offline
Skills.Unlock("mymod:talents", "a", h);                           // TalentResult(Ok, Reason, Level, Points)
Skills.Lock / Respec / Grant(tree, h, points) / Points(tree, h) / State(tree, h) / LevelOf / Has(player, tree, node)
var s = Skills.State("mymod:talents", h);                         // a copy: s.Levels, s.Granted, s.Revision; writing it changes nothing
int level = Skills.LevelOf("mymod:talents", "a", h);              // one node: no copy, fine in every step (State copies all levels: keep it, ask again on TalentChangedEvent)
[Subscribe] void OnUnlocking(TalentUnlockingEvent e) { if (...) { e.Reason = "not yet"; e.Cancel(); } }
[Subscribe] void OnChanged(TalentChangedEvent e) { ... }
```

### Rules
- **State:** carried character data `"talents:<tree id>"` of Kiln.Skills' data owner (`kiln-skills`): `Levels`,
  `Granted`, `LastLevel`, `LastGameTotal`, `Revision`. Every tree's state lives there, so a mod reload or a tree that
  moves to another mod keeps every character's unlocks. Per character (the game's CharacterId), and it **follows the
  character** to other worlds and servers with a Kiln client ([character-data.md](character-data.md)); a vanilla client's stays on that
  server, per character. The player need not be online: `Skills.HolderOf(characterKey)`. On a build without the game's character id
  it falls back to the account's data (Steam id, else account id, else the host key 1 for the host of a local game). With none of these
  the state lasts the session only, and the shadow table warns "has no character, Steam or account id: their shadow nodes are kept for this session only".
- **From before characters:** state filed under a Steam id, account id or host key moves once, to the first character that loads it.
- **A client's copy is client-side and editable**, like the game's character save. When one comes in, Kiln.Skills checks it as the game checks a
  tree at login: levels cut to `MaxLevel`, nodes without their requirements removed, a tree that costs more than the character has reset for free.
  Trees and nodes this server doesn't have stay in the data, not applied. Servers can refuse: `importProgress` in `kiln/config/characters.json`.
- **Unlock:** level < max, requirements, tier (`pointsSpent`), character level, points, then `TalentUnlockingEvent`.
  **Lock:** one level back. It is refused when another taken node needs this one, or a tier would fall short. Respec
  is free unless `AllowRespec` is false.
- **Points:**
  - `Own(start, perLevel)`: start + perLevel × (level − 1) + granted;
  - `ShareOfGame(share)`: floor(share × the game's skill-point total) + granted. kiln.progression gives the total. The
    game's tree keeps all of its own points; this is a budget derived from them. The game's total is capped: 2 per
    level above 1 plus at most 78 skill-point knowledge flags, of which `GiveSkillPoints` can add 60;
  - `Custom(f)`;
  - `Grant` gives points of the tree's own on top.
- **Effects** start at unlock and when a taken player is seen in game (joins, restarts), end at lock, respec, leave
  and unload. Every ~2 s Kiln renews buffs and restarts effect entities that are gone.
- **Screen** (client): `UiStyle.Game`. The nodes sit on the grid: icon buttons, gold = taken, light = available,
  dim = not yet. Dotted links, level "n/max", a side panel with Unlock / Refund, Respec and Close. A node's tooltip is its
  name, level, cost and description, then a line per effect a player can read (an attribute, a buff, an ability; not a
  program or code); `ListEffects = false` leaves the effect lines out when the description says it all. It opens from the
  tree's pause-menu entry or its key. State comes from the server (channel `kiln:skills` v1, not required). A hosting
  client calls the server part directly: a mod's tree in that mod's scheduler, a data-only tree (it has no owner
  scheduler) in the "skills" service tick.
- **Its key** opens it during play only: a letter key doesn't fire on the game's own screens, because the game's text fields don't
  tell Kiln they have the keyboard (ui.md "Key bindings"; K used to fire inside chat).
- **The pause menu of a game hosted offline stops the worlds.** Nothing runs on the tick thread until the player resumes, so a change
  can't apply there: the character's data, the effects and the attributes all belong to that thread. The screen shows the result
  at once, with "The game is paused: this applies when you resume.", and the queued request applies at the first step after the
  pause. The attribute on the character screen moves then. In a joined game the pause menu stops nothing and it applies at once.
- **Chat** (vanilla players too): `/talents` (trees and points), `/talents <tree>` (nodes), `/talents <tree> unlock|lock
  <node>`, `/talents <tree> respec`. Admins: `/talents <tree> grant <points> [player]` (the console, admin tools, and
  players with the game's admin bit while the row `players.admin_rights` is on; 0.2.0-dev.32.9: a tool without admin
  rights no longer grants).
- `side: "both"`, `clients: "mod"` (the client draws the tree from the same definition and icons).

## C (native plugins)
`kiln_skills.h`:
- `status`, `define(owner, json)` (`{"mod", "nodes", "links", "edits"}`; since 0.2.0-dev.32.37 `"edits"` and the report's
  `"edits"`), `undefine_owner` (its edits too), `definitions` (nodes, and since 0.2.0-dev.32.37 one `{"edit": "0x<node>",
  "owner", "source", "state", "error", "notes", "hidden"}` per edit);
- `tree(flags)`: the server world's tree through the game's lookups;
- `simulate`: the game's skill functions on a scratch list;
- `strips`: login-guard records;
- `resource(which)`: expanded / game / copy path, with the round-trip check;
- the shadow table: `shadow_on`, `shadow_nodes`, `shadow_get`, `shadow_set`, `shadow_changes`, and the diagnostics
  `spent`, `is_unlocked`, `game_request`. kiln.skills keeps the last 256 shadow changes (the newest ones since
  0.2.0-dev.33.39). If more come before Kiln.Skills reads them, kiln.log has `skills: shadow changes <from>..<to> were
  dropped by kiln.skills ... and are not applied`. `game_request` sends a **clientless** player entity's unlock input through the game's handler. Unlock/unlearn/reset (ops 0-2) refuse **before writing** for a player with an attached client, including the host of a local world: the game's queued input can overwrite the request or replay an older action. `kiln.players` live records establish ownership at each call, not its last-step player snapshot; missing or unreadable records also refuse with a reason. This is not a supported native paid-respec path for a real player's loadout manager (kiln#175): that is
[the local player's client](#from-the-local-players-client-unlock-unlearn-reset) (`ClientSkills.Unlock`, `kiln.client.skill_input`). The clientless diagnostic path stays available; its test-only operations (3 and up) are refused unless `<kiln>/data/skills/lab-ops` exists. Where it writes comes from the running build's reflection (kiln.types, `native/services/skills/game_request.h`), never a size compiled in: `PlayerInput` is 1472 bytes on server 26430253 / client 26430625 and 1480 on server 27054986 / client 27054636 / 27063612 (its `ClientCursorInput` grew after the action), `fromClient.unlockSkillAction` is at +0x180 on all of them, and sigdb's `skills/input.unlock` (where the game's own input handler reads `skillId`) must agree. A part the build does not describe (or a capture that disagrees) is off: the request answers false (`GameTree.GameRequest`) and kiln.log says why once (`GameTree.GameRequest op N is off on this build: ...`); kiln.skills' ready lines name the layout it found. Before 0.2.0-dev.32.9 a fixed 1472 refused every request on the 12-01 builds (kiln#175).

- `kiln.skills.client` v1 (since 0.2.0-dev.31.13, its own table, `native/core/abi/services/kiln_skills_client.h`): `state`,
  `nodes`, `links`, the local player's tree as the client holds it, read-only, any thread ([On a joined client](#on-a-joined-client-the-local-players-tree)).

## Test (lab, no player)
```sh
export KILN_OUT=<build dir>
dotnet build mods/tests/skills-test/SkillsTest.csproj -c Release -o $KILN_OUT/mods/skills-test --artifacts-path $KILN_OUT/dotnet
tools/lab/lab.sh new skilltree 26290 --save <savegame dir>
tools/deploy-server.sh ~/srv/enshrouded/labs/skilltree --policy any
tools/lab/lab.sh start skilltree      # "skills-test done: N PASS, 0 FAIL"
```
Delete `kiln/data/skills-test/first-boot-done` for a fresh run. The checks count the sample's nodes when it is deployed. In a hosted
game the mod loads but only logs "the automatic suite runs on a dedicated (lab) server".

The client sync's own run plays the join order with a fake client on kiln.net's lab transport:
```sh
echo '{ "labPort": 26451 }' > ~/srv/enshrouded/labs/<lab>/kiln/config/network.json
tools/lab/lab.sh start <lab>          # skills-test logs "shadow client sync: waiting for shadownet.py"
python3 mods/tests/skills-test/shadownet.py --port 26451
```

Which node gets a native slot, offline on the client's own tree: `python3 -m unittest discover -s tools/kfc/tests -p test_skilltree_slots.py`.

Latest regression: see "More client findings".

What the lab shows (kiln.log, server svn 1287369):
- the tree:
  - "first world: skill tree built: 261 nodes (243 game + 18 Kiln, 6 of them shadow nodes past the game's caps), 330
    links";
  - kiln.progression's own check of every node against the game's lookup: "skills on (261 nodes, ...)";
  - "the server world's tree has every Kiln node through the game's own NodeById (indices 243..260)";
  - "round trip: the served resource (120576 bytes) parses back, every game node/link/sub-array equals the game's";
  - offline, `tools/kfc`'s reflection decoder reads the expanded bytes: 261 nodes, 330 links, the game's nodes
    unchanged except the parents that gained a link.
- the game's own functions on Kiln nodes and the login guard:
  - "the game's Reachable/NodeSet/SkillUiRebuild/connectivity check take the Kiln node skilltest_bulk_0 (index
    252)";
  - "an unknown id in the list makes the game's SkillUiRebuild fail (the game would reset the whole tree at login)";
  - "the login guard's strip removes only it".
- the shadow path through the game's own input, on a player-template entity:
  - "the game's unlock handler put the shadow node in Kiln's table (level 1), not into UnlockedSkillNodes (the
    character save)";
  - "IsUnlocked(skilltest_deep_a) is true now, and skilltest_deep_b (linked from it) is reachable";
  - "the game's cost check refuses skilltest_deep_b (3 points, the entity has none)";
  - "the game's PointsSpent adds the shadow table: 0 -> 6";
  - "the game's unlearn of a shadow node asks for its unlearn cost like for its own nodes: no respec item, so it put
    the level back (2 -> 1 -> 2)";
  - "the game's respec (reset action) clears the shadow table too".
- the Kiln tree:
  - "Strength 0 -> 2 (+2 from the talent)", "lock: the effect entity is gone, Strength 2 -> 0";
  - "code tree: callbacks ran";
  - after a restart: "the offline character's Kiln tree state came back from Kiln.Saves (a 1, b 1, granted 2)".
- the sample:
  - "tree skilltreesample:ember registered (5 nodes, points own (1 + 1/level), owner kiln)" (the data-only path);
  - "net: advertising 1 mod(s) players need: skilltreesample".

## Client findings
What a real client showed: the root cause, the fix, what the lab shows.

| Seen | Root cause | Fix | Lab |
|---|---|---|---|
| Fresh process: 5 shadow nodes on the server, Ember Ward Locked on the screen, Space does nothing, `the game's unlock refused it` | The server sent the table when it loaded it. A player is in game before their client's Kiln handshake is done (00:39:43.644 table loaded, .725 peer ready), so the message went nowhere. The reload after the carried import changed nothing, so nothing was sent again. The client's table stayed empty and its screen read Locked; the server refused the unlock because the node was already taken. Same-process rejoins hid this: the old session's table was still there | Level-triggered sync (above); a message waits for the local player; the table ends with the session | `shadownet.py`: "the client gets the table once its peer can take it, with no change on the server" |
| Login logs `(respec)`, tree gone on the server, nodes still lit on the screen | Two things. **The reset was correct:** the forced relearn left out `0xffd5f940`, so `0x4475e8dd` hung on nothing and the game's connectivity check failed at each join. **The screen was stale:** the message about the reset was lost the same way, and the old session's client table stayed | The sync above; kiln.log says why a join check failed; a force unlock warns | Simulate: "the forced tree ... is not connected in the game's own check", "with the double jump node ... a valid tree passes" |
| A valid native tree could be wiped by shadow costs | PointsSpent counted the table inside the join check, so a restored character save with newer carried data went over budget and lost everything | The join check judges native nodes alone; Kiln checks the shadow budget itself and drops only those | Not reachable in a lab (a player-template entity has no total: the check waits for knowledge) |
| `/skillpoints` 8 unspent, screen 4; `/skill lock` "not unlocked"; `/skill respec` left them | kiln.progression's sums run on scratch masks the hooks can't attribute, and it looked for nodes in UnlockedSkillNodes | `shadow_scope`, `shadow_level`, `shadow_reset`, `shadow_linked`: its points, node count, lists, unlock, lock and respec see them (progression.md) | "its points and node count include them: spent 0 -> 3, nodes 0 -> 2", "/skill lock sees shadow nodes", "/skill respec clears the shadow table", "the unlock works again" |
| Ember Ward says "+2 Spirit", Intelligence rises | Its `like` node is an Intelligence node | The texts say Intelligence (English, German); the effect stays | "Intelligence 0 -> 2, Spirit 0 -> 0" |
| K in chat opened the tree and took the rest of the line | Key bindings fire on any screen; the game's text fields don't tell Kiln. **Real typing too**, not only synthetic input: capture on/off at Play/43, once per k | Text keys fire during play only (ui.md) | Client only |
| Unlock in the pause menu of a hosted game applies after resuming | That pause stops the worlds | The screen shows the result, marked (Rules above). It still applies at resume, and has to | Client only |
| A window opened with K during play: no mouse | **Only an absolute pointer** (a test driver): the game's pointer lock leaves relative motion only. A real mouse moved and clicked in a window opened by a key during play (`input while capturing`, Play/1, 23:52:40-47: 1014 moves, 2251 raw, 10 clicks) | One visible system cursor at capture start, which ends the lock (ui.md) | Client only; the test driver should use Esc or relative motion if it stays |

### More client findings
| Seen | Root cause | Fix | Lab |
|---|---|---|---|
| Adding skills-test: Ember Ward and Emberheart 2/3 Locked on join, 3 points back, no line in any log | Two things. **Slots:** by node id across all mods, so a big mod took the sample's slots; and a chain could split, leaving 2 slots unused after demoting nodes. **The unlock:** the login guard moved them into the table (client log: `2 shadow node(s) from the server`, then 76 ms later `0`), but the character's carried copy came in right after and the table loaded again from it, and it knew nothing of them. They had already left the save | Slots: "Order and the caps". Unlock: `GameShadow.FromSave`: reads the changes before loading, merges into every load, writes to the carried data | `test_skilltree_slots.py` 10 OK; skills-test: "the sample's nodes stay native next to this bigger mod", "they moved to the table with their levels (1, 2)", "the client's older copy coming in doesn't undo them", "a level the player gives back stays gone after a load", "a respec clears what came from the save" |
| The reverse direction (not seen in a client; found reading the code) | An entry of a node that is native in this tree counted as "a mod this world doesn't have": locked, points free, the wrong message, and back only if the node moved back | Goes to the game's list by the game's rules; refused, it says so | skills-test: "carried as a shadow node, it goes into the game's own list" (with force: the lab's entity has no points to read), "refused by the game's rules: no unlock, the entry goes, and kiln.log says so" |
| `status` said 0 native slots free with any shadow node | It counted shadow nodes | Native nodes only | "0 of 256 native node slots" with 7 shadow nodes, every slot used |
| Ember Arts in German: frame in English | Literals in `TreeScreen.cs` | `TalentUi.Frame` (en, de: what Kiln's other strings have), the game's own German attribute names. The pause note wraps | Compiled; client only. What the server answers stays in English: a server doesn't know its players' languages |
| Joined a lab where the sample's nodes are native, carrying Ember Ward 1 and Emberheart 3/3 from a world where they were shadow nodes: both `can't be taken back` (`needs 1 skill point(s), 0 available`, then `not linked to an unlocked node`); the screen In use 37, Available 0 | Not the order and not the point count: the character's save spends all 37 of its points on other nodes (read from the save: 21 nodes, 37 points). It was restored from a backup taken before those 4 points were freed, while the lab's carried copy kept the later shadow nodes ("Limits" in character-data.md: the file and the save aren't one transaction). Ember Ward, the anchor, was asked for first and refused for points; Emberheart then had nothing to hang on | The move asks for anchors first by the definitions' links (it used to reach that order by retrying); the warning says where the points are and names the anchor | skills-test: "they come back anchor first, one level per request", "without its anchor nothing comes back"; the same carried data and native list on a lab entity: Ember Ward asked first, passes the link check, stops at the points |

Regression: skills-test alone 69 PASS, 0 FAIL with shadownet.py "all passed"; with the sample 69 PASS, 0 FAIL (the two anchor checks need it); with the sample, audio-test, quests-sample and npcsample 69, 0. `test_skilltree_slots.py` 10 OK. world-switch-test with only the sample in the tree: "a tree with no shadow nodes: a character's carried Ember Ward and Emberheart 2/3 are in its list, with their levels". Lab entities have no points to read, so the move to native ran with force: its rule checks are the game's, through kiln.progression.

## What a client shows
A hosted LOCAL world, offline.

kiln.log:
- "skills: ready: tree expansion on, login guard on, game functions on, node texts on, shadow table on (+ screen); 21
  game-tree definition(s) at boot";
- "first world: skill tree built: 263 nodes (243 game + 20 Kiln, 9 of them shadow nodes past the game's caps), 332
  links (312 + 20), 2 of 256 native node slots and 9 of 100 level slots free, 121092 bytes";
- "the new world's skill tree loaded 263 nodes and 332 links (expected 263 / 332, Kiln's resource)", twice: the hosted
  server world and the client world;
- kiln.progression: "skills on (263 nodes ...)".

The game's SKILLS screen (H): skills-test's 14 bulk nodes above the central start, in two rows linked from one point, and
deep_a / deep_b ("0/2") above them. Those nodes have no texts of their own, so their tooltips show the `like` node's texts.
Space unlocks them. Shadow unlocks are logged: "skills: shadow node 0x7cb432ed of entity 1: level 0 -> 1 (the game's skill
tree)". Strength went 2 -> 8 over 6 nodes, 3 of them shadow nodes, whose effects Kiln runs. The pause menu has "Ember Arts",
K toggles the screen in the world, and the screen draws 5 talents with links.

The game's UI has no free respec: unlearning and respec cost respec items. A test character keeps the nodes it took until
its save is restored.

Saves: the game rewrites the Steam set's `global.ksd` and `user_settings.json` even when a LOCAL game is played. A restore
must cover the whole LOCAL folder, `backup/` included: `backup/character0.ksd.backup-*` keeps earlier revisions.

## Manual test
Use a LOCAL copy of a character, not your Steam save: stop at once if kiln.log shows a world slot 0x01xx. Nodes at tree
index 243+ must not reach a real save.

### Setup (game closed)
```sh
export KILN_OUT=<build dir>     # export, not a command prefix: the --mod arguments below use it
dotnet build mods/samples/SkillTreeSample/SkillTreeSample.csproj -c Release -o $KILN_OUT/mods/skilltreesample --artifacts-path $KILN_OUT/dotnet
dotnet build mods/tests/skills-test/SkillsTest.csproj -c Release -o $KILN_OUT/mods/skills-test --artifacts-path $KILN_OUT/dotnet
tools/client/client.sh backup-saves
tools/client/client.sh deploy --real --policy any --mod $KILN_OUT/mods/skilltreesample --mod $KILN_OUT/mods/skills-test
```
Client log: `tools/client/client.sh logs 3000 | grep -E 'skills:|shadow table|saves: world loaded'`.
Lab log: `tr -d '\r' < ~/srv/enshrouded/labs/skilltree/kiln/logs/kiln.log | grep -E 'skills:|shadow table|joined with Kiln'`.

### A. Hosted game
Launch from Steam ("Processing Vulkan shaders": click Skip). PLAY > START A SESSION > **LOCAL** tab > a character copy and
its world > Start > Offline.
1. kiln.log: "saves: world loaded: slot 0x0002 (world1.ksd)"; "skill tree built: 263 nodes (243 game + 20 Kiln, 9 of them
   shadow nodes ...)"; "the new world's skill tree loaded 263 nodes and 332 links" twice.
2. SKILLS (H), zoomed in. Above the central start: 14 small test nodes in two rows, linked from one point, and above them
   a small node and a "0/2" node. Hover shows a game tooltip, Space unlocks at cost 0, and the attribute on the right
   rises by 1 per node. kiln.log for the shadow ones: "shadow node 0x... of entity 1: level 0 -> 1 (the game's skill
   tree)".
3. Sample nodes, which need a free skill point (use a character that has one; `/level`, `/xp` and `/skillpoints` on a real
   client can fire real Steam achievements). At the right edge, after the Mage Intelligence node `0xcfa5985b`: "Ember Ward"
   ("+2 Intelligence."; German game language "Glutwehr" / "+2 Intelligenz.") and, linked from it, "Emberheart" (0/3). Ember
   Ward costs 1 point, Intelligence rises by 2, Spirit stays, and kiln.log logs it like step 2 (a shadow node, index 259).
   Emberheart levels 1-3 cost 1 point each.
4. Esc > "Ember Arts". The header reads "Points: N available (0 of N spent)", N = the character level, with no red "the
   server does not have Kiln talent trees".
   - Click Kindle: the side panel shows level 0 / 3 and "Unlock (1)". Unlock: the border turns gold, "1/3" shows,
     Intelligence rises by 1. "Next level (1)" adds another +1.
   - kiln.log: "skills: skilltreesample:ember: entity 1 (steam K) Unlock kindle 0 -> 1 (N point(s) left)". K must not be
     0: the Steam or account id, or 1.
   - Hearth and Ember Skin turn available (light border) after Kindle. "Refund" takes one level back. "Respec (free)"
     clears all and gives the points back.
   - Close. K in the world opens and closes the same screen. The dotted links run between the node centres.
   - In this pause menu the world is stopped (Offline): Unlock shows at once with "The game is paused: this applies when you
     resume.", and Intelligence moves after Esc. K during play: the world runs, and it applies at once.
   - Open chat, type a line with a k: it stays in chat, no window.
5. Persistence. Unlock deep_a (the small shadow node above the test rows) and Kindle 1, then Esc > Return to Main Menu and
   start the same world again.
   - SKILLS: deep_a is still unlocked. kiln.log: "shadow table: <player> has N shadow node(s)", and no "has no Steam /
     account id" warning. Ember Arts: Kindle 1/3, Intelligence still +1.
   - The native test nodes from step 2 are still unlocked (the game's character save; the login guard knows their ids).
6. Quit to Desktop normally.

### B. Joined dedicated server
A lab with skills-test, the sample and Kiln.Admin, text chat on: `tools/lab/lab.sh start skilltree` (UDP 26290). Its log ends
with "skills-test done: N PASS, 0 FAIL". Admin password:
`jq -r '.userGroups[] | select(.name=="Admin").password' ~/srv/enshrouded/labs/skilltree/enshrouded_server.json`.
1. Join "Kiln lab skilltree" from the server list with that password, as the LOCAL copy. Lab kiln.log: "<name> (0x...)
   joined with Kiln ...". SKILLS looks the same as in A2 (263 nodes on both sides).
2. A character with a free skill point (not raised with admin commands, see A3).
3. A2 and A3 work the same. The lab's kiln.log has the shadow unlock ("... (the game's skill tree)"), and the client's
   screen shows it.
4. Ember Arts over the channel `kiln:skills` v1: as in A4, with no red message. The lab's kiln.log has the Unlock line,
   with the Steam id as K.
5. Leave and rejoin, also after quitting to desktop (a fresh process): shadow nodes and Ember Arts levels come back (carried character
   data), lit on the screen, and the next level of Emberheart still takes Space. Lab kiln.log: "shadow table: sent N shadow node(s) to the client of
   entity ... (peer 0x...)" after "joined with Kiln"; client kiln.log: "shadow table: local player ... has N shadow node(s) from the
   server". Between worlds: [character-data.md](character-data.md), "Manual test".
6. Optional:
   - A vanilla client (no Kiln) is refused, because the sample needs clients "mod".
   - Remove skills-test from the lab, restart it, and rejoin with a character that has a test node. Lab kiln.log: "player
     entity N joined with M skill node(s) the tree does not know (a mod that is gone?) ... removed before the game's
     check". Only those nodes are gone; the rest of the tree stays.

### Afterwards (game closed)
Stop the lab, restore the save backup (the whole LOCAL folder, `backup/` included), and `tools/client/client.sh undeploy --real`.

## The contract (dev.27)

Kiln.Skills follows [the API contract](../modding/contract.md).

- **Capabilities.** `kiln.skills` and its server-side sigdb features `skills.functions`, `skills.login_guard`,
  `skills.shadow`, `skills.tree_load` (lowered by Kiln.Skills when the service is not loaded). Since 0.2.0-dev.31.13 also
  `skills.client_view` (`ClientSkills`, lowered when `kiln.skills.client` is not loaded). Kiln's own talent trees
  (`Skills`) are managed and need no capability; nodes in the game's tree (`GameTree.Define`, `DefineJson`, `Dump`,
  `Resource`) carry `[RequiresCapability("kiln.skills")]` and throw `KilnUnavailableException` naming it (a
  `NotSupportedException`, as before).
- **Results.** `TalentResult` implements `IKilnResult`: through the interface `Reason` is null when `Ok`; the record's
  own `Reason` keeps its text (empty when ok), as before.
- **Threads.** `[TickThreadOnly]` on the calls that read or change a holder's state.
- **Events.** `TalentUnlockingEvent` (cancelable) and `TalentChangedEvent` cover every write on Kiln talent trees;
  `GameNodeUnlockingEvent` (cancelable, `[AnyThread]`, since 1.0) covers every unlock of a game-tree or shadow node.

## Start-time game-tree layout and cross-loader mod conditions (since 1.0, kiln#389)

Mods that place game-tree nodes alongside another tree overhaul (ShroudForge, EML, EMF, native, or another Kiln mod) have
four composable tools evaluated per process before the first world loads:

1. **Cross-loader mod inventory (`Mods.Known`, `Mods.FindKnown`, `Mods.IsInstalled`, `Mods.IsEnabled`, `Mods.VersionOf`).**
   Reads every mod Kiln knows across all loaders (`Kiln`, `Native`, `Plugin`, `Emf`, `Eml`, `ShroudForge`, `Set`,
   `Greeneye`, `Flame`, `Shroudtopia`, `Enshwick`, `ShroudLink`, `Ember`, `DllMod`), distinguishing installed vs enabled
   and exposing the version when known (ShroudForge mods are discovered from ShroudForge's own files and Kiln's
   `state/shroudforge.json` / `state/sfi.json` without changing ShroudForge). Backed by `KilnProfileApi.known_mods`
   (`kiln.profile` v1 appended member).
2. **Per-file `"when"` / `"unless"` conditions in `skills/*.json` and `kiln.log` reporting.**
   Any `skills/*.json` file may declare top-level `"when"` and/or `"unless"` conditions (a condition object or an array of
   condition objects) over any known mod (`mod`, `shroudforgeMod` / `kilnMod` / `emlMod` / `emfMod` / `nativeMod`,
   optional `loader` / `engine`, optional semver `version` range, `installed` vs enabled, optional `side`). Evaluated
   identically in native `kiln.skills` (`file_conditions.h`) and managed `Kiln.Skills` (`SkillsFileConditions`).
   `kiln.log` names every file each mod used or skipped with its reason (`skills: mod <id>: using skills/<file> (...)` /
   `skipped skills/<file> (...)`). Each process evaluates conditions against its own mod list: if server and client
   disagree on a file that changes tree node indices or level slots, `GameTreeGate` refuses the join with the layout
   mismatch message unless `modSync` is off; pure position/label layout edits keep the same layout digest.
3. **`OnBoot` `gameTree` staging (`GameTreeBlock`).**
   `BootDefinitions.For(boot).Define("layout", new GameTreeBlock { Nodes = [...], Edits = [...], Labels = [...] })`
   stages game-tree nodes, edits, and SKILLS page labels in `OnBoot` alongside `skills/*.json` (files win on conflicts).
4. **Pre-world base tree read and code layout (`Mod.OnGameTree`, `GameTree.ReadBase`, `GameTree.For`).**
   `GameTree.ReadBase()` reads a typed `GameTreeSnapshot` (`Nodes`, `Links`, `Roots`, `Labels`) of the base
   `SkillTreeResource` as ShroudForge / EML / other loaders left it, before the first world loads (works in client menu
   `OnLoad` and before the first world on dedicated servers, in both kiln-backend and standard starts). Override
   `Mod.OnGameTree(GameTreeContext context)` to inspect `GameTree.For(context).Base` and submit computed node positions
   and SKILLS page labels (`SetPosition`, `Move`, `Edit`, `SetLabels`) before the first world builds its tree and before a
   joining client computes its layout digest. A node already edited by the mod's own `skills/*.json` keeps the file's edit.
   If `OnGameTree` throws, Kiln rolls back any partial edits/labels that mod already submitted, revokes its owner, closes
   its context, and continues running the remaining mods.

## Cancelable game-tree pre-unlock event and named point pools (since 1.0, kiln#393)

### Pre-unlock veto (`GameNodeUnlockingEvent`)
Subscribe to `Events.On<GameNodeUnlockingEvent>(ev => ...)` (server / hosting client; `[AnyThread]`, requires
`skills.shadow`) to inspect or veto any unlock of a game-tree or shadow node right before it commits (after reachability
and point checks pass; never fires for unlearns, respecs, login migration, unlearn-undo, or forced `Progression.Unlock`).
Handlers run synchronously on the game's skill-tree thread or the server tick thread, so keep them fast and non-blocking
(avoid disk/network I/O or locks held by the tick thread; read cached `GameTree.PoolPoints` instead of calling
tick-thread-only APIs). Throwing handlers are isolated and logged by the event bus without crashing the unlock thread.
Set `ev.Reason` and call `ev.Cancel()` to refuse an unlock:
- Kiln 1.0 clients (and the hosting player) receive `GameNodeRefusedMessage` on `kiln:skills` v1 and display `ev.Reason`
  as a warning `Hud.Toast`.
- Vanilla clients and Kiln 33.x clients receive `ev.Reason` via `Chat.Tell`.
- Remote clients are immediately resynced with the server's authoritative shadow levels (`GameShadowMessage`, covering
  both 1.0 and 33.x clients) and pool state (`GamePoolsStateMessage` on 1.0 clients) so a locally predicted shadow unlock
  never stays stuck on screen.
- `Progression.Unlock(..., force: false)` surfaces `ev.Reason` in `ProgressionResult.Reason`.

### Named point pools (`GameTree.DefinePool`, `"pool"`)
Mods can define independent point pools for game-tree and shadow nodes:
- Define a pool with `GameTree.DefinePool(new GameSkillPool { Id = "utility", DisplayName = "Utility", Color = ..., TotalFor = player => ... })`
  (inspect with `GameTree.Pools`, `GameTree.GetPool`, `GameTree.PoolPoints`, `GameTree.AllPoolPoints`; remove with
  `GameTree.RemovePool`; recompute immediately with `GameTree.RefreshPools`).
- Assign nodes to a pool via `"pool": "utility"` in `skills/*.json` (`gameTree.nodes` or `gameTree.edits`),
  `GameNodeDefinition.Pool`, `GameNodeEdit.Pool`, or `GameTree.SetNodePool(nodeId, "utility")` (`GameTree.PoolOf` reads it).
- Built on the cost-ledger machinery (`cost_ledger.h` `PoolLedger`, `shadow.cpp`): each unlocked level records its
  game-point discount, pool id, and pool cost. Unlock, `Progression.Unlock`, unlearn, `Progression.Lock`, Flame Altar
  respec, and `Progression.Respec` each count and refund the exact pool independently from vanilla skill points. Worlds
  that do not use pools arm no hooks, track no tooltip hovers, and send no `GamePoolsStateMessage` packets.
- **SKILLS page UI:** on Kiln 1.0 clients, the open SKILLS page displays a Point Pools summary panel (`Spent / Total` and
  available points per pool, flagging over-budget pools) and a pool-cost callout badge when hovering a node paid from a
  named pool (hovered node observed by `look.cpp` `hk_tooltip`).
- **Save safety (never lose a player's skills):** per-character pool payments are saved in `Kiln.Saves`
  (`skillPoolPaid:<characterId>`, owner `kiln-skills`). Whenever pools are defined or a world/install has previously
  saved pool records, `Kiln.Skills` holds `LoginCheck` via `pool_wait` until the saved record loads — even after the pool
  mod is removed. Pool-paid levels discount against each node's **current tree price** during `PointsSpent` and
  `LoginCheck`, while unlearning refunds the exact pool points charged at unlock, so updating a node's cost (up or down)
  or removing and later re-adding the pool mod never resets a tree and never creates phantom vanilla points. If a
  character's `skillPoolPaid` record is missing or stale (crash between unlock and save, or a character arriving from
  another server running the same pool mod), `LoginCheck` backfills unlocked pool-assigned nodes into `PoolLedger` once
  before judging instead of resetting the tree. If a pool's budget shrinks below spent points, existing skills stay
  learned and further unlocks in that pool are refused until under budget or respecced. On a server without the pool mod
  (or older Kiln / vanilla), nodes keep their real `SkillTreeResource` costs (never zeroed); if a character's tree
  exceeds vanilla points there, a 1.0 server gives back levels until it fits and tells the player
  ([below the login guard](#a-tree-over-its-skill-points-since-100)); an older Kiln or a vanilla server resets the whole
  tree.
- **Vanilla and Kiln 33.x clients on a 1.0 server:** `"pool"` does not change `SkillTreeResource` node indices, so
  vanilla and 33.x clients can join normally (unless other edits move indices). They see only vanilla skill points on the
  SKILLS page (no pool panel or hover badge; 33.x clients silently ignore `GamePoolsStateMessage` and
  `GameNodeRefusedMessage` on `kiln:skills` v1). The server's check is authoritative for every unlock and refuses
  short-of-points unlocks with a `Chat.Tell` message; a vanilla/33.x client with 0 vanilla skill points cannot predict
  clicking a pool node locally unless it has spare vanilla points (hosting or Kiln 1.0 clients predict pool discounts
  normally, including for code-assigned `GameTree.SetNodePool` nodes).
- **Kiln 1.0 client on a 33.x server:** the client advertises `kiln.skilltree.pools=1` in the handshake (ignored by a
  33.x server), receives no pool state messages, and draws the normal SKILLS page with no pool overlay or hover badge.

> **Verification status:** The 1.0 additions above (`Mods.Known`, `when`/`unless` conditions, `GameTreeBlock`,
> `Mod.OnGameTree` / `GameTree.ReadBase`, `GameNodeUnlockingEvent`, and named point pools) are covered by native and
> managed unit tests; end-to-end behaviour in a live game/dedicated server session (real `SkillTreeResource`, live
> SKILLS page overlay/hover badge, live ShroudForge `shroudforge.json` / `sfi.json`, and mixed 1.0/33.x/vanilla client
> joins) has not yet been verified against a running game process.

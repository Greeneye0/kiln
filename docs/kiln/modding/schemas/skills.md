# Kiln talent trees (skills/*.json), format 1

<!-- Generated from schema/skills.schema.json by kiln_manage::lint::docs (cargo test -p kiln-manage --test lint with KILN_LINT_WRITE=1). Do not edit. -->

A mod's additions to the game's skill tree ("gameTree", read natively at boot by native/services/skills on every side: nlohmann::json, comments allowed, no trailing commas) and its own talent trees ("trees", read by Kiln.Skills: System.Text.Json). The same file goes through both readers: comments are fine, trailing commas are not. Beyond the schema, kiln lint checks what Kiln.Skills' Validate refuses (a node id twice, requires of an unknown node, two nodes in one cell). Owner of the format: skilltree. Docs: docs/kiln/services/skills.md.

- Files: `**/skills/*.json`
- JSON: comments allowed, trailing commas **not allowed**
- Schema: [`schema/skills.schema.json`](../../../../schema/skills.schema.json); rules: [lint.md](../lint.md)

## Top level

| Key | Type | Required | Notes |
|---|---|---|---|
| `$schema` | string |  |  |
| `format` | `1` |  |  |
| `gameTree` |  |  | {"nodes": [...], "edits": [...], "labels": [...]}, or the list of nodes itself. |
| `trees` | array of [tree](#tree) |  |  |

## attribute

an attribute: Strength, Constitution, Intelligence, Spirit, Dexterity, Endurance, or an attribute GUID

Type: `"Strength"` \| `"Constitution"` \| `"Intelligence"` \| `"Spirit"` \| `"Dexterity"` \| `"Endurance"` or [guid](#guid)

## color

a colour "#rrggbb" or "#rrggbbaa"

Type: string

## configMap

{"0x<configId>" or a config GUID: number}; true and false count as 1 and 0.

Type: object

## effect

an effect is one of {attribute, amount}, {gameNode}, {buff, refresh}, {program, configs}, {ability}

Type: object

## gameEdit

An edit of a node of the game's own tree, in place (kiln#236). Every field but "node" is optional; edits of one node from several mods apply in mod-id order, a later one's field winning.

| Key | Type | Required | Notes |
|---|---|---|---|
| `addLinks` | [nodeRefs](#noderefs) |  | Links to add. |
| `amount` | number |  | The amount of the node's effect (its 0x0a0c87e7 config). |
| `attribute` | [nodeAttribute](#nodeattribute) |  |  |
| `class` | `"Warrior"` \| `"Mage"` \| `"Ranger"` \| `"Neutral"` \| `"None"` |  | The screen's colour; None is Neutral. |
| `color` | [nodeColor](#nodecolor) |  | Its colour on the SKILLS page (kiln#283), as a node definition's "color". |
| `configs` | [configMap](#configmap) |  |  |
| `cost` | integer |  | Skill points (per level for nodes with levels). min 0 max 65535 |
| `description` | string |  |  |
| `displayName` | string |  |  |
| `hidden` | boolean |  | true: the node leaves the tree (saved unlocks of it, and of what no root reaches without it, come back at the next join); false: shown again. |
| `icon` | [guid](#guid) |  | A UiTexture GUID ("iconFile" takes a PNG). Names a **resources** entry (checked against the catalog). |
| `iconFile` | string |  | Pattern `\.[pP][nN][gG]$`. A file that must exist. |
| `iconInactive` | [guid](#guid) |  | A UiTexture GUID ("iconInactiveFile" takes a PNG). Names a **resources** entry (checked against the catalog). |
| `iconInactiveFile` | string |  | Pattern `\.[pP][nN][gG]$`. A file that must exist. |
| `like` | [nodeRef](#noderef) |  | Another node whose effect (program, configs, tooltip values, icon, texts) to take. |
| `linkColor` | [color](#color) |  | Tint the SKILLS page links leading to this game node. RGB keeps the game's own alpha. RGBA replaces it. |
| `links` | array of [nodeRef](#noderef) |  | Its links in the game's tree become exactly these ([]: none). |
| `maxLevel` | integer |  | 0: one unlock; 1..7. A saved level above it is cut to it at the next join. min 0 max 7 |
| `move` | [pair](#pair) |  | [dx, dy]: moved by this much. |
| `node` | [hexId](#hexid) | yes | The game node's "0x<id>" (a Kiln node changes through its own definition). Names a **skills** entry (checked against the catalog). |
| `perLevel` | string |  |  |
| `position` | [pair](#pair) |  | [x, y] in the game's tree units: its new place. |
| `program` | [guid](#guid) |  | An ImpactProgram GUID. Names a **resources** entry (checked against the catalog). |
| `refs` | [refMap](#refmap) |  |  |
| `removeLinks` | [nodeRefs](#noderefs) |  | Links to take away (either way). |
| `scales` | [configMap](#configmap) |  |  |
| `texts` | [nodeTexts](#nodetexts) |  |  |
| `type` | `"PassiveSkill"` \| `"Passive"` \| `"Attribute"` \| `"ActiveSkill"` \| `"Active"` |  | "type" must be PassiveSkill, Attribute or ActiveSkill (never a root) |
| `unlocksAbility` | null or [guid](#guid) |  | The ability item's GUID; null: none. |

## gameLabel

A spec label of the SKILLS page (kiln#283), drawn by the game in its own font, size, fade and zoom. With "label": one of the game's twelve changed (docs/kiln/services/skills.md lists them); without: a new label, which needs "text" and a "position" or "direction". Changes of one game label from several mods apply in mod-id order, a later one's field winning. A client's look only: a vanilla client and a server never see it.

| Key | Type | Required | Notes |
|---|---|---|---|
| `class` | `"Warrior"` \| `"Mage"` \| `"Ranger"` \| `"Neutral"` \| `"None"` |  | The colour of the game's labels of this class (Neutral, which has none: its key colour). None is Neutral; a new label's default. |
| `color` | [color](#color) |  | Its own colour (after "class"): red, green and blue replace, alpha only when written. |
| `direction` | number |  | Degrees around the tree's centre (the game's own form: whole degrees; 0 points along +x of the tree's units, 90 along +y). |
| `distance` | number |  | Tree units out from the centre ring (the game's labels: 1500 to 2100). |
| `hidden` | boolean |  | true: not drawn; false: shown again (undoing an earlier mod's). |
| `intensity` | number |  | The colour's intensity (the game's labels: 0.7 and 1). |
| `label` | [hexId](#hexid) or [guid](#guid) |  | A game label: its tag id "0x<id>" (FNV-1a of its GUID's bytes) or its GUID. |
| `name` | string |  | A new label's key in its mod: the same name again replaces it. Default: its text. min length 1 max length 96 |
| `position` | [pair](#pair) |  | [x, y] in the game's tree units, like a node's. Stored as the game does, a whole degree around the tree's centre and a distance from its ring: it lands within half a degree. Not with "direction" or "distance". |
| `primary` | boolean |  | Which of the page's two opening fades it takes (the game's labels are all primary; a new one: true). |
| `text` | [text](#text) |  | Its text, through Kiln's text store like a node's. |

## gameNode

A node added to the game's skill tree. Give it a fixed GUID (its id is FNV-1a of the 16 bytes), a unique name and links, an entry flag or "type": "Root" (a mod section's own start, since 0.2.0-dev.33.19). The game's SKILLS page holds 256 nodes across the game and all mods (with 243 game nodes, 13 additions fit); Kiln's skills.page_overflow shows up to 4096 on the client builds it is qualified for. Without it, larger trees can hide game nodes.

| Key | Type | Required | Notes |
|---|---|---|---|
| `amount` | number |  | The amount of the node's effect (its 0x0a0c87e7 config: +n of the attribute, a passive's share). |
| `attribute` | [nodeAttribute](#nodeattribute) |  |  |
| `bidirectional` | boolean |  |  |
| `class` | `"Warrior"` \| `"Mage"` \| `"Ranger"` \| `"Neutral"` \| `"None"` |  | The screen's colour; None is Neutral. |
| `color` | [nodeColor](#nodecolor) |  | Its colour on the SKILLS page (kiln#283): the glow, idle and lit, and the hover card, where the game uses the class's. An entry's colour is its section's: the Kiln nodes it leads to without one of their own take it. Look only: "class" stays for the rules. |
| `configs` | [configMap](#configmap) |  |  |
| `cost` | integer |  | Skill points (per level for nodes with levels). min 0 max 1000 |
| `description` | string |  |  |
| `displayName` | string |  |  |
| `entry` | boolean |  | A mod section's start. Give it a "position". It needs no learned neighbour. Kiln links the nearest game root to the entry unless "from" already includes a root. The whole section uses shadow storage: the entry and every Kiln node linked to it through Kiln nodes, links to game nodes or not. |
| `from` | [nodeRefs](#noderefs) |  |  |
| `guid` |  | yes |  |
| `icon` | [guid](#guid) |  | A UiTexture GUID ("iconFile" takes a PNG). Names a **resources** entry (checked against the catalog). |
| `iconFile` | string |  | Pattern `\.[pP][nN][gG]$`. A file that must exist. |
| `iconInactive` | [guid](#guid) |  | A UiTexture GUID ("iconInactiveFile" takes a PNG). Names a **resources** entry (checked against the catalog). |
| `iconInactiveFile` | string |  | Pattern `\.[pP][nN][gG]$`. A file that must exist. |
| `like` | [nodeRef](#noderef) |  | A node to copy (type, look, configs). |
| `linkColor` | [color](#color) |  | Tint links leading to this node on the SKILLS page. An entry gives its section a default. The game keeps the link state and intensity. |
| `maxLevel` | integer |  | 0: one unlock; 1..7 (the game keeps a level in 3 bits). min 0 max 7 |
| `name` | string | yes | min length 1 max length 96 |
| `near` | [nodeRef](#noderef) |  |  |
| `offset` | [pair](#pair) |  | [dx, dy] from "near" (or the first "from"). |
| `perLevel` | string |  |  |
| `position` | [pair](#pair) |  | [x, y] in the game's tree units. |
| `program` | [guid](#guid) |  | An ImpactProgram GUID. Names a **resources** entry (checked against the catalog). |
| `refs` | [refMap](#refmap) |  |  |
| `scales` | [configMap](#configmap) |  |  |
| `texts` | [nodeTexts](#nodetexts) |  |  |
| `to` | [nodeRefs](#noderefs) |  |  |
| `tooltipValues` | array of [tooltipValue](#tooltipvalue) |  | One value per %k in the node's own description or perLevel text, in order. With `{"description": "Gain %k.", "perLevel": "%k per level", "tooltipValues": [{"perLevel": 0.04, "format": "percent"}]}`, levels 1, 2 and 3 show 4%, 8% and 12%. Adds no effect or configs. min items 1 |
| `type` | `"PassiveSkill"` \| `"Passive"` \| `"Attribute"` \| `"ActiveSkill"` \| `"Active"` \| `"Root"` |  | Root (since 0.2.0-dev.33.19): a mod section's own start at the inner ring, like the game's twelve roots. It is never taken: no cost, levels or effect; its section is shadow nodes. docs/kiln/services/skills.md, "A mod's own root". |
| `unlocksAbility` | [guid](#guid) |  | The ability item's GUID (its ItemId is FNV-1a of it). Names a **items** entry (checked against the catalog). |

## guid

a GUID (xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx)

Type: string

## hexId

Pattern `^0[xX][0-9a-fA-F]{1,8}$`.

Type: string

## nodeAttribute

The attribute the node raises (its AttributeReference 0x36f0ee47): one of the six primaries by name, or any attribute's GUID. Without "like" or "program" the node gets the game's attribute-node program.

Type: `"Strength"` \| `"Constitution"` \| `"Intelligence"` \| `"Spirit"` \| `"Dexterity"` \| `"Endurance"` or [guid](#guid)

## nodeColor

"#rrggbb" (alpha kept) or "#rrggbbaa": the node's glow, idle and lit, and its hover card; or {"idle", "activated", "key"}, each optional. The colour's red, green and blue replace the game's, its alpha only when written; the game's intensity stays.

Type: [color](#color) or object

## nodeRef

A game node "0x<id>", a node GUID, or a Kiln node's name. min length 1

Type: string

## nodeRefs

One node or a list of nodes.

Type: [nodeRef](#noderef) or array of [nodeRef](#noderef)

## nodeTexts

Type: object

## pair

[a, b] or {"x": a, "y": b}.

Type: array or object

## programConfigs

A running program's config values, by name (any case) or id: numbers, booleans, GUIDs or other strings.

Type: object

## refMap

{"0x<configId>": "<GUID>"}: GUID configs of the effect (an attribute node's AttributeReference 0x36f0ee47, a BuffType or template reference).

Type: object

## text

A text: a string (every language) or {"<language>": "text"}.

Type: string or object

## tooltipValue

A number per skill level. In a description the page shows the total, with one level as the locked preview. In the perLevel line it always shows one level.

| Key | Type | Required | Notes |
|---|---|---|---|
| `format` | `"percent"` \| `"integer"` | yes |  |
| `perLevel` | number | yes | A fraction for percent (0.04 for 4%), or a whole amount for integer. |

## tree

A Kiln talent tree (Kiln.Skills): its id is the save key (convention <mod>:<name>), unique across mods.

| Key | Type | Required | Notes |
|---|---|---|---|
| `description` | [text](#text) |  |  |
| `icon` | string |  | A file that must exist. |
| `id` | string | yes | Pattern `^[A-Za-z0-9._:-]+$`. |
| `key` | string |  |  |
| `menu` | boolean or [text](#text) |  |  |
| `name` | [text](#text) |  |  |
| `nodes` | array of [treeNode](#treenode) |  |  |
| `points` | object |  | points: {start, perLevel} (its own points) or {share} (a share of the game's) |
| `respec` | boolean |  | Default `true`. |

## treeNode

| Key | Type | Required | Notes |
|---|---|---|---|
| `col` | integer |  | min 0 max 31 |
| `cost` | integer |  | Default `1`. min 0 |
| `description` | [text](#text) |  |  |
| `effects` | array of [effect](#effect) |  |  |
| `icon` | string |  | A file that must exist. |
| `id` | string | yes | min length 1 |
| `level` | integer |  | min 0 |
| `maxLevel` | integer |  | Default `1`. min 1 max 99 |
| `name` | [text](#text) |  |  |
| `pointsSpent` | integer |  | min 0 |
| `position` | array |  | min items 2 max items 2 |
| `requireAll` | boolean |  | Default `false`. |
| `requires` | string or array of string |  | Ids of nodes of the same tree. |
| `row` | integer |  | min 0 max 31 |


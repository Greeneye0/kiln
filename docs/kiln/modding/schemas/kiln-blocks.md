# Kiln building blocks (blocks/*.json), format 1

<!-- Generated from schema/kiln-blocks.schema.json by kiln_manage::lint::docs (cargo test -p kiln-manage --test lint with KILN_LINT_WRITE=1). Do not edit. -->

A mod's blocks: spells, weapons, wands, armor, items, stations, statuses, effects, perks, abilities, talents, triggers and their parts, the same shape as the C# records (Kiln.Blocks). Read by managed/services/Kiln.Blocks/BlockJson.cs (System.Text.Json: comments and trailing commas allowed, unknown keys refused). A field that takes a block takes it inline, or by name: a block of this mod, or "other-mod:name".

- Files: `**/blocks/*.json`
- JSON: comments allowed, trailing commas allowed
- Schema: [`schema/kiln-blocks.schema.json`](../../../../schema/kiln-blocks.schema.json); rules: [lint.md](../lint.md)

## Top level

| Key | Type | Required | Notes |
|---|---|---|---|
| `$schema` | string |  |  |
| `abilities` | object |  | What a character casts that is no staff's: on a key, a chat command, an item, or from code. |
| `affixPools` | object |  | Affix pools: which items roll which affixes, and how many. Code rolls one onto an item (AffixPoolHandle.Roll); its entries name affixes of this mod's code or blocks files, in either order. |
| `affixes` | object |  | Affix kinds: rolled modifiers on one item ("+5 Strength" on this sword), a stat with tiers and the range each rolls in. A pool rolls them onto an item, and Kiln applies them while it is worn or in hand. Server; asks nothing of players' games. Rolled items keep the id "mod:name", the same as Affixes.Define gives. |
| `ais` | object |  | AI tunings. |
| `animations` | object |  | Animations: clips of a glTF, cooked when the mod builds. |
| `armor` | object |  | Things worn: made exactly as their recipe tooltip shows. |
| `armorSets` | object |  | Parts: a family of looks, one per slot: looks or worn looks. |
| `armorSlots` | object |  | Parts: your own slot, starting from a premade. |
| `armorStats` | object |  | Parts: a piece of armor's numbers. |
| `attacks` | object |  | Attacks, for behaviours to name. |
| `baseRules` | object |  | Base rules (since 0.2.0-dev.31): room for more Flame Altars and larger build zones, in Kiln's own names (a mod with "boot": true; docs/kiln/services/build.md, Base rules and base limits). Kiln combines every mod's rules (the largest count per Flame level, the largest size per altar level and axis) and applies them after every resource patch, raising only: two mods with base rules never conflict. Not blocks: kiln.content applies them. |
| `beards` | object |  | Beards: worn looks on the jaw. A look with files of the mod's own needs "clients": "mod". |
| `beds` | object |  | Beds: the game's sleep and rest, comfort of the bed category; with Kiln a spawn point and a night slept through. |
| `behaviours` | object |  | Behaviours: attacks, rules, a brain. |
| `blueprints` | object |  | New shapes for the game's building materials, half a metre a cell: a table each game merges at its start, so needs "clients": "mod". |
| `bodies` | object |  | Bodies, for creatures and NPCs to name. |
| `bodyParts` | object |  | Custom humanoid body parts on the existing player rig: in one of the game's 15 slots (part), or in a place of a mod's (place, since 0.2.0-dev.33.34). A look with files of the mod's own needs "clients": "mod". |
| `bodyPlaces` | object |  | Places on the character for parts of a mod's own, one part each, as many as the mod wants; any mod can offer parts for them (BodyPlaceBlock, experimental KILNX037, since 0.2.0-dev.33.34). |
| `bodyRegions` | object |  | Regions of the game's own body parts that a worn part can hide (look.hidesRegions) or code (BodyRegions.Hide), as the ears of the head (BodyRegionBlock, experimental KILNX037, since 0.2.0-dev.33.34). Made on each player's PC from their own game files: needs "clients": "mod". |
| `boneClips` | object |  | Clips for the player's bones and a bone set's (Kiln.Blocks BoneClipBlock). Needs "clients": "mod". |
| `boneSets` | object |  | Bones of a mod's own on the player's skeleton (Kiln.Blocks BoneSetBlock). Needs "clients": "mod". |
| `buffTags` | object |  | What kind of buff a buff is, beside Kiln's table from the game's data (since 0.2.0-dev.32.37): a buff by id (0x<8 hex digits>, game:buff_<8 hex digits> or a GUID) -> its tags. A status of this mod says its own (tags). |
| `buildingMaterialPools` | object |  |  |
| `buildingMaterials` | object |  | New building materials: an id and a GUID in the game's tables, and a block item. 49 fit across all mods. Needs "clients": "mod". |
| `buildingTools` | object |  |  |
| `characterColors` | object |  | Named character colours of the mod (CharacterColorBlock, experimental KILNX037): skin, hair, beard, eye and eyebrow colours pickers offer after the game's, and looks, presets and server character profiles name. Kiln clients draw them exactly (a hair colour from root to tips); the game's bytes keep each one's base, the game's colour closest to it unless it names one. Server; asks nothing of players' games. |
| `characterPresets` | object |  | Character presets of the mod (CharacterPresetBlock, experimental KILNX037): a look (body type, voice, hairstyle, beard, five colours, body part items) over one of the game's presets (base), grouped by the mod's own group ("Race" is the mod's word), with a picture and the mod's own data. Pickers list them after the game's; the game's bytes keep the base. Server; asks nothing of players' games beyond the looks it names. |
| `comforts` | object |  | Parts: what the game's comfort counts. |
| `containers` | object |  | Things that hold items, as the game's chests do: a lid, sounds and upgrades from the game's small chest. |
| `cosmetics` | object |  | Pieces for the vanity slots: shown over what is worn there, with no stats. A look with files of the mod's own needs "clients": "mod". |
| `creatures` | object |  | Creatures: a body, how it moves, sees and fights. |
| `dialogues` | object |  | Conversations in the game's own NPC menu, for an NPC block's talk or a quest NPC's dialogue. Needs "clients": "mod". |
| `doors` | object |  | Doors: they open and close for whoever uses them, and paths and water follow them. |
| `effects` | object |  | What happens: the same effect plugs in everywhere. |
| `format` | `1` | yes |  |
| `gameFurniture` | object |  | GameFurnitureBlock gives a seat, a prompt or storage to existing furniture. Name pieces by the item that places them. The server includes pieces players placed in old worlds. |
| `guides` | object |  | Tutorial-style and lore-style journal guides built into the game's journal at boot (since 1.0). Needs "clients": "mod". |
| `hair` | object |  | Hair styles: worn looks on the head. A look with files of the mod's own needs "clients": "mod". |
| `hudLines` | object |  | Lines of text on the game's screen with values in them, a condition and a refresh rate. Needs "clients": "mod". |
| `interactions` | object |  | Parts: what happens when a player uses a placed thing. Use one by name in onInteract. |
| `items` | object |  | Anything else that goes in a bag: a material, a potion, food, an arrow, a tool. Its kind follows from what you fill in, or say it. |
| `keyBindings` | object |  | Keys that run an action (open a window, toggle a config value, run a command, cast an ability), rebindable in the Kiln menu. Needs "clients": "mod". |
| `knowledge` | object |  | The game's tracking of the mod's items (found) and recipes (crafted once), as it tracks its own: built into the game's knowledge table at start, from the next start or the first when Kiln.Sdk baked it. Needs "clients": "mod" (since 0.2.0-dev.30.5). |
| `looks` | object |  | Parts: what an item looks like. Use one by name wherever a field takes a look. |
| `lootTables` | object |  | Tables of what drops, rolled by Kiln: a creature's drops name one, and so does code (LootTableHandle.Roll/Drop/Give). Server only. |
| `materialTweaks` | object |  | Changes to game materials: what it takes to dig them. Read at boot by kiln.worldtables; a strength change asks nothing of players' games. |
| `materials` | `kiln-vfx.schema.json materialSection` |  | Surfaces for models, on the game's own shaders or (kind transparent) a surface shader of the mod's. No base to name, no game data. Built by the game client at start. |
| `menus` | object |  | Parts: the crafting menu a station opens. |
| `npcMotions` | object |  | Reusable Kiln-owned motion-role bindings for an authored Fisher/Villager roster body. |
| `npcs` | object |  | Friendly NPCs: talk, wares, a place in the roster. |
| `onHits` | object |  | Parts: what an item does to what its wearer hits. |
| `perks` | object |  | Enhancements for an item's perks: the game's rule applies, so one runs once a player has unlocked its slot. |
| `pets` | object |  | Pets: creatures an owner keeps, summons, orders and revives (docs/kiln/modding/pets.md). Kiln keeps the records, makes and retires the bodies and protects them; every choice is the block's. A pet on a game creature asks nothing of players' games. |
| `placements` | object |  | Parts: where and how a player can place something. |
| `processing` | object |  | Parts: how a station works on its own. |
| `props` | object |  | Things placed that stand there: furniture, banners, lamps. |
| `quests` | object |  | Quest chains in the game's own journal: steps, objectives, conditions, rewards. Needs "clients": "mod". |
| `rarityRolls` | object |  | Rarity at creation: which item types roll which rarity (Common to Legendary, by weight) when the game crafts them, loot makes them or a Kiln give asks for none. The game then makes the item at that rarity. Server; asks nothing of players' games. A later definition wins an item type an earlier one also names. |
| `rarityUpgrades` | object |  | Rarity upgrades: which items an upgrade takes, up to which rarity, and what each step costs (items, a chance, what a failed roll costs). Items.UpgradeRarity(player, item, "name") runs one; an upgraded item gets its next enhancement slot in place, which the player unlocks at the workbench as usual. Server; asks nothing of players' games. |
| `recipes` | object |  | Recipes of their own: one more way to make any item at a station, such as a game item at the game's workbench. |
| `resourceCopies` | object |  | A mod's own changed copies of game resources, served under new GUIDs before the game reads its resources while leaving the originals untouched (a mod with "boot": true; docs/kiln/modding/resource-patches.md, Resource copies). Not blocks: kiln.content makes and serves them. |
| `resourcePatches` | object |  | Changes to the game's own resources, made before the game reads them: fields, a template's components, a list's length (a mod with "boot": true; docs/kiln/modding/resource-patches.md). Not blocks: kiln.content applies them. |
| `routines` | object |  | A villager's day plan can schedule ordinary tasks, walks to named places and jobs at stations. An NPC block or Routines.Assign binds the plan on the server. |
| `rules` | object |  | Rules, for behaviours to name. |
| `scaledShapes` | object |  | The game's own shapes at 2, 3 or 4 times their size, each a hammer entry of its own: a table each game merges at its start, so needs "clients": "mod". |
| `screenEffects` | object |  | Full-screen effects: colour grading, a tint, a vignette, fades and flashes. Drawn by each Kiln client; players' games need nothing for them. |
| `seats` | object |  | Seats: the game's sitting, comfort of the chair category. |
| `sounds` | object |  | Sounds of the mod's own: clips and how they play. kiln cook writes their steps into assets/cook.json (tools/soundcook blocks) and cooks them. An effect, a station or code plays one by its name. Players need the mod (clients "mod"). |
| `spells` | object |  | Staff spells. A charge is one item in the stack. |
| `statImports` | array of string |  | Other mods' stats this mod's UI blocks show as stats.<mod>/<id> (since 0.2.0-dev.31): a declared type, not a permission. |
| `stations` | object |  | Stations a player builds: a workbench, or a forge or rack that works on its own. |
| `statuses` | object |  | Buffs and debuffs, made of effects. |
| `strengths` | object |  | Parts: what it takes to dig a material. Use one by name wherever a field takes a strength. |
| `surfaces` | object |  | Parts: how building materials look, defined once for materials of this mod to name. |
| `talentTrees` | object |  | Whole trees of their own, on Kiln's screen. Needs "clients": "mod". |
| `talents` | object |  | Nodes of a skill tree: in the game's own tree with game, else parts for a talent tree. Needs "clients": "mod". |
| `tamings` | object |  | Tamings (Kiln.Taming, docs/kiln/modding/taming.md): which creatures, the steps in order (feed, weaken, use a tool, the game's own step), timeouts, the refund policy and the pet a tame makes. Items, creatures and pets are named as every block names them (a game item, an item block of this mod or another). Its id is <mod id>:<name>; Taming.Begin takes it. Server; asks nothing of players' games. |
| `terrainBrushes` | object |  |  |
| `terrainMaterials` | object |  | New terrain materials: ground, rock or ore, an id and a GUID in the game's tables. 11 fit across all mods, apart from the building materials. Needs "clients": "mod". |
| `toolMaterialPools` | object |  |  |
| `triggers` | object |  | What a player does or is, any of the game's states and actions, driving effects. |
| `vfx` | `kiln-vfx.schema.json section` |  | Effects written from nothing: particles and a light. No compiler, no game data. Built by the game client at start. |
| `villagerCombat` | object |  | Villager combat bodies (since 0.2.0-dev.31.33): which of the game's villagers can fight in this start (a mod with "boot": true, "side": "both", "clients": "mod"; docs/kiln/services/villager-bodies.md). Their templates get a combat body before the game starts; a mod's VillagerCombat order makes one fight. Kiln never lets him die (a lethal hit downs him at 1 health) and he never hits players. Without kiln.combat's villager death guard no villager gets a body. Not blocks: kiln.content applies them. |
| `wands` | object |  | One-handed casters whose attacks are spells of their own: no spell item, no charges. |
| `weaponClasses` | object |  | Parts: your own class of weapon, starting from a premade. |
| `weaponStats` | object |  | Parts: a weapon's numbers. |
| `weapons` | object |  | Weapons that are made exactly as their recipe tooltip shows. |
| `windows` | object |  | Windows and screens of rows: text, values, buttons, toggles and sliders on the mod's config. Drawn by each player's game from the mod's own file, so needs "clients": "mod"; on a dedicated server checked and kept, nothing drawn. |
| `wornLooks` | object |  | Parts: what something looks like on the body. Use one by name wherever a field takes a worn look. The cook finds the files of every look here by itself. |

## ability

Cast on a key, a chat command, an item, or from code. It pays its costs, keeps its cooldown, then does what its delivery says. Its id is <mod>:<name>.

| Key | Type | Required | Notes |
|---|---|---|---|
| `aim` | `"self"` \| `"forward"` \| `"nearestEnemy"` |  | Where it aims (default forward). nearestEnemy: no enemy in range, no cast. |
| `cast` | [cast](#cast) |  |  |
| `command` | string |  | A chat command that casts it, without the prefix. min length 1 |
| `cooldown` | number |  | Seconds, per caster. min 0 |
| `delivery` | [delivery](#delivery) |  |  |
| `description` | string |  |  |
| `item` | [item](#item) |  | An item that casts it when used. cast.charges is how many a cast takes of it. |
| `key` | string |  | The default key ("G", "Shift+F"). Binding it needs the mod on the player's game: "clients": "mod". min length 1 |
| `name` | string | yes | min length 1 |
| `onCast` | [effects](#effects) |  | On the caster, the moment it leaves. |
| `playersOnly` | boolean |  | Keys and commands for players only (default). |
| `range` | number |  | Metres, for aim (default 20). |
| `specialCost` | integer |  | Special-ability charge. min 0 |
| `texts` | [texts](#texts) |  | Its name and description per language (fr, de, pt-BR, ...): the Keys page, its cooldown and a refused cast in each player's game language, the server's replies to a cast in the caster's; a language without a text shows name and description (English). A description in a language needs description too. Since 0.2.0-dev.33.23. |
| `was` | [name](#name) |  |  |

## action

A rule's action: setPhase, attack, custom, { "effect": ..., "on": "target" \| "self" }, flee, backOff, play, immune, pause, enableFeature, disableFeature, heal, summon, cast, { "apply": ..., "on": ... }, or one of the game's { "type": ... }.

Type: object

## affix

One kind of rolled modifier on an item (AffixBlock): its stat, and its tiers with the range each rolls in. A roll picks a tier, then a value in its range, and that value is what the one item carries.

| Key | Type | Required | Notes |
|---|---|---|---|
| `group` | string |  | Affixes of one group never roll onto one item together ("prefix", "element"). min length 1 max length 64 |
| `name` | string | yes | What players read: "of the Bear", "Fleet". Kept with every roll. min length 1 max length 64 |
| `stacks` | boolean |  | Two worn items with it add up (true, the default), or only the highest value counts (false). |
| `stat` | string | yes | The stat it changes while its item is worn or in hand: a stat's key ("strength", "move-speed"), any of the game's attributes by its GameAttributes name ("CritChance_Adder_Melee") or id, or a GUID for another attribute of the game (a share). |
| `tiers` | array of [affixTier](#affixtier) | yes | Its tiers, the weakest first: tier 1 is the first. At least one tier with a weight above 0 has minItemLevel 0. min items 1 max items 16 |

## affixEntry

One affix a pool can give.

| Key | Type | Required | Notes |
|---|---|---|---|
| `affix` | string | yes | An affix of this mod by its name (defined in code or in any blocks file of the mod), or "other-mod:name". min length 1 |
| `weight` | number |  | How likely it is to come up, among the pool's (default 1). min 0 |

## affixName

An affix's or a pool's name, stricter than other blocks': rolled items keep "mod:name", so keep it.

Type: string

## affixPool

Which items roll which affixes, and how many (AffixPoolBlock). A roll picks min to max different affixes by weight, never two of one group.

| Key | Type | Required | Notes |
|---|---|---|---|
| `affixes` | array of [affixEntry](#affixentry) | yes | What can come up. min items 1 max items 256 |
| `items` | array of [itemRef](#itemref) |  | The item types that roll from it: game items, or items of this mod by their block name. Left out: any item with an item entity of its own (gear, tools). min items 1 |
| `max` | integer |  | How many at most (default 1): at least min. min 0 max 8 |
| `min` | integer |  | How many different affixes a roll gives at least (default 1). A pool whose entries can never give that many (entries with a weight above 0, one per group) is refused. min 0 max 8 |

## affixTier

One tier of an affix: the range a roll of this tier takes its value from.

| Key | Type | Required | Notes |
|---|---|---|---|
| `max` | number | yes | The highest value: at least min, and of the same sign. min -1000000 max 1000000 |
| `min` | number | yes | The lowest value: whole points for a whole-number stat (strength: 3), a share for the others (move-speed: 0.05 is 5 %). Negative values make a curse. Never 0, at most 1000000 either way. min -1000000 max 1000000 |
| `minItemLevel` | integer |  | The item level from which this tier can roll (default 0: any). min 0 |
| `step` | number |  | The grid a rolled value lies on. Default: 1 for a whole-number stat, 0.01 (one percent) for a share. |
| `weight` | number |  | How likely a roll takes this tier, among the tiers the item's level allows (default 1). min 0 |

## ai

How it notices and chases: a game creature's tuning to start from, and what to change.

| Key | Type | Required | Notes |
|---|---|---|---|
| `aggro` | number |  | Metres (tested 0 to 1000 m; larger values warn). min 0 |
| `callsForHelp` | boolean |  |  |
| `disable` | string |  | The game's AI features to turn off, comma separated. |
| `enable` | string |  | The game's AI features to turn on, comma separated (EnemyFeatures names). |
| `faction` | string |  |  |
| `fights` | boolean |  |  |
| `flee` | object |  | How it runs from a fight. |
| `flight` | object |  | Experimental (KILNX038, since 0.2.0-dev.33.28). How the flight of a body of your own is set up. It needs a body that can fly: "animation.flightRoles", or a base that already flies. A villager doesn't fly. |
| `hearing` | number |  | Share of the game's noise ranges (known to work up to 10; more warns). min 0 |
| `hears` | boolean |  | False: it does not react to noise. |
| `helpRadius` | number |  | Metres (known to work up to 200; more warns). min 0 |
| `leash` | number |  | How far from its home it chases a target, metres (tested 0 to 1000 m; larger values warn); a target farther out is left alone. 0: no limit. Not set: as its spawner has it. A villager with combat: from his post in a Hold (the shorter of this and the order's leash) or an alarmed Watch, from the player on an Escort; an Attack has none. min 0 |
| `like` | `"vukah"` \| `"scavenger"` \| `"heavy"` \| `"still"` \| `"companion"` |  |  |
| `moves` | boolean |  |  |
| `nightSight` | number |  | Share of its sight at night (known to work up to 4; more warns). min 0 |
| `pickEvery` | number |  | Seconds. max 60 |
| `pickTarget` | string |  | A picker registered with Blocks.Target. |
| `relations` | object |  | Faction name -> how this creature treats it. |
| `returnsHome` | boolean |  | False: it never walks home after a fight. |
| `roam` | object |  | How it wanders (turns the game's Roaming on). |
| `senseEvery` | number |  | Seconds, a day at most (known to work from 0.05 to 60; outside warns). min 0 max 86400 |
| `senseFilter` | string |  | A sense filter registered with Blocks.SenseFilter. |
| `sight` | number |  | Metres (tested 0 to 1000 m; larger values warn). min 0 |
| `sightAngle` | number |  | Half its view, degrees. min 0 max 180 |
| `template` | string |  |  |
| `threat` | number |  | How much it draws enemies' attention, 1 as the game has it (known to work up to 100; more warns). min 0 |
| `tune` | object |  | Any field of the game's AI by path. |

## ammo

What an arrow adds to the bow that shoots it.

| Key | Type | Required | Notes |
|---|---|---|---|
| `damage` | [damage](#damage) |  | The kinds it deals: the shares count, as for a weapon. |
| `delivery` | [projectile](#projectile) |  | A flight of its own. Default: an arrow's. |
| `power` | integer |  | The power it adds to the bow's. Default: damage's total, or an arrow's own. min 0 |

## animBlend

Animations mixed by an input.

| Key | Type | Required | Notes |
|---|---|---|---|
| `circular` | boolean |  |  |
| `clips` | object | yes | Finite numeric input positions (decimal or scientific notation) mapped to clip names, or to { "blend": ... } with an input of its own. kiln lint checks finite values. |
| `input` | string |  | moveDirection, hitDirection, lookYaw, groundSpeed, ..., or a name of your own (<mod>:<name> for another mod's). |
| `smoothing` | number |  | The engine's smoothing of the input, 0.2 without it; -1: none. min -1 |

## animBlendItem

A blend as an item of a blend.

| Key | Type | Required | Notes |
|---|---|---|---|
| `blend` |  | yes |  |

## animClip

What a state plays: a glTF animation's name, or { "clip": name, ... }, or { "blend": ... }.

Type: string or object

## animLayer

Played over the states: always, on an overlay, or one animation of its own per state (states).

| Key | Type | Required | Notes |
|---|---|---|---|
| `blend` | [animBlend](#animblend) |  |  |
| `bones` | array of string |  |  |
| `clip` | string |  |  |
| `events` | array of object |  | Events on the clip's timeline, written into the clip: {"at": seconds, ...} with sound, vfx, foot, noise or ground. Loads since 0.2.0-dev.33.28. |
| `fadeIn` | number |  |  |
| `fadeOut` | number |  |  |
| `loop` | boolean |  | Plays again when its animation ends. Default false: it plays once, so a layer that always plays wants true. Since 0.2.0-dev.33.28. |
| `mode` | `"override"` \| `"additive"` |  | override replaces what plays, additive adds to it and needs reference. Default: additive with a reference, else override. Since 0.2.0-dev.33.28. |
| `name` | string |  |  |
| `overlay` | string |  |  |
| `reference` | string |  |  |
| `speed` | number |  |  |
| `states` | object |  | A clip or blend of its own per state of the same animation, by the state's name (idle, walk, ... as well), in place of clip, blend and overlay. A state not named shows what plays below. The layer changes over when the body does, over that state's blendIn and blendCurve. Since 0.2.0-dev.33.28. |
| `weight` | number |  |  |

## animLayerState

What a layer plays in one state: a glTF animation's name, or { "clip": name, ... }, or { "blend": ... }.

Type: string or object

## animatedModel

A model that moves: a skinned model of the mod's and the graph that moves it (then clients "mod"). On an item for the hand: held in the class's hand with the look's vfx on it. On a glider: its wing (since 1.0). On a container or a door: a lid that opens or a door that swings when the game opens it; its graph step has furniture. Other placed things refuse it. Each is a GUID or the name of its model or graph step of assets/cook.json.

| Key | Type | Required | Notes |
|---|---|---|---|
| `graph` | string |  | The graph that moves it: a GUID or its graph step's name. A glider's wing can leave it out and moves as the game's first glider. min length 1 |
| `leftGraph` | string |  | Daggers only: the left hand's graph. Default: graph. min length 1 |
| `leftModel` | string |  | Daggers only: the left hand's model. Default: model. min length 1 |
| `model` | string |  | The skinned model: a GUID or its model step's name. min length 1 |

## animation

How a body moves: a glTF of the mod with its clips (cooked when the mod builds), the engine's states and your own. Or a premade: "like".

| Key | Type | Required | Notes |
|---|---|---|---|
| `clips` | string |  | The glTF file, its path in the mod's folder: not starting with a slash, a backslash or a drive (C:), and without two dots in a row. |
| `dead` | [animClip](#animclip) |  |  |
| `fall` | [animClip](#animclip) |  |  |
| `feet` | [animationFeet](#animationfeet) |  |  |
| `flightRoles` | object |  | Exact cooked state names for native flight animation roles. |
| `gaits` | array of [animationGait](#animationgait) |  | On an authored graph, speed-driven states ordered from the slowest gait to the fastest. |
| `hit` | [animClip](#animclip) |  |  |
| `idle` | [animClip](#animclip) |  |  |
| `idleCombat` | [animClip](#animclip) |  |  |
| `idleSneak` | [animClip](#animclip) |  |  |
| `layers` | array of [animLayer](#animlayer) |  |  |
| `like` | `"vukah"` \| `"scavenger"` \| `"fisher"` \| `"villager"` |  |  |
| `retarget` | object |  | The clips are authored on a rig of their own: play them on "skeleton" (a body's) by pairing joints. Each paired joint turns as its source turns; translations carry over on the hips, scaled by the rigs' heights. |
| `run` | [animClip](#animclip) |  |  |
| `skeleton` | string |  |  |
| `sneak` | [animClip](#animclip) |  |  |
| `sprint` | [animClip](#animclip) |  |  |
| `stagger` | [animClip](#animclip) |  | What a hit reaction, a stun or a parry plays over the whole body. Default: the hit clip once, else Idle. |
| `states` | object |  | States of your own, by name. |
| `stun` | [animClip](#animclip) |  |  |
| `template` | string |  | A game creature whose graph this is. |
| `walk` | [animClip](#animclip) |  |  |

## animationFeet

The game's own foot solver under the creature, so that its feet stand on the ground that is there. The cook puts it into the graph, and the creature's template gets the solver's component by itself. See "Foot solvers" in the animation docs. Since 0.2.0-dev.33.28.

| Key | Type | Required | Notes |
|---|---|---|---|
| `along` | object |  | Joints that hang on a leg's joint and go where it goes: joint -> the one it hangs on. |
| `legs` | array of array of string | yes | Each leg: its joints from the one the solver starts with down to the foot. A leg of two has no knee and does not move. Up to 255 legs (u8 count); known to work up to 256 joints in all legs together (the cook warns above 256). min items 1 max items 255 |
| `off` | array of string |  | States in which the solver rests: your states' names, or the engine's fields ("fall"). |
| `settings` | object |  | The game's FeetIKSettings, field by field. What you leave out is Kiln's for a four-legged creature, the values tried in the game by a creature mod. "No effect measured": it changed nothing in the game's solver run outside the game. |
| `strength` | string |  | A number of yours that sets how much of the solver shows: 0 none, 1 all. A number nobody set reads 0. min length 1 |

## animationGait

| Key | Type | Required | Notes |
|---|---|---|---|
| `enterAt` | number | yes | Enter at this speed or above, in metres per second. |
| `leaveBelow` | number | yes | Leave below this speed, in metres per second. Each threshold increases with gait speed. |
| `state` | string | yes | Case-sensitive state name on the cooked graph. min length 1 Pattern `\S`. |

## anyFit

Type: `"female"` \| `"hat"` \| `"hood"` \| `"noArmor"` \| `"shield"` \| `"tight"` \| `"armsTight01"` \| `"legsBeltTight"` \| `"legsFeetTight"` \| `"legsFeetTight01"` \| `"jaw01"` \| `"jaw02"` \| `"jaw03"` \| `"jaw04"` \| `"jaw05"` \| `"jaw06"` \| `"jaw07"` \| `"jaw08"` \| `"jaw09"` \| `"jaw10"` \| `"jaw11"` \| `"jaw12"` \| `"jaw13"` \| `"jaw14"` \| `"jaw15"` \| `"jaw16"`

## applies

A status put on the target.

Type: [ref](#ref) or object

## area

Everything around the place gets these effects; who is in it is found when it happens.

| Key | Type | Required | Notes |
|---|---|---|---|
| `affects` | `"enemies"` \| `"friends"` |  | Default enemies. |
| `effects` | [effects](#effects) | yes |  |
| `hitProps` | `"none"` \| `"props"` \| `"propsAndPlants"` |  | Whether breakable props in the area also take its damage: none (default, creatures only), props (leaves crops and wild plants alone), or propsAndPlants. Hits run through the game's damage path credited to the caster, so Flame Altar base permissions apply. Since 1.0. |
| `radius` | number | yes | Metres. |
| `vfx` | [vfx](#vfx) |  | A VFX where the area is, once. Its size is the VFX's own. |

## armor

| Key | Type | Required | Notes |
|---|---|---|---|
| `description` | string |  |  |
| `itemClass` | [itemClass](#itemclass) |  |  |
| `look` | [wornLookRef](#wornlookref) |  | What it looks like on the body: a model of the mod's own. It wins over visual for what is worn; visual still gives the dropped model and the tint. |
| `loot` | [loot](#loot) |  |  |
| `name` | string | yes | min length 1 |
| `onHitTaken` | [hits](#hits) |  | What every hit the wearer takes does to whoever dealt it, while it is worn, with no unlock. |
| `perks` | [perks](#perks) |  |  |
| `recipe` | [recipe](#recipe) |  |  |
| `set` | `"warrior"` \| `"mage"` \| `"ranger"` or [ref](#ref) or [armorSet](#armorset) |  | A family of looks: this takes the look the set has for its slot. visual wins over it. |
| `slot` | `"head"` \| `"chest"` \| `"arms"` \| `"legs"` \| `"feet"` \| `"ring"` \| `"cloak"` or [ref](#ref) or [armorSlot](#armorslot) | yes | Where it is worn. cloak (since 1.0): Kiln's own slot for a cloak on the back, beside the chest piece, which every player gets while a mod with one is loaded; the piece needs a look. |
| `source` | string |  | Where to get it, in the tooltip. Not given: nothing. |
| `stats` | [armorStatsRef](#armorstatsref) |  |  |
| `tweak` | [tweak](#tweak) |  |  |
| `visual` | [visualRef](#visualref) |  |  |
| `was` | [name](#name) |  |  |

## armorLook

A set's look for a slot, inline or by name. An inline look with vfx and no visual-only fields is a worn look.

Type: [ref](#ref) or [visual](#visual) or [wornLook](#wornlook)

## armorSet

A family of looks, one per slot.

| Key | Type | Required | Notes |
|---|---|---|---|
| `arms` | [armorLook](#armorlook) |  |  |
| `chest` | [armorLook](#armorlook) |  |  |
| `cloak` | [armorLook](#armorlook) |  | The look of a cloak, a worn look. Since 1.0. |
| `feet` | [armorLook](#armorlook) |  |  |
| `head` | [armorLook](#armorlook) |  |  |
| `legs` | [armorLook](#armorlook) |  |  |

## armorSlot

Your own slot: it brings its look and stats to the pieces worn there.

| Key | Type | Required | Notes |
|---|---|---|---|
| `like` | `"head"` \| `"chest"` \| `"arms"` \| `"legs"` \| `"feet"` \| `"ring"` \| `"cloak"` | yes | The premade it starts from. |
| `stats` | [armorStatsRef](#armorstatsref) |  |  |
| `visual` | [visualRef](#visualref) |  |  |

## armorStats

What a piece of armor gives. A number left out: what its slot has at that level.

| Key | Type | Required | Notes |
|---|---|---|---|
| `bonus` | object |  | What wearing it adds; the tooltip follows. A share (melee-damage) is 0.05 for 5%. |
| `level` | [level](#level) |  |  |
| `magical` | integer |  | The tooltip's magical armour. min 0 |
| `physical` | integer |  | The tooltip's physical armour. min 0 |
| `rarity` | [rarity](#rarity) |  |  |
| `resist` | object |  | Armour against one kind, on top of the two above. |

## armorStatsRef

Type: [ref](#ref) or [armorStats](#armorstats)

## baseRule

One base rule. Every member is optional; a rule never lowers the game's numbers.

| Key | Type | Required | Notes |
|---|---|---|---|
| `buildAreaPercent` | integer \| null |  | Every altar level's build zone at this share of the game's own size, at most 256 metres on an axis. min 100 max 200 |
| `extraAltars` | integer |  | This many more Flame Altars than the game's own number at every Flame level; the result is at most 16. min 0 max 15 |
| `format` | `1` |  |  |
| `minimumAltars` | integer \| null |  | At least this many Flame Altars at every Flame level. Above 16 is refused: the game counts no more. min 1 max 16 |
| `sizes` | array \| null |  | At least this full size for an altar of a level, one entry per level. |

## beard

A beard: a worn look on the jaw. A morph target named Female is its shape on a female head.

| Key | Type | Required | Notes |
|---|---|---|---|
| `colors` | array of [lookRef](#lookref) |  | The colours pickers offer with it: colour blocks (hair; beards: hair or beard) or the game's hair colours. Default: every colour (experimental KILNX037). |
| `description` | string |  |  |
| `look` | [wornLookRef](#wornlookref) | yes |  |
| `name` | string | yes | min length 1 |
| `preview` | [iconPng](#iconpng) |  | Its picture for Kiln's pickers: a PNG in the mod's folder (experimental KILNX037). |
| `tweak` | [tweak](#tweak) |  |  |
| `unlock` | [lookUnlock](#lookunlock) |  |  |
| `was` | [name](#name) |  |  |

## bed

A bed: the game's sleep and rest. Starts from the game's wooden bed; visual.like names another.

| Key | Type | Required | Notes |
|---|---|---|---|
| `comfort` | [ref](#ref) or [comfort](#comfort) |  |  |
| `description` | string |  |  |
| `lies` | [spot](#spot) |  | Where the player lies. Default: the starter's spot. |
| `light` | [vfx](#vfx) |  | A VFX on it for as long as it stands: where the game's lamps have their light. |
| `loot` | [loot](#loot) |  |  |
| `name` | string | yes | min length 1 |
| `onInteract` | [interactionRef](#interactionref) |  | What happens when a player uses it. |
| `placement` | [ref](#ref) or [placement](#placement) |  |  |
| `provides` | boolean |  | A recipe elsewhere can ask for it nearby (needsProps). It takes one of the game's 13 free places for crafting props, in every game that has the mod; a prop of code is there from the second start. Needs "clients": "mod". |
| `recipe` | [recipe](#recipe) |  | How the item that places it is made. |
| `skipsNight` | boolean |  | When every player in the world sleeps at night in such beds, the morning comes. Kiln's, on the server. |
| `spawnPoint` | boolean |  | A player who dies comes back at the last of these beds they slept in. Kiln's, on the server. |
| `texts` | [textPlaces](#textplaces) |  |  |
| `tweak` | [tweak](#tweak) |  |  |
| `tweakPlaced` | [tweak](#tweak) |  | The same, set on the template it places (templates section paths). |
| `visual` | [visualRef](#visualref) |  | Its look: like (a game item that places something: model, collision and how it places), or model (item:<name>, or the GUID of a model your assets/assets.json serves). |
| `was` | [name](#name) |  |  |

## behaviour

What a creature does: attacks and rules on top of the game's combat AI, or a brain.

| Key | Type | Required | Notes |
|---|---|---|---|
| `attacks` | array of [ref](#ref) or [creatureAttack](#creatureattack) |  | max items 32 |
| `brain` | string |  | A brain registered with Blocks.Brain. |
| `like` | `"vukah-melee"` \| `"scavenger-melee"` \| `"none"` |  |  |
| `perception` | object |  | How the brain sees. Only with a brain. Left out: distance and faction. |
| `phases` | array of string |  |  |
| `pickAttack` | string |  |  |
| `pickEvery` | number |  | Seconds. max 60 |
| `rules` | array of [ref](#ref) or [rule](#rule) |  | max items 32 |
| `template` | string |  |  |

## blueprint

A new shape on the game's building materials: beside the walls and floors in the build menu, taking every material they take.

| Key | Type | Required | Notes |
|---|---|---|---|
| `cells` | array of array of string | yes | Layers from the bottom up; in a layer, rows from the back to the front; in a row, # a cell and . or a space none. Half a metre a cell, 32 at most each way. min items 1 max items 32 |
| `cost` | integer |  | Obsolete and not used: a placement takes one block of the chosen material per cell it fills, as the game's own shapes do. min 1 max 9999 |
| `description` | string |  |  |
| `materialPool` | string |  | min length 1 |
| `name` | string | yes | min length 1 |
| `recipe` | [recipe](#recipe) |  |  |
| `roof` | boolean |  | A roof shape: it cycles through the roof materials. |
| `tweak` | [tweak](#tweak) |  |  |
| `was` | [name](#name) |  |  |

## body

What a creature is: a skinned glTF of the mod, or a game creature's body ("like").

| Key | Type | Required | Notes |
|---|---|---|---|
| `attachmentPoints` | array of [bodyPoint](#bodypoint) |  | Case-sensitive names for slots on an authored body's skeleton. max items 36 |
| `chains` | array of [modelChain](#modelchain) |  | Joint chains of the model's skeleton the game swings, cooked into it when the mod builds. Needs the cook feature modelcook.chains2 (on) and scale 1. |
| `cloth` | array of [modelCloth](#modelcloth) |  | Primitives of the model the game simulates as cloth, cooked into it when the mod builds (assets/physics.json's form). Needs the cook feature modelcook.cloth (on) and scale 1. max items 255 |
| `colliders` | array of [collider](#collider) |  | max items 2 |
| `hitShapes` | array of [bodyHitShape](#bodyhitshape) |  | Joint-attached combat hit shapes (boxes, capsules, spheres) on an authored body's skeleton, without using attachment slots. |
| `like` | `"vukah"` \| `"scavenger"` \| `"fisher"` \| `"villager"` |  |  |
| `model` | string |  | The glTF file, its path in the mod's folder: not starting with a slash, a backslash or a drive (C:), and without two dots in a row. |
| `scale` | number |  | 1 as modelled (known to work up to 20; more warns). |
| `size` | object |  |  |
| `skeleton` | string |  |  |
| `slots` | object |  | The game's attachment slots on joints: { "HandR": "hand_r" }. |
| `template` | string |  |  |
| `tool` | string |  |  |
| `visualBounds` | [bodyVisualBounds](#bodyvisualbounds) |  |  |
| `workshop` | string |  | Pattern `^0x[0-9a-fA-F]+$`. |

## bodyHitShape

One combat hit shape attached to a skeleton joint in unscaled joint-local game axes.

| Key | Type | Required | Notes |
|---|---|---|---|
| `center` | array of number |  | Shape centre [x, y, z] in unscaled joint-local game axes, default [0, 0, 0]. min items 3 max items 3 |
| `damageFactor` | number |  | Damage multiplier applied before combat hooks (default 1; any finite value >= 0). min 0 |
| `enabled` | boolean |  | Whether the shape starts enabled when the creature spawns (default true). |
| `halfLength` | number |  | Half of the capsule cylinder length in metres (default 0; total length is 2 * halfLength + 2 * radius). min 0 |
| `halfSize` | array of number |  | Box half-extents [hx, hy, hz] in metres (required for box). min items 3 max items 3 |
| `joint` | string | yes | Skeleton joint name. min length 1 Pattern `\S`. |
| `name` | string |  | Optional free shape name reported in combat events and used by runtime enable/disable toggles. Multiple shapes may share a name. min length 1 max length 63 Pattern `\S`. |
| `orientation` | array of number |  | Optional joint-local rotation quaternion [x, y, z, w], default [0, 0, 0, 1]. min items 4 max items 4 |
| `radius` | number |  | Capsule or sphere radius in metres (required for capsule and sphere). |
| `shape` | `"box"` \| `"capsule"` \| `"sphere"` |  | Shape kind: box (default), capsule (along joint X), or sphere. |

## bodyPart

A body part, or what is worn in a slot. Hidden, it is not drawn.

Type: `"head"` \| `"hair"` \| `"eyeBrow"` \| `"beard"` \| `"neck"` \| `"collar"` \| `"chest"` \| `"waist"` \| `"crotch"` \| `"upperArms"` \| `"lowerArms"` \| `"hands"` \| `"upperLegs"` \| `"lowerLegs"` \| `"feet"` \| `"armorHead"` \| `"armorUpperBody"` \| `"armorArms"` \| `"armorLowerBody"` \| `"armorFeet"` \| `"ringLeft"` \| `"ringRight"` \| `"shield"` \| `"mainHand"`

## bodyPartBlock

A custom humanoid body part on the existing player rig: a worn look in one of the 15 BodyPartSlot slots (part), or in a place of a mod's (place).

| Key | Type | Required | Notes |
|---|---|---|---|
| `description` | string |  |  |
| `gradient` | `"none"` \| `"hair"` \| `"beard"` |  | A part in a place: takes the gradient of the character's hair or beard colour. A game material that has one shows it, and a material block with gradient. |
| `hiddenBy` | array of [bodyPart](#bodypart) |  | A part in a place: not drawn while any of these equipment slots draws something. |
| `hiddenFor` | [anyFit](#anyfit) or array of [anyFit](#anyfit) |  | A part in a place: not drawn while any of these fits is raised ("hood"). |
| `hiddenWith` | array of [bodyPart](#bodypart) |  | A part in a place: not drawn while the game hides any of these on the character. |
| `hideInFirstPerson` | boolean |  | A part in a place: not drawn on the player's own character in first person. |
| `look` | [wornLookRef](#wornlookref) | yes |  |
| `name` | string | yes | min length 1 |
| `part` | [bodyPartSlot](#bodypartslot) |  |  |
| `place` | string |  | The place it goes in (bodyPlaces): a block of this mod by name, or "mod-id:name". Since 0.2.0-dev.33.34. min length 1 Pattern `\S`. |
| `tweak` | [tweak](#tweak) |  |  |
| `was` | [name](#name) |  |  |

## bodyPartSlot

Type: `"head"` \| `"hair"` \| `"eyeBrow"` \| `"beard"` \| `"neck"` \| `"collar"` \| `"chest"` \| `"waist"` \| `"crotch"` \| `"upperArms"` \| `"lowerArms"` \| `"hands"` \| `"upperLegs"` \| `"lowerLegs"` \| `"feet"`

## bodyPlace

A place on the character that holds one body part (BodyPlaceBlock, experimental KILNX037).

| Key | Type | Required | Notes |
|---|---|---|---|
| `description` | string |  |  |
| `name` | string | yes | The place's name on pickers. min length 1 |
| `unlock` | [lookUnlock](#lookunlock) |  |  |
| `was` | [name](#name) |  |  |

## bodyPoint

| Key | Type | Required | Notes |
|---|---|---|---|
| `name` | string | yes | Pattern `^[A-Za-z0-9_.-]{1,64}$`. |
| `offset` | array of number |  | Unscaled joint-local [x, y, z] metres in game axes, default [0, 0, 0]. min items 3 max items 3 |
| `seat` | object |  | Optional upright rider capsule for rest-pose clearance warnings, with its base at the point. Height includes caps and must be at least twice the radius. |
| `slot` | string | yes | The engine slot declared on a named joint in this body's slots object. |

## bodyRegion

A region of one of the game's body parts that can be hidden (BodyRegionBlock, experimental KILNX037), written in the rest pose of kiln skeleton player's GLB: metres, y up, +z forward. Several of volumes, model and bone count together.

| Key | Type | Required | Notes |
|---|---|---|---|
| `bone` | string |  | A joint of the player's skeleton: everything weighted at least half to it. min length 1 |
| `model` | string |  | A closed mesh of the mod's own that holds the region, in the same space. Pattern `\.([gG][lL][bB]\|[gG][lL][tT][fF])$`. A file that must exist. |
| `name` | string | yes | The region's name. min length 1 |
| `of` | [bodyPartSlot](#bodypartslot) | yes | Which of the game's body parts it is on: every model of that slot gets it. |
| `volumes` | array of [regionVolume](#regionvolume) |  | Ellipsoids that hold the region. |
| `was` | [name](#name) |  |  |

## bodyVisualBounds

Visual extents relative to the body's root in unscaled game-space metres. Independent of navigation size and colliders.

| Key | Type | Required | Notes |
|---|---|---|---|
| `max` | array of number | yes | Maximum [x, y, z] on the body's local axes. Every axis must be at least its minimum, with a positive extent on one or more axes. min items 3 max items 3 |
| `min` | array of number | yes | Minimum [x, y, z] on the body's local axes. min items 3 max items 3 |

## boneClipBlock

A clip for bones: a bone set's own, the player's, or both, laid over what the game plays. Since 0.2.0-dev.33.34.

| Key | Type | Required | Notes |
|---|---|---|---|
| `animation` | string |  | The animation's name in the file; left out when the file has one. |
| `bones` | [boneNames](#bonenames) or object |  | The bones the clip moves: a list, or each with a weight from 0 to 1. Left out: all the file moves. |
| `fade` | number |  | Seconds it blends in and out. Default `0.2`. min 0 |
| `gltf` | string | yes | The glTF file that holds the animation. Pattern `\.([gG][lL][bB]\|[gG][lL][tT][fF])$`. |
| `keepsDirection` | [boneNames](#bonenames) |  | Bones that keep the direction the game gave them. |
| `loop` | boolean |  | Default `true`. |
| `name` | string |  | The clip's name as players read it. |
| `order` | integer |  | A higher order lies over a lower one. |
| `set` | string |  | The bone set whose own bones the clip may move, by block name. |
| `speed` | number |  | Default `1`. min 0 |
| `was` | [name](#name) |  |  |
| `weight` | number |  | Default `1`. min 0 max 1 |
| `while` | string |  | "always", or a player state or action: Kiln plays the clip while the player is in it. |

## boneNames

Type: array of string

## boneSetBlock

Bones of a mod's own on the player's skeleton, read from one glTF file made from kiln skeleton player. Since 0.2.0-dev.33.34.

| Key | Type | Required | Notes |
|---|---|---|---|
| `model` | string | yes | The glTF file whose armature has the player's bones and the mod's. Pattern `\.([gG][lL][bB]\|[gG][lL][tT][fF])$`. |
| `name` | string |  | The set's name as players read it. |
| `swing` | array of [modelChain](#modelchain) |  | Lines of own bones the game swings by itself. |
| `was` | [name](#name) |  |  |

## buffTag

A kind of buff: poison, fire, frost, slow, bleed, shroud, stun, wet, or a mod's own (lower-case letters, digits, -). max length 64 Pattern `^[a-z0-9-]*[a-z][a-z0-9-]*$`.

Type: string

## buildingMaterial

A new building material.

| Key | Type | Required | Notes |
|---|---|---|---|
| `comment` | string |  |  |
| `description` | string |  |  |
| `icon` | string |  | The block item's picture: a PNG in the mod's folder, or item:<name>. Without one, each client draws a block of its surface. min length 1 |
| `name` | string | yes | The block item's name, as players read it. min length 1 |
| `recipe` | [recipe](#recipe) |  |  |
| `roof` | boolean |  | A roof material: the roof pieces list it, not the walls. |
| `strength` | [strengthRef](#strengthref) |  |  |
| `surface` | [buildingSurfaceRef](#buildingsurfaceref) |  | How it looks. Without one, like the game's Rough Stone. |
| `was` | string |  | The block's old name, after a rename: the material's id comes from it, so its walls stay in every world. |

## buildingMaterialPool

| Key | Type | Required | Notes |
|---|---|---|---|
| `materials` | array of object or object | yes | min items 1 max items 64 |
| `name` | string | yes | min length 1 |
| `roof` | boolean |  |  |
| `was` | string |  | min length 1 |

## buildingSurface

How a building material looks. On a new material a layer left out repeats side (edgeTop repeats edge); on a retexture it stays the game's.

| Key | Type | Required | Notes |
|---|---|---|---|
| `bevel` | number |  | Metres the edges are rounded by. Default 0.01 (0..1 is the tested range; higher warns). min 0 |
| `bottom` | [surfaceLayer](#surfacelayer) |  |  |
| `comment` | string |  |  |
| `decoration` | string |  | A game material whose edge decoration it shows, or "none". |
| `edge` | [surfaceLayer](#surfacelayer) |  |  |
| `edgeCurve` | number |  | How the edge layer blends in, as the game keeps it: 1 a hard edge, 0.5 softer (0..1 is the tested range; higher warns). |
| `edgeOnlySide` | boolean |  | The edge layer only on the sides of a block. Default true. |
| `edgeTop` | [surfaceLayer](#surfacelayer) |  |  |
| `mapping` | `"default"` \| `"wood"` |  | How the maps lie on a block. A roof material always maps as a roof. |
| `noise` | [surfaceLayer](#surfacelayer) |  |  |
| `noiseRange` | array of number |  | [start, full]: where the noise layer starts to show and where it covers all. Default [0.33, 0.75] (-4..4 is the tested range; outside warns). min items 2 max items 2 |
| `side` | [surfaceLayer](#surfacelayer) |  |  |
| `top` | [surfaceLayer](#surfacelayer) |  |  |

## buildingSurfaceRef

A building surface, inline or by the name of one in this mod's surfaces sections.

Type: string or [buildingSurface](#buildingsurface)

## buildingTool

| Key | Type | Required | Notes |
|---|---|---|---|
| `brushes` | array of [ref](#ref) | yes | min items 1 max items 64 |
| `description` | string |  | max length 16384 |
| `icon` | string |  | min length 1 |
| `identity` | [identity](#identity) |  |  |
| `materialPool` | [ref](#ref) |  |  |
| `name` | string | yes | min length 1 max length 1024 |
| `primary` | [terrainToolAction](#terraintoolaction) | yes |  |
| `secondary` | [terrainToolAction](#terraintoolaction) | yes |  |
| `was` | [name](#name) |  |  |

## cast

How a spell or an ability is cast: animation, timing, costs.

| Key | Type | Required | Notes |
|---|---|---|---|
| `aim` | `"view"` \| `"ground"` |  | How the player aims it (a spell only). ground: the spell's item shows the game's ground ring while the staff aims (Pillar of Flames'), and its aim (at: aim, a teleport to the aim) is the ring's point. Default view: no ring, the view ray. Since 0.2.0-dev.32.37. |
| `aimRadius` | number |  | With aim ground: the ring's radius in metres. Default: the radius of what the spell puts at the aim (a zone, an area, a dig), else the ring's own size. max 50 |
| `aimRange` | number |  | With aim ground: how far the ring reaches, in metres (the game's cursor reaches 31 m at most). Default: the longest aimRange of what the spell puts at the aim, else 50 (a like spell: its own). max 200 |
| `animation` | `"fast-bolt"` \| `"lob"` \| `"channel"` or object |  | The motion. A spell's default is fast-bolt; an ability's, none. On a spell an object changes it: like (a premade; default fast-bolt), animation, hitAt (the release, as releaseAt). |
| `channel` | object |  | Hold to cast (a spell only): the game's channel motion, the beam lasts while it is held, and the game takes mana while it is held. The delivery is a beam. What shows on the caster while it charges is the Shroud Beam's effect; cast.vfx replaces it (since 1.0.0). Since 0.2.0-dev.32.37. |
| `chargeSeconds` | number |  | A spell's charge time in seconds (the tooltip's Charge Time). Default: the animation's, or a like spell's own (with no animation). An ability's or a wand attack's cast does not take it. min 0 |
| `charges` | integer |  | How many a cast takes of a spell's stack or an ability's item. 0: none, used for ever. Default 1. min 0 |
| `manaCost` | integer |  | min 0 |
| `releaseAt` | number |  | Seconds into the animation the spell leaves the staff. |
| `staminaCost` | integer |  | min 0 |
| `vfx` | [vfx](#vfx) |  |  |

## chainSphere

| Key | Type | Required | Notes |
|---|---|---|---|
| `joint` | string | yes | The joint it follows (name or j<index>). min length 1 |
| `radius` | number | yes | Metres (known to work up to 8 m; larger radii warn). |
| `type` | `"sphere"` | yes |  |
| `x` | number | yes |  |
| `y` | number | yes |  |
| `z` | number | yes |  |

## characterColor

A named character colour (CharacterColorBlock, experimental KILNX037).

| Key | Type | Required | Notes |
|---|---|---|---|
| `base` | string |  | The game's colour of the same list the game's bytes keep ("Skin 03", "Hair Colour 12", its number or id); default: the game's colour closest to color. min length 1 |
| `color` | [lookColor](#lookcolor) | yes |  |
| `kind` | `"skin"` \| `"hair"` \| `"beard"` \| `"eyes"` \| `"eyeBrows"` | yes | Its list: skin, hair (hair and beards), beard (beards only), eyes or eyeBrows. |
| `name` | string | yes | The colour's name on every picker. min length 1 |
| `tips` | [lookColor](#lookcolor) |  | Hair and beard: the colour at the tips (default: color all along). |
| `unlock` | [lookUnlock](#lookunlock) |  |  |
| `was` | [name](#name) |  |  |

## characterPreset

A character preset (CharacterPresetBlock, experimental KILNX037). Every field left out is its base's.

| Key | Type | Required | Notes |
|---|---|---|---|
| `base` | string | yes | The game's preset it starts from ("Preset 07", its number or id); the game's bytes keep it. min length 1 |
| `beard` | [lookRef](#lookref) |  | A beard block, one of the game's beards, or "none". |
| `beardColor` | [lookRef](#lookref) |  | A hair or beard colour block or one of the game's hair colours. |
| `body` | `"female"` \| `"male"` |  | The body type (default: the base's). |
| `data` |  |  | The mod's own data of the preset (any JSON value), handed back as CharacterPresetInfo.Data. |
| `eyeBrows` | [lookRef](#lookref) |  | An eyebrow colour block or one of the game's eyebrow colours. |
| `eyes` | [lookRef](#lookref) |  | An eye colour block or one of the game's eye colours. |
| `group` | string |  | The mod's grouping of its presets ("Race", "Class"): pickers show presets by group. min length 1 |
| `hair` | [lookRef](#lookref) |  | A hair block, one of the game's hairstyles, or "none". |
| `hairColor` | [lookRef](#lookref) |  | A hair colour block or one of the game's hair colours. |
| `inCreator` | boolean |  | True: the preset is also a tile in the first tab of the game's own creator and barber, after the game's. Client: Kiln with ui.character_editor.presets. Since 0.2.0-dev.33.42 (mod API 0.2.82). Default `false`. |
| `name` | string | yes | The preset's name on every picker. min length 1 |
| `parts` | object |  | Applying this preset replaces custom body parts. For each slot, use a matching bodyParts block name or handle, a game part such as VC_Body_Hands_01, or "none" to hide the part. Use "mod:name" to identify a block from another mod. Omitted slots use the base preset. Missing or mismatched parts also use the base and produce a diagnostic. |
| `places` | object |  | Parts in mods' places, by place (a bodyPlaces block of this mod by name, or "mod-id:name"): the part's bodyParts block (this mod's by name, or "mod-id:name"). A preset empties every place it doesn't name. Since 0.2.0-dev.33.34. |
| `preview` | [iconPng](#iconpng) |  | The preset's picture for pickers, and with inCreator on its tile: a PNG in the mod's folder. A tile is 2 wide to 3 high (512x768 is best). |
| `skin` | [lookRef](#lookref) |  | A skin colour block or one of the game's skin colours. |
| `unlock` | [lookUnlock](#lookunlock) |  |  |
| `voice` | string |  | One of the game's voices ("Voice 04", its number or id). min length 1 |
| `was` | [name](#name) |  |  |

## clothCollider

| Key | Type | Required | Notes |
|---|---|---|---|
| `type` | `"sphere"` \| `"capsule"` | yes |  |

## clothSphere

| Key | Type | Required | Notes |
|---|---|---|---|
| `joint` | string \| null |  | The joint it follows (name or j<index>); null: rigid, on a model without a skeleton. min length 1 |
| `radius` | number | yes | Metres (known to work up to 8 m; larger radii warn). |
| `x` | number | yes |  |
| `y` | number | yes |  |
| `z` | number | yes |  |

## collider

| Key | Type | Required | Notes |
|---|---|---|---|
| `height` | number |  | Metres, a capsule's caps included. At least 0; a capsule must be at least 2 * radius high (checked by kiln lint). min 0 |
| `radius` | number |  | Metres. |
| `shape` | `"capsule"` \| `"sphere"` |  |  |

## comfort

What the game's comfort counts, for whoever rests within range. Only the best of a category counts.

| Key | Type | Required | Notes |
|---|---|---|---|
| `amount` | integer | yes | min 0 |
| `category` | `"hearth"` \| `"bed"` \| `"chair"` \| `"table"` \| `"bench"` \| `"throne"` \| `"bathtub"` \| `"sink"` \| `"toilet"` \| `"shower"` \| `"carpet"` \| `"illumination"` \| `"flame"` \| `"trophy"` \| `"stool"` \| `"kitchen"` \| `"wellness"` |  | Default hearth. |
| `range` | number |  | Metres. Default 5. |
| `warmth` | integer |  | Resistance to the cold near it. Default 1. min 0 |

## condition

A rule's condition: healthBelow, healthAbove, targetWithin, targetBeyond, hasBuff, time, night, day, inPhase, custom, not, inCombat, state, hasTarget, targetIsPlayer, targetHealthBelow, hitWithin, chance, targetAtHome, enemiesNear, alliesNear, summonsBelow, or one of the game's { "type": ... }.

Type: object

## container

Something that holds items. Starts from the game's small chest; visual.like names another.

| Key | Type | Required | Notes |
|---|---|---|---|
| `accepts` | [itemSelector](#itemselector) |  | The items players may put in, by hand or with one of the game's buttons. What is inside stays and can always be taken out. Default: every item. |
| `areaDeposit` | boolean |  | True: takes quick-stack area deposits into base storage (enables craftingStock when craftingStock is left out; refused when craftingStock is false). False: turns area deposits off while keeping crafting stock. Default: the starter's (or false when craftingStock is added to a non-Magic starter). |
| `comfort` | [ref](#ref) or [comfort](#comfort) |  |  |
| `craftingStock` | boolean |  | True: counts as its base's crafting stock (linked storage, as Magic chests do). False: takes crafting stock off even on a Magic chest starter. Default: the starter's. |
| `defaultLoot` | [ref](#ref) or [lootTable](#loottable) |  | What it holds when it is placed: a lootTables block by name, or a table written here. Kiln rolls it on the server and gives the stacks into the container once for each container it finds (after a restart, or placed again on the same spot, it is not filled again). A container a player can make is filled at each new spot. |
| `description` | string |  |  |
| `lid` | object |  | How its lid moves: the game's toggle animation. A client sight. A field left out is the starter's. |
| `light` | [vfx](#vfx) |  | A VFX on it for as long as it stands: where the game's lamps have their light. |
| `looks` | array of [containerLook](#containerlook) |  | What it looks like by what is in it, to every player: the first look whose conditions are met; when none is met, its own look. Only the picture changes. |
| `loot` | [loot](#loot) |  |  |
| `name` | string | yes | min length 1 |
| `onInteract` | [interactionRef](#interactionref) |  | What happens when a player uses it. |
| `placement` | [ref](#ref) or [placement](#placement) |  |  |
| `provides` | boolean |  | A recipe elsewhere can ask for it nearby (needsProps). It takes one of the game's 13 free places for crafting props, in every game that has the mod; a prop of code is there from the second start. Needs "clients": "mod". |
| `recipe` | [recipe](#recipe) |  | How the item that places it is made. |
| `slots` | integer |  | Inventory slots. Kiln rounds up to the next row of 8 (30 gives 32), with at least 8 and at most 128 slots. A change gives a warning. Default: the starter's. min -2147483648 max 2147483647 |
| `stockUpgrade` | object |  | What players pay in the storage window to make this one container their base's crafting stock. The piece stays what it is. Not on a container that is crafting stock from the start. Default: no such button. |
| `texts` | [textPlaces](#textplaces) |  |  |
| `tweak` | [tweak](#tweak) |  |  |
| `tweakPlaced` | [tweak](#tweak) |  | The same, set on the template it places (templates section paths). |
| `upgrade` | object |  | Players can use the storage window to upgrade this container to another one with at least as many slots. It keeps the items. A smaller target is omitted with a warning. Omit for no button. |
| `visual` | [visualRef](#visualref) |  | Its look: like (a game item that places something: model, collision and how it places), or model (item:<name>, or the GUID of a model your assets/assets.json serves). |
| `was` | [name](#name) |  |  |
| `windowTitle` | string |  | Opt-in title for the chest's screen, given as the container's name in place of "Storage Chest" (at most 48 characters and 64 UTF-8 bytes, no control characters other than tab); the block's own name is fine. Omitted or empty: no title, nothing renamed. Given on the server once per placed container (template and spot, kept in the world's data) and only to one without a name: player renames, Items.SetContainerName and a cleared name are never overwritten. max length 48 |

## containerLook

A model, and when it shows. Every condition written must be met; a look without one always fits, so it goes last.

| Key | Type | Required | Notes |
|---|---|---|---|
| `fullAtLeast` | number |  | At least this share of its slots holds something: 0.5 is half of them, 1 all. min 0 max 1 |
| `fullAtMost` | number |  | At most this share of its slots holds something: 0 is empty. min 0 max 1 |
| `holds` | [itemSelector](#itemselector) |  | It holds at least one of these items. |
| `model` | string | yes | A .glb or .gltf in the mod's folder, "item:<name>" for an item's model, "prop:<template name>" for a placed piece's, or a model's GUID. A model of your own needs "clients": "mod". min length 1 |

## cosmetic

A piece for a vanity slot, or a glider or a cloak that is only looked at: it shows over what is worn there, with no stats of its own and none taken away.

| Key | Type | Required | Notes |
|---|---|---|---|
| `description` | string |  |  |
| `dyes` | boolean |  | Takes the game's dyes, where its material has a tint mask: many of the game's do, and a material block with tintMask. Default false. |
| `itemClass` | [itemClass](#itemclass) |  |  |
| `look` | [wornLookRef](#wornlookref) | yes |  |
| `loot` | [loot](#loot) |  |  |
| `name` | string | yes | min length 1 |
| `recipe` | [recipe](#recipe) |  |  |
| `slot` | `"head"` \| `"upperBody"` \| `"arms"` \| `"lowerBody"` \| `"feet"` \| `"glider"` \| `"cloak"` | yes | Which vanity slot it goes in. cloak (since 1.0): Kiln's own slot for a cloak on the back, beside the chest piece, which every player gets while a mod with one is loaded. glider (since 1.0): Kiln's own slot for a glider that is only looked at, which every player gets while a mod with one is loaded; its look says like (another glider) or animated (a wing of your own). |
| `tweak` | [tweak](#tweak) |  |  |
| `was` | [name](#name) |  |  |

## creature

A creature: its body, animation, AI and behaviour.

| Key | Type | Required | Notes |
|---|---|---|---|
| `addComponents` | array of string |  | Components of the game's types the creature's own template gets, zeroed, when the creature it is made from has none; tweak gives their fields values. Only for a body of your own. |
| `ai` | [ref](#ref) or [ai](#ai) |  |  |
| `animation` | [ref](#ref) or [animation](#animation) |  |  |
| `behaviour` | [ref](#ref) or [behaviour](#behaviour) |  |  |
| `body` | [ref](#ref) or [body](#body) | yes |  |
| `drops` | [ref](#ref) or [lootTable](#loottable) |  | What it drops when it dies, besides what the game gives it: a lootTables block by name, or a table written here. Kiln rolls it where the death is reported. |
| `name` | string |  |  |
| `spawns` | array of [creatureSpawn](#creaturespawn) |  |  |
| `stats` | [creatureStats](#creaturestats) |  |  |
| `tweak` | [tweak](#tweak) |  |  |
| `visibilityRange` | number |  | Server-only horizontal replication visibility range in metres (0 or omitted: game default — 100 m normal, 200 m with farCulling, infinite with alwaysRelevant). Works with unmodified clients; values above 400 m warn once and run as asked. min 0 |
| `was` | string |  |  |

## creatureAttack

An attack: the state it plays, its reach, what its blow does.

| Key | Type | Required | Notes |
|---|---|---|---|
| `angle` | number |  | Whole cone aperture in degrees, more than 0 and at most 360. 360 hits all around; 359 leaves a one-degree gap behind. max 360 |
| `chance` | number |  | 0..1. min 0 max 1 |
| `cooldown` | number |  | Seconds. min 0 |
| `delivery` | [delivery](#delivery) |  |  |
| `hitAt` | number |  | Seconds into it, at least 0 and strictly less than length when supplied; kiln lint checks the relationship. A cooked clip can impose a shorter length at runtime. min 0 |
| `length` | number |  | Seconds. max 30 |
| `minRange` | number |  | Metres, at least 0 and strictly less than range (default range 2.5); kiln lint checks the relationship. min 0 |
| `name` | string |  | Pattern `^[A-Za-z0-9._-]+$`. |
| `onHit` | array of [effectRef](#effectref) |  | min items 1 |
| `plays` | string |  |  |
| `range` | number |  | Metres. max 200 |
| `sequence` | [guid](#guid) |  |  |
| `style` | array of string |  |  |

## creatureSpawn

| Key | Type | Required | Notes |
|---|---|---|---|
| `chance` | number |  | 0..1. min 0 max 1 |
| `dayOnly` | boolean |  |  |
| `nightOnly` | boolean |  |  |
| `replaces` | string | yes |  |

## creatureStats

| Key | Type | Required | Notes |
|---|---|---|---|
| `damage` | number |  | 1 as the game has it. min 0 max 100 |
| `experience` | number |  | 1 as the game has it. min 0 max 100 |
| `level` | integer |  | min 1 max 60 |
| `takes` | object |  | Damage it takes by kind: 1 as normal, 0 immune (known to work up to 10; more warns. The game itself stops at 100 for physical, cut, pierce and blunt). |

## damage

Damage per kind. On a spell the first one is its main hit: the tooltip's number, and the staff's power adds to it unless flat. Elsewhere exactly this number. Armour and the attacker's stats apply after it.

| Key | Type | Required | Notes |
|---|---|---|---|
| `blunt` | number |  | min 0 |
| `boss` | [maxHealthPart](#maxhealthpart) |  | 0.2.0-dev.33.23+: share and/or cap for a boss (the game's Boss component on the creature); what it leaves out is elite's, then the ordinary one. |
| `cut` | number |  | min 0 |
| `elite` | [maxHealthPart](#maxhealthpart) |  | 0.2.0-dev.33.23+: share and/or cap for an elite creature (the game marks it in the creature's name, as statuses' stunImmune: elite); what it leaves out is the ordinary one. A boss without its own takes these too. |
| `explosion` | integer |  | min 0 |
| `fire` | number |  | min 0 |
| `flat` | boolean |  | On a spell: exactly this number, with no share of the staff's power. |
| `ice` | number |  | min 0 |
| `lightning` | number |  | min 0 |
| `maxHealthCap` | number |  | 0.2.0-dev.33.23+: the most the share part of one hit adds, all kinds together (before resistances). Default: no cap. min 0 |
| `maxHealthShare` | [maxHealthShare](#maxhealthshare) |  | 0.2.0-dev.33.23+: also a share of the target's maximum health per kind (0.02 = 2%), read at every hit, so each tick of damage over time takes it from the current maximum. Added to this hit's own number of that kind: one typed hit through the target's resistances, the game's own damage number. Not on an item's damage. |
| `metal` | integer |  | min 0 |
| `pierce` | number |  | min 0 |
| `poison` | number |  | min 0 |
| `shroud` | number |  | min 0 |
| `stone` | integer |  | Damage to terrain, rocks and structures only: no health from creatures or players (deal blunt for an earth spell that hurts them). min 0 |
| `wood` | integer |  | min 0 |

## delivery

How it gets there: a flight, or one of the deliveries placed where the caster is.

Type: [projectile](#projectile) or object or object or object or object or object or object or object

## dialogue

A conversation in the game's own NPC menu: nodes of text and options, each with a condition and actions. An NPC block names it (talk). A conversation in chat (native: false) is quests/*.json's. Players need the mod (clients "mod").

| Key | Type | Required | Notes |
|---|---|---|---|
| `farewell` | array of `kiln-quests.schema.json text` |  | Replaces the NPC's farewell lines. |
| `greet` | boolean |  | The start node's text is a greeting. Default: yes on a clone, no on a game NPC (its own greetings stay). |
| `greetings` | array of object |  | More greetings, shown before the plain one while their condition holds. |
| `hint` | `"None"` \| `"Hint"` \| `"Attention"` \| `"MainQuest"` |  | The marker over the NPC's head on the greeting. |
| `nodes` | object | yes |  |
| `start` | string |  | The first node (default "start"). min length 1 |
| `transition` | array of `kiln-quests.schema.json text` |  | Replaces the line between topics. |

## dialogueNode

| Key | Type | Required | Notes |
|---|---|---|---|
| `do` | array of [questAction](#questaction) |  | Run when the node opens. |
| `goto` | string |  | A node without options: where "Continue" goes. min length 1 |
| `hint` | `"None"` \| `"Hint"` \| `"Attention"` \| `"MainQuest"` |  | The marker over the NPC's head on this node's greeting. |
| `options` | array of [dialogueOption](#dialogueoption) |  | Add new options at the end: positions and node names feed the lines' ids. |
| `speaker` | `kiln-quests.schema.json text` |  |  |
| `text` | `kiln-quests.schema.json text` |  |  |
| `voice` | string |  | A voice-over line the game's dialogue plays: a name in the mod's cooked audio, or a GUID. min length 1 |

## dialogueOption

| Key | Type | Required | Notes |
|---|---|---|---|
| `close` | boolean |  | Picking the topic ends the talk on the player's screen (as the player's own leave does); the reply shows as the NPC's speech bubble. The server runs do from the game's pick event, not delayed until the close or farewell; do must not rely on the talk screen being open or closed. Since 0.2.0-dev.32.3 on Kiln clients (capability npcspeech.close). |
| `do` | array of [questAction](#questaction) |  |  |
| `goto` | string |  | The next node: its text is the reply, and its options join the NPC's topics from then on. "end" or none: nothing more. min length 1 |
| `hint` | `"None"` \| `"Hint"` \| `"Attention"` \| `"MainQuest"` |  | The topic's marker. |
| `if` | [questCondition](#questcondition) |  | Shown only while this holds; checked again when chosen. |
| `once` | boolean |  | The topic goes away once heard. |
| `reply` | `kiln-quests.schema.json text` |  | What the NPC answers; default the target node's text. |
| `text` | `kiln-quests.schema.json text` | yes |  |
| `voice` | string |  | The reply's voice-over; default the target node's. min length 1 |

## door

A door. Starts from the game's wooden door; visual.like names another.

| Key | Type | Required | Notes |
|---|---|---|---|
| `comfort` | [ref](#ref) or [comfort](#comfort) |  |  |
| `description` | string |  |  |
| `light` | [vfx](#vfx) |  | A VFX on it for as long as it stands: where the game's lamps have their light. |
| `loot` | [loot](#loot) |  |  |
| `name` | string | yes | min length 1 |
| `onInteract` | [interactionRef](#interactionref) |  | What happens when a player uses it. |
| `opens` | `"both"` \| `"front"` \| `"back"` |  | Which way it swings. both: away from whoever uses it, as the game's wooden door. front or back: always that way, whichever side the player stands on. A client sight; the angle is in the animation. Default: the starter's. |
| `placement` | [ref](#ref) or [placement](#placement) |  |  |
| `provides` | boolean |  | A recipe elsewhere can ask for it nearby (needsProps). It takes one of the game's 13 free places for crafting props, in every game that has the mod; a prop of code is there from the second start. Needs "clients": "mod". |
| `recipe` | [recipe](#recipe) |  | How the item that places it is made. |
| `sides` | `"both"` \| `"front"` \| `"back"` |  | Which side a player can use it from (default both). A player on the other side is declined, as Kiln's other checks decline. Kiln's, on the server. |
| `texts` | [textPlaces](#textplaces) |  |  |
| `tweak` | [tweak](#tweak) |  |  |
| `tweakPlaced` | [tweak](#tweak) |  | The same, set on the template it places (templates section paths). |
| `visual` | [visualRef](#visualref) |  | Its look: like (a game item that places something: model, collision and how it places), or model (item:<name>, or the GUID of a model your assets/assets.json serves). |
| `was` | [name](#name) |  |  |

## dropPlace

A place in the game's drop tables: table or dropsLike, one of them.

| Key | Type | Required | Notes |
|---|---|---|---|
| `chance` | number |  | min 0 max 1 |
| `countMax` | integer |  | At least countMin; default 1 (checked by kiln lint). min 1 |
| `countMin` | integer |  | min 1 |
| `dropsLike` | [itemRef](#itemref) |  | Every table that drops this item, next to it. |
| `table` | string |  | A table's GUID or a glob over GUIDs. |
| `weight` | number |  | Where the table picks one of several. min 0 |

## effect

What happens. Parts run in this order: chance decides, area, spawns, vfx, sound, damage (with knockback and flinch), heal and restores, removes, applies, then.

| Key | Type | Required | Notes |
|---|---|---|---|
| `aimRange` | number |  | How far the caster's view reaches for at: aim and teleport to: aim, in metres (default 50). Since 0.2.0-dev.32.37. max 200 |
| `applies` | [applies](#applies) |  |  |
| `area` | [area](#area) |  |  |
| `at` | `"here"` \| `"aim"` |  | Where the effect's place is: where it happens (default), or the point the caster aims at (the camera's view to the first surface within aimRange, else the ground below; where it happens when there is none). It moves area, spawns, vfx, sound, dig and a teleport to: place. Since 0.2.0-dev.32.37. |
| `casts` | [ref](#ref) |  | An ability the target casts, as from code: its costs and cooldown apply. With on: caster, whoever wields, wears or cast. |
| `chance` | number |  | The whole effect happens this often. min 0 max 1 |
| `cleanses` | array of [buffTag](#bufftag) |  | Every debuff of these kinds taken off the target, a step later on the server (since 0.2.0-dev.32.37): poison, fire, frost, slow, bleed, shroud, stun, wet, or a mod's own tag. |
| `damage` | [damage](#damage) |  |  |
| `dig` | object |  | The ground at the effect's place is blasted out once, as a bomb's crater, owned by the caster (Kiln's zones and the game's terraform and base rights apply). Since 0.2.0-dev.32.37. |
| `flinch` | [flinch](#flinch) |  |  |
| `gives` | object |  | Items given to the target (with on: caster, the caster); what does not fit drops at their feet. Since 0.2.0-dev.32.37. |
| `heal` | integer |  | Health given to the target. min 1 |
| `knockback` | [knockback](#knockback) |  |  |
| `leech` | object |  | Shares of the damage the triggering hit actually dealt that the caster gets back (0.25: a quarter), as the game's leech perks: in an onHit or onKill of a weapon, armour, perk or talent (in a spell: kiln lint KL341; for a spell's own hits, the C# recipe "Leech from code" in docs/kiln/modding/blocks.md). Since 0.2.0-dev.32.37. |
| `on` | `"target"` \| `"caster"` |  | Who it is for: what the trigger gives it (default), or the caster, whoever wields the weapon or cast the spell. |
| `onFail` | [effects](#effects) |  | Effects that run when this one could not happen: its teleport was refused or did not move the target, its sighted dig was blocked, or at: aim (or a teleport to the aim) found no aim. On the server a step or a few later, on the teleport's target (else the caster), same caster: [{ "on": "caster", "restores": { "mana": 20 } }] gives the cost back. With onFail an effect at the aim that finds none does not happen where it is (a dig or a teleport to the place at the aim never does); [] just refuses. Since 0.2.0-dev.32.37. |
| `removes` | array of [statusRef](#statusref) |  | Statuses taken off the target: blocks by name, or the game's by their 0x id. |
| `restores` | object |  | Given back to the target. Less than 0 takes it away. A target without that attribute gets nothing. |
| `revives` | object |  | A downed player is revived, as when a friend has finished holding revive, with no hold (Players.Revive, a step or two later on the server): health is that share of their maximum. In an area or zone it reaches the downed ones in range (affects: friends for a friendly spell), who get the revive and nothing else; a living target gets the rest and no revive. Since 0.2.0-dev.33.23. |
| `run` | string |  | A mod's [ImpactNative] method, "<modid>.<Name>", called first when the effect happens, with its parameters bound by name (self, target, attacker, caster, position, attackMod, damage); when it returns false the rest of the effect, then included, does not happen. Its parameters come from that mod's impact/natives.json (kiln lint KL340). max length 90 Pattern `^[a-z0-9][a-z0-9._-]*\.[A-Za-z0-9_]+$`. |
| `screen` | [screenRef](#screenref) |  | A full-screen effect for the target, when it is a player, or for the players near the place. It needs seconds. |
| `sound` | string |  | A sound at the target or the place: a cue of this mod (needs clients: mod), "other-mod:name", or a cue's GUID. min length 1 |
| `spawns` | string |  | Spawned at the target or the place: a game template's name, or a template's GUID. min length 1 |
| `teleport` | object |  | The target (with on: caster, the caster) is moved by the game's own teleport after Kiln's checks (Blink), two or three steps later; what fails (in the way, no footing, not known now, the game's teleport gave up) runs the effect's onFail. Since 0.2.0-dev.32.37. |
| `then` | [effects](#effects) |  | More effects, on the same target. |
| `vfx` | [vfx](#vfx) |  |  |

## effectRef

Type: [ref](#ref) or [effect](#effect)

## effects

Type: array of [effectRef](#effectref)

## equipBonus

A gear bonus (EquipBonus): every config the game's equipment program reads, by its key.

Type: `"health"` \| `"stamina"` \| `"mana"` \| `"health-regen"` \| `"stamina-regen"` \| `"mana-regen"` \| `"melee-damage"` \| `"ranged-damage"` \| `"magic-damage"` \| `"crit-chance"` \| `"crit-damage"` \| `"frost-resist"` \| `"sprint-speed"` \| `"magical-armor"` \| `"physical-armor"` \| `"magical-blowthrough"` \| `"magical-armor-mod"` \| `"physical-blowthrough"` \| `"physical-armor-mod"` \| `"block"` \| `"constitution"` \| `"crit-chance-magic"` \| `"crit-chance-melee"` \| `"crit-chance-ranged"` \| `"crit-chance-vs-soaked"` \| `"crit-damage-vs-soaked"` \| `"damage-vs-ancients"` \| `"damage-vs-drak"` \| `"damage-vs-fell"` \| `"damage-vs-scavenger"` \| `"damage-vs-vukah"` \| `"damage-vs-wildlife"` \| `"damage-vs-flying"` \| `"damage-vs-magical"` \| `"damage-vs-melee"` \| `"damage-vs-ranged"` \| `"backstab-damage"` \| `"merciless-damage"` \| `"skillshot-damage"` \| `"sneak-damage"` \| `"resist-blunt"` \| `"resist-cut"` \| `"resist-fire"` \| `"resist-shroud"` \| `"resist-ice"` \| `"resist-lightning"` \| `"resist-magical"` \| `"resist-physical"` \| `"resist-pierce"` \| `"resist-poison"` \| `"dexterity"` \| `"endurance"` \| `"shroud-time"` \| `"healing"` \| `"health-regen-delay"` \| `"intelligence"` \| `"magic-fire-damage"` \| `"magic-shroud-damage"` \| `"magic-ice-damage"` \| `"magic-lightning-damage"` \| `"magic-blunt-damage"` \| `"magic-cut-damage"` \| `"magic-pierce-damage"` \| `"mana-regen-delay"` \| `"melee-fire-damage"` \| `"fire-damage"` \| `"melee-shroud-damage"` \| `"shroud-damage"` \| `"melee-ice-damage"` \| `"ice-damage"` \| `"melee-lightning-damage"` \| `"lightning-damage"` \| `"melee-blunt-damage"` \| `"blunt-damage"` \| `"melee-cut-damage"` \| `"cut-damage"` \| `"melee-pierce-damage"` \| `"pierce-damage"` \| `"sneak-speed"` \| `"swim-sprint-speed"` \| `"max-oxygen"` \| `"parry-base"` \| `"draw-time"` \| `"arrow-fire-time"` \| `"ranged-fire-damage"` \| `"ranged-shroud-damage"` \| `"ranged-ice-damage"` \| `"ranged-lightning-damage"` \| `"ranged-blunt-damage"` \| `"ranged-cut-damage"` \| `"ranged-pierce-damage"` \| `"rested-min-duration"` \| `"revive-time"` \| `"revive-healing"` \| `"spirit"` \| `"stagger-magic"` \| `"stagger-melee"` \| `"stagger-ranged"` \| `"stamina-use-climb"` \| `"stamina-use-glide"` \| `"stamina-use-sprint"` \| `"stamina-use-swim-sprint"` \| `"stamina-regen-delay"` \| `"strength"` \| `"metal-mining"` \| `"stone-mining"` \| `"wood-chopping"` \| `"bow-damage"` \| `"dagger-damage"` \| `"greatsword-damage"` \| `"one-handed-damage"` \| `"staff-damage"` \| `"throwing-damage"` \| `"two-handed-damage"` \| `"unarmed-damage"` \| `"wand-damage"` \| `"wet-time-reduction"`

## eternalMul

| Key | Type | Required | Notes |
|---|---|---|---|
| `mul` | number | yes | The spell's value times this. |

## eternalSpell

The spell's eternal twin, <name>-eternal: never used up, an item of its own (rolled attributes, upgrades and perks stay with it), one level and the numbers given here; it casts what the spell casts, with its overrides (damage, cast, delivery and extra effects; a changed delivery is one of its own).

| Key | Type | Required | Notes |
|---|---|---|---|
| `bonus` | object |  | Default: the spell's. |
| `cast` | object |  | Its cast's numbers, each its own or the spell's times a factor. Since 0.2.0-dev.32.37. |
| `damage` | [damage](#damage) or number or [eternalMul](#eternalmul) |  | Its own main damage at its own level ({ "fire": 60 }); the spell's main damage at another amount (a number: the same kinds and shares); or the spell's damage times a factor ({ "mul": 1.5 }): every hit of its delivery, the main one included (statuses it applies keep their own numbers). Default: the spell's. |
| `delivery` | object |  | The numbers of its delivery by the spell's delivery's field name (radius, seconds, tickEvery, speed, range, count, pierce, spread, jumps, ...), a nested block's by its path (moves.speed, homing.turnSpeed, style.scale), each its own or the spell's times a factor. The twin gets a delivery of its own. Since 0.2.0-dev.32.37. |
| `description` | string |  |  |
| `level` | integer |  | Its one level. Default: the spell's. min 1 max 55 |
| `like` | string |  | The game's eternal spell it starts from (an Ammo_..._Eternal item). Required when the spell keeps its game spell's cast or delivery. Default: Ammo_T7_Spell_Fire_Ball_lvl45_Eternal. min length 1 |
| `manaCost` | integer |  | Default: the spell's (or cast.manaCost; give one of the two). min 0 |
| `name` | string |  | Default: Eternal and the spell's name. min length 1 |
| `onCast` | [effects](#effects) |  | More effects on the caster as it leaves the staff, after the spell's onCast. Since 0.2.0-dev.32.37. |
| `onHit` | [effects](#effects) |  | More effects on each one its delivery reaches, after the spell's: a projectile's onHit, or the effects of a self, around, cone, beam, zone or chain. Since 0.2.0-dev.32.37. |
| `onImpact` | [effects](#effects) |  | More effects where its projectile stops, after the spell's onImpact. A projectile only. Since 0.2.0-dev.32.37. |
| `onStart` | [effects](#effects) |  | More effects at its zone's first hit, after the spell's onStart. A zone only. Since 0.2.0-dev.32.37. |
| `perks` | [perks](#perks) |  | Default: the starter's. |
| `rarity` | [rarity](#rarity) |  | Default legendary, as the game's eternals; a lower one leaves rarity upgrades for players to make. |
| `recipe` | object |  | Default: 20 of the spell at its recipe's station (none when the spell has no recipe). In needs and extra the spell's own block name is the spell's item. |
| `texts` | [texts](#texts) |  | Its name and description per language (fr, de, pt-BR, ...), shown in each player's game language. A language without its own name shows name (English); with no description of its own, a language without its own description shows the spell's in that language. Since 0.2.0-dev.33.23. |

## eternalValue

A number of the eternal twin's own, or { "mul": factor }: the spell's times a factor.

Type: number or [eternalMul](#eternalmul)

## fitName

Type: `"hat"` \| `"hood"` \| `"noArmor"` \| `"shield"` \| `"tight"` \| `"armsTight01"` \| `"legsBeltTight"` \| `"legsFeetTight"` \| `"legsFeetTight01"` \| `"jaw01"` \| `"jaw02"` \| `"jaw03"` \| `"jaw04"` \| `"jaw05"` \| `"jaw06"` \| `"jaw07"` \| `"jaw08"` \| `"jaw09"` \| `"jaw10"` \| `"jaw11"` \| `"jaw12"` \| `"jaw13"` \| `"jaw14"` \| `"jaw15"` \| `"jaw16"`

## fits

What a look makes the rest of the character do: "hood" gives hair its hood cut. A head says its jaw with it ("jaw02"), so that the beard and hair fit. A name, or a list of names.

Type: [fitName](#fitname) or array of [fitName](#fitname)

## flinch

How the target flinches. longStun (0.2.0-dev.32.37+) is the game's stun of a creature; with no damage it stuns and hurts nothing.

Type: `"none"` \| `"veryLight"` \| `"light"` \| `"medium"` \| `"heavy"` \| `"boss"` \| `"longStun"` \| `"trapStun"` \| `"throwIntoAir"`

## gameFurniture

Pieces of furniture the game already has, and what they can do (GameFurnitureBlock). A piece has one prompt, so holds goes with neither sits nor onInteract. A piece with a prompt of the game's own (a chair, a bed, a workbench, a chest) keeps it and is left as it is. Of two blocks that name the same piece, the later one counts.

| Key | Type | Required | Notes |
|---|---|---|---|
| `holds` | object |  | The pieces hold items, as a chest does. In the world's save a filled piece is one of the game's own storage boxes: without the mod or without Kiln players find that box with everything in it, with the mod it is the piece again. |
| `onInteract` | [interactionRef](#interactionref) |  | The pieces' prompt and what a use does. Not here: toggle, and requires' uses, which the game reads from a piece's template only. |
| `pieces` | array of string | yes | The pieces, by the item that places them: game items, "other-mod:name", or a pattern with * over the game's item names ("Prop_Decoration_T1_Cabinet_*"). min items 1 max items 1024 |
| `sits` | [spot](#spot) |  | The pieces can be sat on: where the player sits, in the piece's own axes, and which way they face. One player at a time. |

## guid

Type: string

## guide

A tutorial-style or lore-style journal guide in the game's native journal (since 1.0). Players need the mod (clients "mod").

| Key | Type | Required | Notes |
|---|---|---|---|
| `category` | [guideCategory](#guidecategory) |  |  |
| `kind` | `"tutorial"` \| `"lore"` |  |  |
| `knowledge` | string |  | min length 1 |
| `pages` | array of [guidePage](#guidepage) | yes | min items 1 |
| `priority` | integer |  | min 0 |
| `scope` | `"player"` \| `"world"` |  |  |
| `title` | `kiln-quests.schema.json text` | yes |  |
| `unlock` | `"start"` \| `"code"` \| `"knowledge"` |  |  |

## guideCategory

Lore category for a lore guide: a string id ("0x...", a GUID, a local custom category id, or "mod:id") or a custom category object {"id", "title", ...}. An object without a title names a category, like the string.

Type: string or object

## guidePage

| Key | Type | Required | Notes |
|---|---|---|---|
| `id` | `kiln-quests.schema.json id` | yes |  |
| `itemIcon` | string |  | Optional item thumbnail in the Document Reader's item box (an item block of this mod by name, another's as "mod:name", a "0x..." item id, or a GUID; not a game item's name). min length 1 |
| `knowledge` | string |  | min length 1 |
| `text` | `kiln-quests.schema.json text` | yes |  |
| `title` | `kiln-quests.schema.json text` |  |  |
| `unlock` | `"inherit"` \| `"start"` \| `"code"` \| `"knowledge"` |  |  |
| `voice` | string |  | min length 1 |

## hair

A hair style: a worn look on the head. A morph target named Female is its shape on a female head; Hat and Hood the cut under a hat or a hood.

| Key | Type | Required | Notes |
|---|---|---|---|
| `colors` | array of [lookRef](#lookref) |  | The colours pickers offer with it: colour blocks (hair; beards: hair or beard) or the game's hair colours. Default: every colour (experimental KILNX037). |
| `description` | string |  |  |
| `look` | [wornLookRef](#wornlookref) | yes |  |
| `name` | string | yes | min length 1 |
| `preview` | [iconPng](#iconpng) |  | Its picture for Kiln's pickers: a PNG in the mod's folder (experimental KILNX037). |
| `tweak` | [tweak](#tweak) |  |  |
| `unlock` | [lookUnlock](#lookunlock) |  |  |
| `was` | [name](#name) |  |  |

## hits

A list of effects, a block of onHits or an effect by name, or an onHit inline.

Type: [ref](#ref) or [effects](#effects) or [onHit](#onhit)

## hudLine

A line of text on the game's screen. It shows while its condition holds and updates at its own pace; hidden, it costs nothing. Drawn by each player's game, so the mod needs "clients": "mod".

| Key | Type | Required | Notes |
|---|---|---|---|
| `anchor` | `"topLeft"` \| `"topCenter"` \| `"topRight"` \| `"middleLeft"` \| `"center"` \| `"middleRight"` \| `"bottomLeft"` \| `"bottomCenter"` \| `"bottomRight"` |  | Default topLeft. |
| `color` | [uiColor](#uicolor) |  | Default white. |
| `comment` | string |  |  |
| `refresh` | number |  | Seconds between updates. Default 1. min 0.1 max 3600 |
| `text` | [uiText](#uitext) | yes | The text, with {game.fps:0} and {config.clock.scale:0.00} for values; {{ and }} are braces. |
| `when` | [uiWhen](#uiwhen) |  |  |

## iconPng

A PNG icon in the mod's folder. Use a relative path with no '..'. A folder mod can link that file from elsewhere. A missing or refused optional PNG leaves the block defined with its base icon and an error. A file that must exist.

Type: string

## identity

A fixed GUID (and so game id) in place of the one Kiln derives, for an item or recipe another loader made: one of legacy and legacyId (since 0.2.0-dev.30.5).

| Key | Type | Required | Notes |
|---|---|---|---|
| `legacy` | string |  | The GUID the other loader gave it; the game id is FNV-1a of it. |
| `legacyId` | integer or string |  | Only the game id, when the GUID is not known. |

## interaction

What happens when a player uses a placed thing. A field left out is what its starter does. verb, plays, toggle and the game's lock in requires are the game's own; effects and requires' when, unless are Kiln's, on the server.

| Key | Type | Required | Notes |
|---|---|---|---|
| `effects` | [effects](#effects) |  | What happens to the player once the game has accepted the use. |
| `onRefused` | [effects](#effects) |  | What happens to the player when requires' when or unless refuses them. |
| `plays` | `"sit"` \| `"sleep"` \| `"toggle"` \| `"chest"` \| `"inventory"` \| `"read"` \| `"talk"` \| `"drink"` or [guid](#guid) |  | What the player plays: one of the game's interaction sequences, or a sequence's GUID. |
| `prompt` | string |  | A prompt of your own instead of verb: the same text in every language. min length 1 |
| `requires` | [requires](#requires) |  |  |
| `toggle` | object |  | Two states, and each use flips it, as a door's: the guest's sequence flips it. A prompt left out is its starter's. |
| `upgrade` | [upgradeAction](#upgradeaction) |  | The use raises an item's rarity by one step of a rarity upgrade (rarityUpgrades), on the server once the game has accepted it: the item in the player's hand, or the one they pick in a window on a Kiln player's game. Without plays the player plays the hand on it (toggle), which replaces what the starter's own use did. |
| `verb` | `"open"` \| `"close"` \| `"use"` \| `"activate"` \| `"deactivate"` \| `"flip"` \| `"read"` \| `"sit"` \| `"sleep"` \| `"search"` \| `"inspect"` \| `"talk"` \| `"craft"` \| `"collect"` \| `"harvest"` \| `"drink"` |  | The prompt's word: one of the game's, so every language has it. |
| `write` | string |  | The use opens the text window with the text of this place (a name in the block's texts; one without a name is "text"). Not with toggle or upgrade. Since 1.0. min length 1 Pattern `\S`. |

## interactionRef

An interaction: inline, or a block of interactions by name.

Type: [ref](#ref) or [interaction](#interaction)

## item

Its kind follows from what you fill in: tool, ammo, feeds, heals or onUse, else a material. A water container (watering-can, water-pouch) is named by kind.

| Key | Type | Required | Notes |
|---|---|---|---|
| `ammo` | [ammo](#ammo) |  |  |
| `canEat` | object |  | When it can be used. Refused, the item stays and gives nothing. |
| `comfort` | integer |  | The comfort a placed one gives. min 0 |
| `description` | string |  |  |
| `feeds` | [statusRef](#statusref) |  | The status eating it gives, in the game's food slots. |
| `flow` | number |  | How fast a water container fills and pours (at a lake, a well or a barrel, onto crops and soil), as a multiple of the game's own: what one step moves, 32 for the can, 16 for the pouch, about 20 steps a second. The game has no rate for filling alone. Default: 1. min 0.25 max 8 |
| `fuel` | number |  | Seconds it burns in a fire. |
| `heals` | integer |  | Health using it gives at once; the tooltip's number. |
| `holds` | integer |  | A water container's capacity, in charges: the game's watering can holds 100, its pouch 20 sips. At most 1023 (players' games are sent the water as charges x 64 in 16 bits) unless largeHolds. Default: the kind's own. min 1 max 65535 |
| `identity` | [identity](#identity) |  |  |
| `kind` | `"material"` \| `"consumable"` \| `"food"` \| `"ammo"` \| `"tool"` \| `"watering-can"` \| `"water-pouch"` |  | watering-can and water-pouch: the game's water containers; holds and flow are theirs. |
| `largeHolds` | boolean |  | Lets holds go past 1023, up to 65535: every player's game shows the container full until it is down to 1023 unless a mod sends the true value (a replicated extension). Default: false. |
| `level` | [level](#level) |  |  |
| `loot` | [loot](#loot) |  |  |
| `name` | string | yes | min length 1 |
| `onEat` | [effects](#effects) |  | On whoever used it, once the item has really gone. |
| `onUse` | [effects](#effects) |  | What using it does, to whoever uses it. |
| `rarity` | [rarity](#rarity) |  |  |
| `recipe` | [recipe](#recipe) |  |  |
| `source` | string |  | Where to get it, in the tooltip. Not given: nothing. |
| `stack` | integer |  | How many fit in a stack. Default: the kind's own. A tool does not stack. min 1 max 65535 |
| `texts` | object |  | Texts per language (en, de, pt-BR, ...). |
| `tool` | [tool](#tool) |  |  |
| `tweak` | [tweak](#tweak) |  |  |
| `vanillaLook` | string |  | The game item players without this mod see in its place (a vanilla client, a Kiln client without the mod's content): a game item of the same kind, by debug name. Default: none (an empty slot). |
| `visual` | [visualRef](#visualref) |  |  |
| `was` | [name](#name) |  |  |

## itemClass

The class the item is for. It changes no number and stops nobody from using it. Not given: the class of the game item this one is made from.

Type: `"none"` \| `"warrior"` \| `"mage"` \| `"ranger"`

## itemRef

An item: a game item (Material_T1_Twigs), an item of this mod by its block name, or "other-mod:name". min length 1

Type: string

## itemSelector

Which items: an id or a glob ("game:weapon_*"; a name without a mod in front is one of the game's), an object as a registry edit's select, or a list of them (any member counts).

Type: [itemSelectorPart](#itemselectorpart) or array of [itemSelectorPart](#itemselectorpart)

## itemSelectorPart

Type: string or object

## keyBinding

A key that runs an action. The player can rebind it in the Kiln menu's Keys tab; the choice is kept in keybinds.json under <mod>:<name>. Bound on each player's game, so the mod needs "clients": "mod".

| Key | Type | Required | Notes |
|---|---|---|---|
| `additionalKeys` | object |  | Other defaults by stable slot ID. Use the opposite primary or a named slot such as keyboard.num or controller.alt. |
| `category` | string |  | The group in the Keys tab. Default: the mod's name. min length 1 |
| `comment` | string |  |  |
| `context` | [uiKeyContext](#uikeycontext) |  | Fire only while a value is this one: { "of": "game.screen", "is": "Map" }. Left out: everywhere. Since 1.0. |
| `contextLabel` | [uiText](#uitext) |  | When the key works, in a few words ("While gliding", "World map"): the Keys page shows it beside the description and where another action shares the key, and its search finds it. Text for the player only: it changes nothing about when the key fires (context does). Since 1.0. |
| `description` | [uiText](#uitext) |  | What the Keys tab says. Default: the block's name. Plain or per language; since 1.0 it follows a change of the game's language. |
| `does` | [uiAction](#uiaction) | yes |  |
| `help` | [uiText](#uitext) |  | Optional help text shown in the Keys page's Binding Inspector while this binding is selected. |
| `key` | string | yes | The default key: F8, Ctrl+K, Shift+Alt+F2, Numpad5, or None to bind it only once the player chooses. min length 1 |
| `onGameScreens` | boolean |  | A key that types something (a letter, a digit) fires in play only; true fires on every game screen too, chat included. |
| `was` | [name](#name) |  |  |
| `whileCapturing` | boolean |  | Also fire while the Kiln menu is open. |

## knockback

How far the hit pushes the target.

Type: `"none"` \| `"small"` \| `"normal"` \| `"big"` \| `"veryBig"` \| `"verySmall"` \| `"pullSmall"` \| `"pullNormal"`

## knowledge

The game's tracking of one of the mod's items or recipes. One of of and identity.

| Key | Type | Required | Notes |
|---|---|---|---|
| `identity` | [identity](#identity) |  | The tracked item's or recipe's identity, in place of of. |
| `of` | string |  | An item block of this mod (pickup: the item; craft: its own recipe), or a recipe block (craft). The recipe says trackCrafted. min length 1 |
| `scope` | `"player"` \| `"world"` \| `"both"` |  | Whose knowledge. Default: both for an item, player for a recipe (always player). |
| `trigger` | `"pickup"` \| `"craft"` | yes | pickup: an item found (the world's and each player's knowledge); craft: a recipe crafted once (each player's). |

## languageKey

A language a text is for: the game's language keys (fr, de, pt-BR, zh-CN, ...), their primary language (pt for pt-BR), or * for every language.

Type: string

## level

The tooltip's level; a made item has exactly this. min 1 max 55

Type: integer

## lookColor

A colour, "#rrggbb".

Type: string

## lookRef

A look: one of the game's ("Preset 07", "Hair Colour 12", "Pony Bun", "VC_Hair_04_01_pixie"), or a block of this mod by name, or "other-mod:name". min length 1 Pattern `\S`.

Type: string

## lookUnlock

Who may pick it in the barber and Kiln's pickers: always (anyone, the default), mods (only a mod gives it: a barber pick of it is put back), or knowledge:<name> (when that knowledge holds for the player). Mods always may.

Type: string

## loot

Where it can be found, besides being made.

| Key | Type | Required | Notes |
|---|---|---|---|
| `like` | [itemRef](#itemref) |  | It is rolled in chests and world pickups where this item is, with its chances. |
| `rolled` | boolean |  | Gear only: a roll gives it a level and rarity of its own. The opposite of the crafted-item rule, so it refuses a recipe (KL406). |
| `stackMax` | integer |  | At least 1 and at least stackMin when both are supplied (checked by kiln lint). min 1 |
| `stackMin` | integer |  | min 1 |
| `tables` | array of [dropPlace](#dropplace) |  | The game's own drop tables it goes into: what enemies and fixed chests hold. A table of your own is a lootTables block. |

## lootEntry

One stack a table can give.

| Key | Type | Required | Notes |
|---|---|---|---|
| `chance` | number |  | How often it gives anything when it comes up (default 1). With pick "one", after it was picked. min 0 max 1 |
| `countMax` | integer |  | How many, at most. Left out: the same as countMin. min 1 max 65535 |
| `countMin` | integer |  | How many, at least (default 1). min 1 max 65535 |
| `item` | [itemRef](#itemref) | yes |  |
| `weight` | number |  | With pick "one": how likely it is the one picked, among the table's (default 1). min 0 |

## lootTable

A table of what drops. Kiln rolls it on the server, apart from the game's own loot: it needs no clients of its own.

| Key | Type | Required | Notes |
|---|---|---|---|
| `entries` | array of [lootEntry](#lootentry) | yes | What can come up. min items 1 |
| `pick` | `"each"` \| `"one"` |  | What one roll does: "each" (the default) tries every entry's chance; "one" picks one entry by weight, then its chance. |
| `rolls` | integer |  | How many times the table rolls (default 1). What comes up is added together per item. min 1 max 64 |

## materialTweak

Changes a game material in place: what it takes to dig it, its pictures, or both.

| Key | Type | Required | Notes |
|---|---|---|---|
| `comment` | string |  |  |
| `material` | string | yes | The game material: a GameMaterials name, Cell<id>, or the material's GUID. |
| `strength` | [strengthRef](#strengthref) |  |  |
| `surface` | [buildingSurfaceRef](#buildingsurfaceref) |  | New pictures: a layer written here replaces the game's, the rest stays. Asks nothing of other players. |

## maxHealthPart

The max-health share for elites or bosses.

| Key | Type | Required | Notes |
|---|---|---|---|
| `maxHealthCap` | number |  | min 0 |
| `maxHealthShare` | [maxHealthShare](#maxhealthshare) |  |  |

## maxHealthShare

A share of the target's maximum health per damage kind: 0.02 is 2%.

| Key | Type | Required | Notes |
|---|---|---|---|
| `blunt` | number |  | min 0 |
| `cut` | number |  | min 0 |
| `fire` | number |  | min 0 |
| `ice` | number |  | min 0 |
| `lightning` | number |  | min 0 |
| `pierce` | number |  | min 0 |
| `poison` | number |  | min 0 |
| `shroud` | number |  | min 0 |

## menu

The crafting menu a station opens: an existing station's, which lists the station's recipes among its own; or, with tabs, a menu a station with a workshop of its own lays out itself.

| Key | Type | Required | Notes |
|---|---|---|---|
| `like` | `"workbench"` \| `"carpenter"` \| `"kitchen"` \| `"forge"` \| `"oven"` \| `"alchemy"` \| `"drying-rack"` \| `"charcoal-kiln"` \| `"kiln"` \| `"smelter"` \| `"fireplace"` \| `"grinder"` \| `"tannery"` \| `"table-saw"` \| `"loom"` |  | Default: the station's kind (or, on a villager, workshop or the body's workshop). With tabs: the menu whose tabs lend theirs their icons. Not together with workshop. |
| `tabs` | array of [stationMenuTab](#stationmenutab) |  | The menu in tabs of its own (since 0.2.0-dev.31; capability stationmenus.store). Only for a station with a workshop of its own: the game's stations keep the game's tabs. Recipes are named by their menuKey; one that no tab lists is still made, but not shown. max items 15 |
| `workshop` | string |  | A game workshop's 0x id (including NPC workshops such as Fisher 0xc4acc104) whose menu tabs and icons this workshop borrows. Not together with like. Since 1.0. Pattern `^0[xX][0-9a-fA-F]{1,8}$`. |

## menuKey

A key in a station's menu: letters, digits, '.', '_' and '-', at most 64, no colon. Pattern `^[A-Za-z0-9._-]{1,64}$`.

Type: string

## modelChain

A chain of 2 to 8 joints the game swings (Kiln.Blocks ModelChainBlock).

| Key | Type | Required | Notes |
|---|---|---|---|
| `angleLimit` | number |  | Degrees a joint may bend away from its rest, the same at every joint. Not given: no limit. Since 0.2.0-dev.33.34, not yet seen in a real game. min 0 max 180 |
| `bendStiffness` | number |  | Known to work in [0, 1000000]; values outside warn. Default `5`. |
| `colliders` | array of [chainSphere](#chainsphere) |  | Spheres the chain does not pass through, in bind pose (metres, glTF axes). Up to 4 work; above that the game uses none of them (the cook warns). Since 0.2.0-dev.33.28. |
| `damping` | number |  | Known to work in [0, 0.99]; values outside warn. Default `0.01`. |
| `gravityScale` | number |  | How much of the game's gravity pulls the chain (the game keeps hundredths). Since 0.2.0-dev.33.34, not yet seen in a real game. Default `1`. min 0 max 2.55 |
| `inertia` | number |  | How much of the body's own motion the joints take over. Since 0.2.0-dev.33.34, not yet seen in a real game. Default `0.2`. min 0 max 2 |
| `particleMassKg` | number |  | One moving joint's mass. Known to work in [0.001, 100] kg; values outside warn. Default `1`. |
| `particleRadius` | number |  | Metres, stored in u16 millimetres (known to work in [0, 1] m; larger values up to 65.535 m warn). Default `0`. min 0 max 65.535 |
| `reach` | number or array of number |  | Metres a joint may move from where the animated pose has it: one number, or one per joint after the root (the last stands for those after it). Not given: 1, 2, 3, 3, 3, 3, 3. Since 0.2.0-dev.33.34, not yet seen in a real game. |
| `rootJoint` | string | yes | The first joint that swings; its parent stays animated. min length 1 |
| `stiffness` | number |  | Known to work in [1, 1000000]; values outside warn. Default `10000`. |
| `tipJoint` | string | yes | The last joint, below the root along one branch. min length 1 |
| `wind` | number |  | How much of the game's breeze moves the chain while the body stands: 0 for none, 1 about as the game's cloth is meant to look beside it, more for lighter hair and ribbons. Tried in numbers up to 10; stronger ones warn. Since 0.2.0-dev.33.42 (mod API 0.2.82). Default `0`. min 0 |

## modelCloth

One glTF primitive simulated as cloth (Kiln.Blocks ModelClothBlock).

| Key | Type | Required | Notes |
|---|---|---|---|
| `colliders` | array of [clothCollider](#clothcollider) |  | What it does not pass through, in bind pose (metres, glTF axes). All cloth of a model: up to 32 spheres work, a capsule counting two; above that the game uses none of them (the cook warns). |
| `damping` | number |  | Known to work in [0, 0.99]; values outside warn. Default `0.4`. |
| `gravity` | number |  | m/s², downwards. Known to work in [0, 50]; values outside warn. Default `9.81`. |
| `massKg` | number |  | The whole cloth's mass. Known to work in [0.001, 100] kg; values outside warn. Default `1`. |
| `mesh` | integer | yes | The glTF mesh, by its index in the file. min 0 |
| `particleIds` | array \| null |  | One id per POSITION element; equal ids weld seam copies (within 1e-6 m, same skin). Absent: every vertex its own particle. min items 1 max items 65535 |
| `pin` | array of number | yes | One value per particle: 1 held on the model, 0 hangs. Every connected piece needs a 1. min items 1 max items 65535 |
| `primitive` | integer | yes | The primitive of that mesh, by its index. min 0 |
| `stiffness` | number |  | Known to work in (0, 1]; values outside warn. Default `0.8`. |

## move

One move. At least one field: a move with none changes nothing.

| Key | Type | Required | Notes |
|---|---|---|---|
| `animation` | [moveAnimation](#moveanimation) |  |  |
| `followUps` | array of [moveFollowUp](#movefollowup) |  | Where the motion's follow-up windows lead, when not where the class has them. A weapon with any applies all its moves at once or none (Blocks.MovesStatus). Needs blocks.move_followups. max items 64 |
| `hitAt` | number |  | Seconds into the move its blow lands: more than 0 and strictly less than length when supplied (checked by kiln lint). |
| `length` | number |  | Seconds the whole move lasts. |
| `like` | string |  | The game sequence it starts from: a sub-sequence name or a sequence GUID. Default: the class's in this slot. min length 1 |

## moveAnimation

The state it plays: a state of this mod by name, a game state ("State" or "Machine/State"), its GUID or its 0x id; or a list, one per state event of the motion (null keeps one).

Type: string or array of string or null

## moveChain

Type: [move](#move) or array of [move](#move)

## moveFollowUp

One route: the windows of this move that wait for trigger lead to another move of the same weapon. Only windows the motion has, with a follow-up of their own. Two routes that select the same window are refused, also when they say the same.

| Key | Type | Required | Notes |
|---|---|---|---|
| `link` | integer |  | Which link of that slot's chain, from 1. Default 1. min 1 max 16 |
| `occurrence` | integer \| null |  | Which of the trigger's windows in that sub-sequence, from 0 by time. Default: all. min 0 |
| `subSequence` | integer |  | Which sub-sequence of the motion, from 0. Default 0. min 0 |
| `to` | `"primary"` \| `"heavy"` \| `"heavyAir"` \| `"dodgeAttack"` \| `"jumpAttack"` \| `"plungeAttack"` \| `"block"` \| `"parry"` \| `"special"` \| `"execution"` \| `"sneakAttack"` | yes | The slot of this weapon the windows lead to; the weapon's moves must name it. |
| `trigger` | `"primary"` \| `"heavy"` \| `"block"` \| `"parried"` | yes | The input the windows wait for; parried is the outcome of a block that parried a blow. |

## name

The block's name. Ids come from your mod id and this: keep it. A rename says "was". Pattern `^[A-Za-z0-9_.-]+$`.

Type: string

## needsCombat

a villager without a combat body has no enemy brain: add "combat", or leave this out

## npc

A friendly NPC on a game NPC's body: talk, wares, a place in the roster.

| Key | Type | Required | Notes |
|---|---|---|---|
| `ai` | [ref](#ref) or [ai](#ai) |  | How he behaves. Every villager takes faction, moves, roam.fromHome, the features Move, Roaming and Interact, and tune for a component he has. The rest needs combat: it tunes his enemy brain. A fight order takes precedence over settings it controls, and faction and target selection apply only while he fights. |
| `animation` | [ref](#ref) or [animation](#animation) |  | Only with an authored roster body (body.model of this mod): its cooked clips and graph. A game NPC body refuses it. |
| `behaviour` | [ref](#ref) or [behaviour](#behaviour) |  | Decides for him. Without combat: a brain drives him whenever no talk, command, follow or other order wants him; not together with routine. With combat: a brain or an attack picker while he fights, and attacks, rules and phases of his own after his fight style's moves. The compiler rejects template: his style's moves are what he starts from. |
| `body` | [ref](#ref) or [body](#body) | yes |  |
| `combat` | object |  | Give only this villager clone a combat body at startup. Use a game villager on the player's skeleton and enable boot for both sides. The villager waits for an order. |
| `motions` | [ref](#ref) or [npcMotions](#npcmotions) |  | Motion-role bindings for an authored Fisher/Villager body: this mod's npcMotions block by name, or inline bindings. |
| `name` | string | yes | min length 1 |
| `names` | object |  |  |
| `place` | object |  |  |
| `roster` | object |  |  |
| `routine` | [ref](#ref) or [routine](#routine) |  | Its day plan: a routines block of this mod by name, or a plan written here (it becomes the block <this block's name>.routine). Only the server follows it. |
| `talk` | string |  | A dialogue block or quests/*.json dialogue of this mod. Another mod's dialogue is not supported by the startup build. |
| `vendor` | object |  |  |
| `was` | string |  |  |

## npcMotions

The v1 roster motion vector: bind required roles to cooked graph states, and bind optional roles or provide optionalFallback. Interaction uses Kiln's chassis key when omitted or null; no game GUID is needed. This part alone requests no client content.

| Key | Type | Required | Notes |
|---|---|---|---|
| `bindings` | array of object |  | Unique role/variant pairs. Sit, sleep, inspect, jump and door are required; omitted optional roles need optionalFallback. |
| `optionalFallback` | string |  | Explicit GUID-bearing graph state for omitted optional motions. Fallbacks are clamped and non-looping; required roles never fall back. min length 1 |

## onHit

What an item does to what its wearer hits.

| Key | Type | Required | Notes |
|---|---|---|---|
| `effects` | [effects](#effects) | yes |  |
| `targets` | `"all"` \| `"creatures"` \| `"objects"` |  | Which targets count: all (default: creatures, players and objects), creatures (creatures and players only, via Movement), or objects (objects without Movement). Since 1.0. |
| `vfx` | [vfx](#vfx) |  | A VFX where each hit lands. |

## perceptionOffset

Metres along the world's axes (y up), added to the entity's position. Default 0, 1.5, 0 (tested -32 to 32 m; values outside warn).

| Key | Type | Required | Notes |
|---|---|---|---|
| `x` | number |  |  |
| `y` | number |  |  |
| `z` | number |  |  |

## perk

An enhancement on an item, in its perks: it runs while the item is worn or in hand, once a player has unlocked that enhancement. A weapon's onHit is the same with no unlock.

| Key | Type | Required | Notes |
|---|---|---|---|
| `description` | string |  |  |
| `icon` | string |  | A game perk, whose icon it takes, or a PNG in the mod's folder (square, 256x256 as the game's; then clients "mod"). min length 1 |
| `modifies` | [modifies](#status) |  |  |
| `name` | string | yes | min length 1 |
| `onHit` | [hits](#hits) |  | What every hit they land does to what was hit. |
| `onHitTaken` | [hits](#hits) |  | What every hit they take does to whoever dealt it. |
| `onKill` | [hits](#hits) |  | What a hit that kills does to what it killed. |
| `texts` | [texts](#texts) |  | Its name and description per language (fr, de, pt-BR, ...), shown in its tooltip in each player's game language; a language without a text shows name and description (English). A description in a language needs description (or the stats it changes) too. Since 0.2.0-dev.33.23. |
| `tweak` | [tweak](#tweak) |  |  |
| `value` | string |  | The number the tooltip shows in front of the name: "5%", "12", "2.5", "8s". Default: no number (since 0.2.0-dev.32.37 Kiln guesses none from modifies or a chance; kiln lint KL342). Pattern `^\s*-?[0-9]+(\.[0-9]+)?\s*(%\|s)?\s*$`. |
| `was` | [name](#name) |  |  |

## perks

Enhancement slots, from the first: a game perk's name or GUID, item:<name> (that item's perk in the same slot), "none", or null to keep the slot's. The game's rule applies: a perk runs once its slot is unlocked. max items 5

Type: array of string \| null

## pet

A pet: its creature, name, level, movement, revive, targets, what it becomes when it goes down, its limits and its HUD. Its id is <mod id>:<name>.

| Key | Type | Required | Notes |
|---|---|---|---|
| `alsoTakes` | array of string or [ref](#ref) or [creature](#creature) |  | Further creatures whose living body this pet also takes (Pets.SummonInto, Pets.Adopt), each named as creature is. A taken body stays what it is; the next one is made of creature. Default none. |
| `comment` | string |  |  |
| `creature` | string or [ref](#ref) or [creature](#creature) | yes | The creature its body is: a game creature by its creatures registry id, a creature block of this mod (by name, or "other-mod:name"), or one written here. |
| `downed` | [petDowned](#petdowned) |  |  |
| `hud` | [petHud](#pethud) |  |  |
| `level` | [petLevel](#petlevel) |  |  |
| `limits` | [petLimits](#petlimits) |  |  |
| `movement` | [petMovement](#petmovement) |  |  |
| `name` | string |  | The name owners read; default: the creature's own. min length 1 max length 64 |
| `revive` | [petRevive](#petrevive) |  |  |
| `targets` | [petTargets](#pettargets) |  |  |
| `was` | string |  | The name before a rename: the pet id comes from the oldest name, so records keep their pets. Pattern `^[A-Za-z0-9_.-]+$`. |

## petDowned

What it becomes when it goes down.

| Key | Type | Required | Notes |
|---|---|---|---|
| `outcome` | `"recoveryAnchor"` \| `"absent"` \| `"release"` \| `"body"` |  | recoveryAnchor (default): a bodyless anchor where it fell; absent: no anchor until its owner summons one; release: its record ends; body: a decorative body lies at its anchor until it is revived. |

## petHud

What the owner's built-in HUD shows of it.

| Key | Type | Required | Notes |
|---|---|---|---|
| `bar` | boolean |  | A row in the owner's pet bar (default true). |
| `recoveryMarker` | boolean |  | The recovery anchor's marker (default true). |

## petLevel

Its level and size.

| Key | Type | Required | Notes |
|---|---|---|---|
| `level` | integer |  | The level for fixed: 1 up to the creature's highest level (default 1). min 1 max 255 |
| `mode` | `"fixed"` \| `"ownerAtTame"` \| `"ownerAtSummon"` |  | Where the level comes from (default fixed). |
| `scale` | number |  | The body's uniform scale (default 1). min 0.25 max 4 |

## petLimits

How many there may be: the pet's limits.

| Key | Type | Required | Notes |
|---|---|---|---|
| `livePerCharacter` | integer |  | Live bodies of one character while summoning this pet (default 1). min 1 max 16 |
| `livePerWorld` | integer |  | Live bodies of this pet in the world (default 16). min 1 max 256 |
| `retainedPerCharacter` | integer |  | Records of this pet one character keeps (default 32). min 1 max 128 |

## petMovement

How it follows: the mod's distances and catch-up.

| Key | Type | Required | Notes |
|---|---|---|---|
| `allowCatchUp` | boolean |  | Whether a far or stuck pet is put next to its owner (default true). |
| `catchUpDistance` | number |  | Farther than this it is put next to its owner on safe ground, with allowCatchUp (default 60). min 10 max 160 |
| `followDistance` | number |  | Metres from the owner where it stops (default 3). min 1 max 10 |
| `groundSearchMeters` | number |  | How far up and down Kiln looks for ground at a catch-up spot (default 4). min 0.5 max 8 |
| `mode` | `"queryInput"` \| `"engineGuard"` \| `"brain"` |  | queryInput (default): Kiln walks it along walk-only routes; engineGuard: the game's own guard keeps it near; brain: its creature block's own brain moves it (a creature block with a brain). |
| `repathSeconds` | number |  | Seconds between new routes (default 0.5). min 0.1 max 5 |
| `runDistance` | number |  | Farther than this it runs, at least followDistance (default 10). min 1 max 30 |
| `stuckSeconds` | number |  | Seconds without progress before a stuck pet catches up (default 5). min 1 max 30 |

## petRevive

How a downed pet is revived: the owner channels next to its recovery anchor.

| Key | Type | Required | Notes |
|---|---|---|---|
| `allowed` | boolean |  | False: Kiln's revive is off for this pet (default true). |
| `cancelOnMovement` | boolean |  | The owner moving more than maxOwnerDisplacement cancels it (default true). |
| `cancelOnObservedOwnerDamage` | boolean |  | The owner being hurt cancels the channel (default true). |
| `channelSeconds` | number |  | Seconds the owner channels (default 3). min 0.1 max 60 |
| `cost` | null or object |  | What it costs (a plain stack item), taken when the channel completes; null: free. |
| `healthFraction` | number |  | The share of its maximum health it comes back with (default 0.5). max 1 |
| `maxOwnerDisplacement` | number |  | Metres (default 0.75). min 0.1 max 2 |
| `rangeMeters` | number |  | Metres between owner and anchor while channelling (default 3). min 1 max 8 |

## petTargets

Who it may harm and who may harm it: one rule for hits, knockback, aggro, attack orders and defend/assist.

| Key | Type | Required | Notes |
|---|---|---|---|
| `hostileFactions` | null or array of `"environment"` \| `"hitAll"` \| `"fogger"` \| `"vukah"` \| `"scavenger"` \| `"wildlife"` \| `"wildBeast"` \| `"hitOthers"` \| `"skeleton"` \| `"farmAnimal"` \| `"cyclops"` \| `"drak"` \| `"ancients"` |  | The factions of unowned creatures it may fight; null: Kiln's list (fogger, vukah, scavenger, wildBeast, skeleton, cyclops, drak, ancients). |
| `pvp` | `"off"` \| `"byModRule"` |  | off (default): every player and every other character's pet is protected; byModRule: protected unless the mod declared the two characters hostile (Pets.SetHostile). |

## placed

What every delivery that is not a flight has: it happens where it is placed, facing where the caster aims.

| Key | Type | Required | Notes |
|---|---|---|---|
| `affects` | `"enemies"` \| `"friends"` |  | Default enemies. |
| `look` | `"ice-bolt"` \| `"fireball"` |  | On a spell, what shows in the hand. |
| `tweak` | [tweak](#tweak) |  |  |
| `vfx` | [vfx](#vfx) |  | A VFX where it happens, facing where it goes. |

## placement

Where and how a player can place it. A field left out: what its starter does.

| Key | Type | Required | Notes |
|---|---|---|---|
| `consumed` | boolean |  | Placing it takes the item from the stack. |
| `fog` | boolean |  | It can be placed below the Shroud's line. |
| `inBase` | boolean |  | Only inside a base. |
| `on` | [surface](#surface) |  |  |
| `size` | array of number |  | Metres, width, height, depth: the box that has to be free, standing on its floor. min items 3 max items 3 |
| `snap` | boolean |  | The cursor starts out snapping to the voxel grid. |
| `water` | boolean |  | It can stand in water. |

## processing

How a station works on its own. A field left out: what its kind does.

| Key | Type | Required | Notes |
|---|---|---|---|
| `goesOutInRain` | boolean |  | false: it never goes out. |
| `running` | object |  | What shows while it runs. |
| `slots` | integer |  | Inventory slots, inputs and outputs in one. min 1 max 64 |

## projectile

It flies. What it strikes gets onHit, and where it stops onImpact happens.

| Key | Type | Required | Notes |
|---|---|---|---|
| `count` | integer |  | How many fly at each shot, fanned out by spread: a staff spell's, a wand attack's or an arrow's (default 1). Extra ones are free. Since 0.2.0-dev.32.37. min 1 max 255 |
| `gravity` | number |  | 0 flies straight, 1 falls like a thrown stone (default 0.1). |
| `homing` | object |  | It turns toward what it was aimed at, as the game's homing projectiles do. |
| `look` | `"ice-bolt"` \| `"fireball"` |  |  |
| `onHit` | [effects](#effects) |  | On the creature it strikes, if it struck one. |
| `onImpact` | [effects](#effects) |  | At the place it stops, which has no target of its own: use an area. |
| `pierce` | integer |  | How many creatures it flies through, each struck once (onHit on each), before the next one stops it. Needs onHit. Anything that is not a creature stops it at once. min 0 max 8 |
| `range` | number |  | Metres before it fizzles (default 150). |
| `speed` | number |  | Metres per second (default 30). |
| `spread` | number |  | Degrees between the extra ones: +spread, -spread, +2 x spread, ... (default 5). Since 0.2.0-dev.32.37. |
| `tweak` | [tweak](#tweak) |  |  |
| `type` | `"projectile"` | yes |  |
| `vfx` | [vfx](#vfx) |  |  |

## prop

Something placed that stands there: furniture, a banner, a lamp.

| Key | Type | Required | Notes |
|---|---|---|---|
| `collider` | object |  | What a player bumps into and hits stop at: one box, in metres. Default with a glTF model: the box around the model. Only with a model of yours. |
| `colliders` | array of object |  | Several boxes in place of one, all solid, together one shape in the template: a table's top and legs, a doorway's two posts. The same rules as collider. The box the cursor checks for room stays one: the box around them all. min items 1 max items 16 |
| `comfort` | [ref](#ref) or [comfort](#comfort) |  |  |
| `description` | string |  |  |
| `light` | [vfx](#vfx) |  | A VFX on it for as long as it stands: where the game's lamps have their light. |
| `loot` | [loot](#loot) |  |  |
| `name` | string | yes | min length 1 |
| `onInteract` | [interactionRef](#interactionref) |  | What happens when a player uses it. |
| `placement` | [ref](#ref) or [placement](#placement) |  |  |
| `provides` | boolean |  | A recipe elsewhere can ask for it nearby (needsProps). It takes one of the game's 13 free places for crafting props, in every game that has the mod; a prop of code is there from the second start. Needs "clients": "mod". |
| `recipe` | [recipe](#recipe) |  | How the item that places it is made. |
| `texts` | [textPlaces](#textplaces) |  |  |
| `tweak` | [tweak](#tweak) |  |  |
| `tweakPlaced` | [tweak](#tweak) |  | The same, set on the template it places (templates section paths). |
| `visual` | [visualRef](#visualref) | yes | Its look: like (a game item that places something: model, collision and how it places), or model (a glTF in the mod's folder, which kiln cook makes into the game's model; item:<name>; or the GUID of a model your assets/assets.json serves). |
| `was` | [name](#name) |  |  |

## quest

A quest chain in the game's own journal, tracked-quest line and map: steps that run in order, each with objectives, and what it pays. The block's name is its id: keep it and the steps' ids. Players need the mod (clients "mod"). A quest from a blocks file is built into the game's journal from the next start, unless the mod ships quests/generated/<mod>.json.

| Key | Type | Required | Notes |
|---|---|---|---|
| `abandonable` | boolean |  | Players may give it up (default true; never a world quest). |
| `auto` | boolean |  | Starts by itself as soon as it is available. |
| `description` | `kiln-quests.schema.json text` |  |  |
| `giver` | [questNpc](#questnpc) |  | The NPC who offers it. A quest with a giver starts through that NPC, an action or code. |
| `hidden` | boolean |  | Not listed until it is active. |
| `main` | boolean |  |  |
| `name` | `kiln-quests.schema.json text` | yes |  |
| `onFail` | array of [questAction](#questaction) |  |  |
| `onStart` | array of [questAction](#questaction) |  |  |
| `partyRadius` | number |  |  |
| `priority` | integer |  | Its order in the journal (the game uses 40..100; default 50). min 0 |
| `repeatable` | boolean |  |  |
| `requires` | array of [questCondition](#questcondition) |  |  |
| `retryable` | boolean |  | Can start again after it failed or was given up (default true). |
| `rewards` | [questReward](#questreward) |  |  |
| `scope` | `"player"` \| `"party"` \| `"world"` |  | player (default), party (players within partyRadius share credit, each gets rewards), world (one shared state). |
| `source` | `"None"` \| `"Flame"` \| `"Blacksmith"` \| `"Alchemist"` \| `"Huntress"` \| `"Farmer"` \| `"Carpenter"` \| `"CryptKeeper"` \| `"Bard"` \| `"ChineseNewYearTrader"` \| `"Barber"` \| `"Fisher"` \| `"AncientResearcher"` \| `"Grassland"` \| `"Deepforest"` \| `"Steppes"` \| `"Desert"` \| `"ColdHeights"` \| `"Wetlands"` \| `"AncientLands"` |  | The journal's portrait (keen::QuestSourceType). Default None. |
| `steps` | array of [questStep](#queststep) | yes | min items 1 |

## questAction

One of xp, item, take, knowledge, revoke, start, complete, fail, advance, reset, spawn, despawn, teleport, chat, talk, signal, call. In an option's do the first failing action stops the rest; in rewards and hooks each failure is logged and the rest runs.

| Key | Type | Required | Notes |
|---|---|---|---|
| `advance` | string |  | Finishes a step: "quest.step". Refused for unfinished kill, collect and reach objectives unless force. min length 1 |
| `amount` | integer |  | min 1 |
| `at` | [questPos](#questpos) |  |  |
| `bindNpc` | [questNpc](#questnpc) |  | The spawned entity becomes this NPC. |
| `call` | string |  | A name registered with Quests.RegisterAction. min length 1 |
| `chat` | `kiln-quests.schema.json text` |  | A chat line for the player. |
| `complete` | string |  | min length 1 |
| `count` | integer |  | Items given or taken, spawned entities. min 1 |
| `despawn` | string |  | The tag of what spawn made. min length 1 |
| `exact` | boolean |  | Exactly at: no ground, no base check. |
| `fail` | string |  | min length 1 |
| `flag` | integer |  | revoke: one flag of a Flags object. min 0 max 31 |
| `force` | boolean |  | start, advance: past what refuses. |
| `item` | [itemRef](#itemref) |  | Gives count of it (what does not fit lands at the player's feet). |
| `knowledge` | string |  | Grants it: npc:….unlock, quest:…, 0x…. min length 1 |
| `node` | string |  | min length 1 |
| `offset` | [questPos](#questpos) |  | Metres from the player, instead of at. |
| `reset` | string |  | min length 1 |
| `revoke` | string |  | Clears that id only: what the game already did because of it stays. min length 1 |
| `signal` | string |  | Feeds custom objectives. min length 1 |
| `spawn` | `kiln-quests.schema.json template` |  | A one-off creature near the player or at at, on the ground outside bases. For creatures a step needs, use the step's spawn. |
| `start` | string |  | Starts a quest. min length 1 |
| `tag` | string |  | min length 1 |
| `take` | [itemRef](#itemref) |  |  |
| `talk` | string |  | Opens a chat conversation: a dialogue of this mod, at node. min length 1 |
| `target` | `"world"` \| `"player"` |  | knowledge, revoke: default the player's object if the id has one, else the world's. |
| `teleport` | [questPos](#questpos) |  | Moves the player. |
| `transient` | boolean |  | Never written to the save. |
| `value` | integer |  | knowledge: a counter's amount or a flag's number. min 0 |
| `xp` | integer |  | Experience, as a quest reward. min 0 |
| `yaw` | number |  |  |

## questCondition

One of knowledge, level, quest, step, item, predicate, all, any, not. Checked on the server, also when an option is chosen.

| Key | Type | Required | Notes |
|---|---|---|---|
| `all` | array of [questCondition](#questcondition) |  | min items 1 |
| `any` | array of [questCondition](#questcondition) |  | min items 1 |
| `count` | integer |  | min 1 |
| `is` | `"locked"` \| `"available"` \| `"active"` \| `"done"` \| `"failed"` \| `"started"` \| `"pending"` |  | Quest: locked, available, active, done, failed, started. Step: pending, active, done. Default done. |
| `item` | [itemRef](#itemref) |  | At least count of it are in the inventory. |
| `knowledge` | string |  | The game's knowledge holds it. min length 1 |
| `level` | integer |  | The character's level is at least this. min 1 |
| `not` | [questCondition](#questcondition) |  |  |
| `predicate` | string |  | A name registered with Quests.RegisterPredicate. min length 1 |
| `quest` | string |  | A quest of this mod (or "other-mod:quest"), in the state is. min length 1 |
| `step` | string |  | "quest.step", in the state is. |

## questIdName

an id: letters, digits, '_' and '-'

Type: string

## questMarker

The step's map marker. A step with a place (site, spawn, a reach or kill place, an NPC to talk to or deliver to) has one by itself; this names it or moves it. false: none.

Type: boolean or object

## questNpc

An NPC: an NPC block of this mod by its name, an id of the mod's quests/*.json, "other-mod:npc". min length 1

Type: string

## questObjective

One of kill, collect, deliver, reach, talk, craft, build, knowledge, custom.

| Key | Type | Required | Notes |
|---|---|---|---|
| `build` | object |  | Placing it. |
| `collect` | object |  | What the inventory holds now. Takes nothing. |
| `craft` | object |  | A successful craft by the player. |
| `custom` | string or object |  | A signal name, or the signal and how many: Quests.Signal, the signal action, or a C# progress function. |
| `deliver` | object |  | Takes the items when an advance action or the NPC's hand-over finishes it. |
| `kill` | object |  | A death credited to the player (a world quest: any death). |
| `knowledge` | string |  | The game's knowledge holds it: npc:…, quest:…, query:…, 0x…. min length 1 |
| `reach` | object |  | Being there, checked twice a second. |
| `talk` | object |  | Talking to that NPC. |
| `text` | `kiln-quests.schema.json text` |  | Shown instead of the step's text when a step has several objectives. |

## questPlace

A place found at run time: on real ground (the voxel surface), outside every base, not too steep; one per world. Say what it is near: near ("player", or an NPC), or at.

| Key | Type | Required | Notes |
|---|---|---|---|
| `at` | [questPos](#questpos) |  |  |
| `distance` | array of number |  | Metres from what it is near: [min, max]. It widens by itself until a good spot is found. min items 1 max items 2 |
| `exact` | boolean |  | Exactly at: no ground, no base check. |
| `inBase` | boolean |  | A base is fine (never for enemies: the game pacifies them there and may remove them). |
| `margin` | number |  | Metres to keep from a base's build zone (default 20). min 0 |
| `near` | string |  | "player" (who gets there first), or an NPC: an NPC block of this mod by its name, or an id of the mod's quests/*.json. min length 1 |

## questPos

Metres: [x, y, z]. x east, y up, z north. min items 3 max items 3

Type: array of number

## questReward

What a quest or a step pays, all at once: experience, items, a status, knowledge. Each part is paid on its own: one that cannot be (a full inventory drops the rest at the player's feet) is logged and the others still are. A world quest pays every player in game.

| Key | Type | Required | Notes |
|---|---|---|---|
| `items` | object |  | Item and count: a game item, or an item this mod defines. |
| `knowledge` | array of string |  | The game's knowledge granted: npc:….unlock unlocks an NPC. |
| `lootTable` | string |  | A loot table rolled when the reward is paid: the name of a lootTables block of this mod (or "other-mod:name"). What comes up is given like items. A name that is no loot table refuses the quest. min length 1 |
| `status` | [ref](#ref) or object |  | A status put on the player: a status block of this mod, or a game status; its own time, or seconds. |
| `xp` | integer |  | Experience, through the game's quest path. min 0 |

## questSpawn

Creatures the step brings into the world: on real ground outside every base, never saved, checked every second, spawned again when the game removes them, and after a restart or rejoin as many as are still owed. Where: the step's site, or at, near and distance here.

| Key | Type | Required | Notes |
|---|---|---|---|
| `at` | [questPos](#questpos) |  |  |
| `count` | integer |  | min 1 |
| `distance` | array of number |  | min items 1 max items 2 |
| `exact` | boolean |  |  |
| `inBase` | boolean |  |  |
| `level` | integer |  | The level to spawn at (0: the template's). min 0 |
| `margin` | number |  | min 0 |
| `near` | string |  | "player" or an NPC. min length 1 |
| `retries` | integer |  | How many times they come back when the game removes them (default 5). Then kiln.log has an error. min 0 |
| `spread` | number |  | Metres between them (default 4). min 0 |
| `tag` | string |  | The Kiln.Spawn tag: a kill objective can name it. min length 1 |
| `template` | `kiln-quests.schema.json template` | yes |  |

## questStep

One step of a quest. It is done when all its objectives are.

| Key | Type | Required | Notes |
|---|---|---|---|
| `id` | [questIdName](#questidname) | yes | Letters, digits, '_' and '-'; unique in the quest. Keep it: progress is filed under it. |
| `marker` | [questMarker](#questmarker) |  |  |
| `objective` | [questObjective](#questobjective) |  |  |
| `objectives` | array of [questObjective](#questobjective) |  |  |
| `onDone` | array of [questAction](#questaction) |  |  |
| `onEnter` | array of [questAction](#questaction) |  |  |
| `recommendedLevel` | integer |  | min 0 max 255 |
| `rewards` | [questReward](#questreward) |  | Paid when the step is done. |
| `site` | [questPlace](#questplace) |  |  |
| `spawn` | [questSpawn](#questspawn) or array of [questSpawn](#questspawn) |  | Creatures the step brings into the world: one or a list. |
| `text` | `kiln-quests.schema.json text` |  | The journal's paragraph. |
| `title` | `kiln-quests.schema.json text` |  | The journal's short line (the list, the tracked quest). Default its text. |
| `voice` | string |  | A voice-over line in the journal: a name of the mod's cooked audio, or a GUID. min length 1 |

## rarity

What a made item is: its colour, and how many enhancements it can have (one more than the rank).

Type: `"common"` \| `"uncommon"` \| `"rare"` \| `"epic"` \| `"legendary"`

## rarityRoll

Which item types roll which rarity when they are made (RarityRollBlock). A rarity whose enhancement slot the item type lacks never comes up; with none left the game's rarity stays. A recipe's tooltip still shows the type's rarity.

| Key | Type | Required | Notes |
|---|---|---|---|
| `items` | array of string | yes | The item types: game items, items of this mod by block name, "other-mod:name", or a pattern with * over the game's item names ("Weapon_*"; "my-mod:*" is every item of that mod). min items 1 max items 1024 |
| `sources` | string |  | Which creations roll (default "craft, loot"): craft, the game makes it without a rarity (crafting); loot, the game makes it with a rarity it rolled or fixed (random loot, random drop-table stacks); give, a Kiln give without a rarity. Pattern `^(craft\|loot\|give)(, ?(craft\|loot\|give))*$`. |
| `weights` | object | yes | How likely each rarity is, among the five; one left out is 0. At least one above 0. |

## rarityUpgrade

A rarity upgrade (RarityUpgradeBlock): which items it takes, up to which rarity, and each step by the rarity it reaches. An item whose next rarity has no step, or whose type has no enhancement slot for it, is refused; nothing is paid then.

| Key | Type | Required | Notes |
|---|---|---|---|
| `allowEmptySlot` | boolean |  | Upgrade into an enhancement slot the item's type has no perk for (default false: refused). |
| `durability` | `"keepRatio"` \| `"keep"` \| `"repair"` |  | What happens to durability (default keepRatio: the game computes max durability again at the new rarity, the share kept). |
| `items` | array of string |  | The item types: game items, items of this mod by block name, "other-mod:name", or a pattern with * over the game's item names ("Weapon_*"; "my-mod:*" is every item of that mod). Left out: every item with enhancement slots. max items 1024 |
| `max` | `"uncommon"` \| `"rare"` \| `"epic"` \| `"legendary"` |  | The highest rarity it upgrades to (default legendary). |
| `socket` | `"keep"` \| `"gameChance"` |  | A gem socket: keep (default: as it is), or gameChance (a weapon without one rolls the game's chance at the new rarity; a won socket re-creates the item in its slot). |
| `steps` | object | yes | The steps, by the rarity each reaches (uncommon .. legendary). A rarity without a step is not reached. |

## recipe

How something is crafted.

| Key | Type | Required | Notes |
|---|---|---|---|
| `burns` | object |  | Fuel each cycle burns, item -> count. An input, as in the game's data: with none left the station stops. |
| `comfort` | integer |  | The comfort level it asks of whoever makes it. min 0 |
| `identity` | [identity](#identity) |  |  |
| `makes` | integer |  | How many one craft gives. For a spell: charges. min 1 max 65535 |
| `menuGroup` | string |  | The tab of the game's crafting menu that lists it, one the game has (CraftingGroups in C#): "0x<workshop>/<tab GUID>", or with "/<subcategory GUID>". Its workshop is the station's ("hand": 0x00000000). Default: Kiln picks the place (since 0.2.0-dev.30.5). |
| `menuKey` | [menuKey](#menukey) |  | Its name in the menu of a station with tabs of its own (menu.tabs): one recipe of the mod per key at a station. Only for a recipe at a station with a workshop of its own; it changes nothing of the recipe itself. |
| `needs` | object |  | Item -> count: a game item, an item of this mod by its block name, or "other-mod:name". |
| `needsProps` | array of string |  | Props that have to stand near a manual station: blocks with provides, by name ("other-mod:name" for another mod's). The game's automated factory path has no nearby-prop context, so factory block recipes refuse this field. max items 8 |
| `output` | [itemRef](#itemref) |  | What it makes: in a station's list of recipes, and in a recipes block of its own, where it is needed. Elsewhere a recipe makes the block it is on. |
| `seconds` | number |  | Seconds at a station that works on its own. Needed at one with a workshop of its own. |
| `sheltered` | boolean |  | A player crafts it only under a roof. A station that works on its own never checks a roof, so its recipes refuse it. |
| `station` | string |  | "hand" (the default): the player's own menu; "gem-forge" (since 1.0): the game's Gem Forges; a workshop's 0x id; or a station block by name. In a station's list of recipes: that station, so leave it out. |
| `trackCrafted` | boolean |  | Keeps the game's "crafted once" mark of the recipe; a knowledge block with trigger craft puts it in the game's knowledge table (since 0.2.0-dev.30.5). |
| `unlock` | string |  | Who has it in the crafting menu: "always" (the default), "start" (also before anything was picked up, since 1.0), "knowledge:<name>", a player with that knowledge: a bool or a counter your quests/*.json declares under "knowledge" (another mod's: knowledge:other-mod:name) (since 0.2.0-dev.33.28), or "pickup:<item>" / "pickup:a,b", a player who has picked up one of those items (since 1.0). |

## ref

A block of this mod by name, or "other-mod:name". min length 1

Type: string

## regionVolume

One ellipsoid of a body region.

| Key | Type | Required | Notes |
|---|---|---|---|
| `center` | array of number | yes | The middle, in metres: x, y (up), z (forward). min items 3 max items 3 |
| `mirror` | boolean |  | Also the same volume on the other side of the body (x mirrored). |
| `radii` | array of number | yes | The half widths along x, y and z, in metres. min items 3 max items 3 |

## requires

What it takes to use it. item, count, uses and time are the game's own lock, shown in the player's game; when and unless are checked by Kiln on the server.

| Key | Type | Required | Notes |
|---|---|---|---|
| `count` | integer |  | How many of item. Default 1. min 1 max 65535 |
| `item` | [itemRef](#itemref) |  | An item in the player's bag. |
| `time` | `"day"` \| `"night"` |  | Only by day, or only by night. |
| `unless` | [states](#states) |  | Not while the player is in any of these. |
| `uses` | boolean |  | The use takes item from the bag, as a lockpick goes. |
| `when` | [states](#states) |  | Only while the player is in one of these. |

## resourceCopy

A mod's own changed copy of one game resource, served under a new GUID while leaving the original untouched (since mod API 0.2.80 (0.2.0-dev.33.37)). Takes the same edits as resourcePatch (optional: leaving edits out serves an unmodified copy). If a field moved in a new game build, Kiln warns and serves the plain unmodified base resource instead.

| Key | Type | Required | Notes |
|---|---|---|---|
| `addComponents` | [addComponents](#resourcepatch) |  |  |
| `append` | [append](#resourcepatch) |  |  |
| `clear` | [clear](#resourcepatch) |  |  |
| `copyComponents` | [copyComponents](#resourcepatch) |  |  |
| `format` | `1` |  |  |
| `guid` | string |  | Optional GUID for the copy. When omitted, Kiln derives a deterministic GUID from the mod id, copy name and type (for keen::VfxResource, matching VfxId.Named). |
| `omitVfxLayers` | array of integer |  | For keen::VfxResource, skip these zero-based particle indices after other edits. An emitter and its child are one layer. |
| `part` | integer |  | The part index; 0 when left out. min 0 max 2147483647 |
| `personal` | boolean |  | Declares this copy client-local. Dedicated server processes skip it; clients, including hosts, apply it normally. Default `false`. |
| `remove` | [remove](#resourcepatch) |  |  |
| `removeComponents` | [removeComponents](#resourcepatch) |  |  |
| `replace` | [replace](#resourcepatch) |  |  |
| `resource` | string | yes | The base game resource's GUID to copy from. |
| `set` | [set](#resourcepatch) |  |  |
| `type` | string | yes | The resource's qualified type name, such as keen::VfxResource. min length 1 |

## resourcePatch

One resource and what to change in it: fields to set, a template's components, lists cleared, with elements removed, replaced or appended to. At least one of set, append, replace, remove, clear, addComponents, removeComponents, copyComponents. Made in the order removeComponents, addComponents, copyComponents, clear, remove, replace, append, set. A patch is applied whole or not at all.

| Key | Type | Required | Notes |
|---|---|---|---|
| `addComponents` | array of string |  | Components of the game's types a template gets, zeroed ("PickupItemZone"); one it has already stays. Made after removeComponents; set then fills them in ("PickupItemZone.lastAttempt.value"). min items 1 |
| `append` | object |  | List path to the values added at its end: a list of numbers, bools or enum members. Made after the components, clear and replace, before set. |
| `clear` | array of string |  | List paths made empty, any element type ("noBuildZones"). A path names one list: [i] on the way is fine, [*] is not. Made after the components, before replace. min items 1 |
| `copyComponents` | object |  | Component type name to the GUID of the template it is copied from, whole (its lists, strings and nested structs with it): added when the template has none of that type, its own replaced when it has. The source must have the component; CurrentTransform, and what an actor needs to live, are refused. Made after addComponents; set can then change the copy's fields. |
| `format` | `1` |  |  |
| `part` | integer |  | The part index; 0 when left out. min 0 |
| `personal` | boolean |  | Declares every effect of this document client-local. Dedicated server processes skip it; clients, including hosts, apply it normally. The author's claim, not proof: changing a value the server also uses will desync the player. Only resource patches; other collectors remain shared. Default `false`. |
| `remove` | object |  | List path to the elements taken out of it (since 0.2.0-dev.32.1): where, by the values of their members (a list of structs or variants: "impactValues.simple": {"where": {"configId": 1585164443}}; "a.b" a member of a member, "$type" the type a variant holds), or values, in a list of numbers, bools or enum members. The elements left keep their order. A path names one list. Made after clear, before replace and append. |
| `removeComponents` | array of string |  | A template's (keen::ecs::TemplateResource) components to take out, by type name ("SpawnTime"); one it has not got is skipped. Made first. CurrentTransform, and what an actor needs to live, are refused. min items 1 |
| `replace` | object |  | List path to the values it holds afterwards, exactly: a list of numbers, bools or enum members. Made after clear, before append. |
| `resource` | string | yes | The resource's GUID. |
| `set` | object |  | Member path to value. A path: members by name, [i] an element of a list, [*] every element. A value: a number, a bool, an enum member's name, or, for a reference (since 0.2.0-dev.33.33), a GUID, a name or "none". |
| `type` | string | yes | The resource's qualified type name, as keen::BalancingTable. min length 1 |

## routine

A villager's day plan (RoutineBlock). At each decision the villager takes the window with the highest priority that covers the game minute; equal priorities go to the window written first; no window: the fallback.

| Key | Type | Required | Notes |
|---|---|---|---|
| `fallback` | [routineFallback](#routinefallback) |  |  |
| `version` | integer |  | The version of the plan's content (default 1). Raise it when the windows or the fallback change: a saved assignment follows a higher version, and refuses changed content of the same version. min 1 max 4294967295 |
| `was` | string |  | The block name this plan had before a rename: saved assignments still find it. min length 1 |
| `windows` | array of [routineWindow](#routinewindow) |  | The windows of the day. max items 64 |

## routineFallback

The task for a minute no window covers, and after a sleep the game does not allow now (default vanilla). A task that always can: vanilla, idle or roam.

| Key | Type | Required | Notes |
|---|---|---|---|
| `kind` | `"vanilla"` \| `"idle"` \| `"roam"` | yes |  |

## routineTask

The villager's task for this window. A goTo needs a place, radius and height. A job needs a station, radius, height and minutes. The other tasks take only kind.

| Key | Type | Required | Notes |
|---|---|---|---|
| `height` | number |  | Vertical arrival tolerance in metres, rounded to whole millimetres. min 0.0005 |
| `kind` | `"vanilla"` \| `"idle"` \| `"roam"` \| `"sleep"` \| `"sit"` \| `"inspect"` \| `"goTo"` \| `"job"` | yes | The game chooses the vanilla task. Other choices let the villager stand, roam, sleep when allowed, sit, inspect, walk to a place or work at a station. |
| `minutes` | integer |  | Game minutes of work before the station calls Work. min 0 max 2147483647 |
| `place` | [name](#name) |  | The place's local name for goTo, set with Routines.SetPlace. |
| `radius` | number |  | Horizontal arrival tolerance in metres, rounded to whole millimetres. min 0.0005 |
| `station` | [name](#name) |  | Local station or place name for job. |

## routineWindow

One window: from startMinute up to, not including, endMinute, in minutes of the game day (0 is midnight). A start after the end runs over midnight. Equal start and end is refused, except 0 and 0 with allDay.

| Key | Type | Required | Notes |
|---|---|---|---|
| `allDay` | boolean |  | The whole day; then startMinute and endMinute are 0 or left out. |
| `endMinute` | integer |  | The first minute after the window (default 0; midnight is 0). min 0 max 1439 |
| `priority` | integer |  | Among the windows that cover a minute the highest wins (default 0). min -2147483648 max 2147483647 |
| `startMinute` | integer |  | The first minute of the window (default 0). min 0 max 1439 |
| `task` | [routineTask](#routinetask) | yes |  |

## rule

On a trigger, every so often, when its conditions hold, do something.

| Key | Type | Required | Notes |
|---|---|---|---|
| `chance` | number |  | 0..1. min 0 max 1 |
| `cooldown` | number |  | Seconds. min 0 |
| `do` | array of [action](#action) | yes | min items 1 |
| `every` | number |  | Seconds. max 3600 |
| `name` | string |  |  |
| `on` | `"onUpdate"` \| `"onEnter"` \| `"onExit"` \| `"onStartAttack"` \| `"onEndAttack"` \| `"onEnterState"` \| `"onExitState"` \| `"OnUpdate"` \| `"OnEnter"` \| `"OnExit"` \| `"OnStartAttack"` \| `"OnEndAttack"` \| `"OnEnterState"` \| `"OnExitState"` |  |  |
| `when` | array of [condition](#condition) |  |  |

## scaledShape

One of the game's building or terrain shapes at 2, 3 or 4 times its size each way, as a hammer entry of its own, taking the materials the game's shape takes. Its box stays within 32 cells a side and 4,096 cells.

| Key | Type | Required | Notes |
|---|---|---|---|
| `description` | string |  |  |
| `name` | string |  | The name in the build menu. Omitted: the game shape's name and the scale (Wall ×2). min length 1 |
| `of` | string | yes | The game shape's Kiln id: game: and its debug name in lower case (WorldTables.GameShapes lists them), e.g. game:blueprint_voxel_block_wall_straight_4m. Pattern `^game:[a-z0-9_.-]+(~[0-9a-f]{8,32})?$`. |
| `recipe` | [recipe](#recipe) |  |  |
| `scale` | integer | yes | How many times bigger each way. min 2 max 4 |
| `tweak` | [tweak](#tweak) |  |  |
| `was` | [name](#name) |  |  |

## screenColor

"#rrggbb", or { "color": "#rrggbb", "amount": 0.5 }.

Type: string or object

## screenEffect

A full-screen effect. Every field left out changes nothing. Graded in linear light: exposure and temperature, contrast, saturation, gamma, tint, vignette, fill; then mixed in by strength and the fades. Drawn over the frame the game presents, so over the game's UI too.

| Key | Type | Required | Notes |
|---|---|---|---|
| `contrast` | number |  | Around mid grey. Default 1. min 0.05 max 4 |
| `exposure` | number |  | Stops: 1 is twice as bright. Default 0. min -8 max 8 |
| `fadeIn` | number |  | Seconds to reach full. Default 0. min 0 max 60 |
| `fadeOut` | number |  | Seconds to fade once it ends or is stopped. Default 0. min 0 max 60 |
| `fill` | [screenColor](#screencolor) |  | The whole picture goes to this colour by its amount: a fade to black, or a flash with a fade out. |
| `gamma` | number |  | Above 1 lifts the mid tones. Default 1. min 0.1 max 5 |
| `order` | integer |  | Several playing at once run lower first. |
| `range` | number |  | Metres: when an effect plays it at a place, the players this near see it. Default 30. |
| `saturation` | number |  | 0 is grey. Default 1. min 0 max 4 |
| `seconds` | number |  | Seconds at full. Left out: until stopped; an effect's screen effect needs it. 0 with a fade out is a flash. min 0 max 3600 |
| `strength` | number |  | How much of the whole effect shows. Default 1. min 0 max 1 |
| `temperature` | number |  | -1 cold to 1 warm, keeping brightness. Default 0. min -1 max 1 |
| `tint` | [screenColor](#screencolor) |  | A colour the picture is multiplied by. |
| `vignette` | number or object |  | Darker or coloured edges: how much (0.6), or { amount, color, radius, softness }. |
| `was` | [name](#name) |  | The name this block had before a rename. |

## screenRef

A screen effect: its name, or one written here.

Type: [ref](#ref) or [screenEffect](#screeneffect)

## seat

A seat: the game's sitting. Starts from the game's wooden chair; visual.like names another.

| Key | Type | Required | Notes |
|---|---|---|---|
| `comfort` | [ref](#ref) or [comfort](#comfort) |  |  |
| `description` | string |  |  |
| `light` | [vfx](#vfx) |  | A VFX on it for as long as it stands: where the game's lamps have their light. |
| `loot` | [loot](#loot) |  |  |
| `name` | string | yes | min length 1 |
| `onInteract` | [interactionRef](#interactionref) |  | What happens when a player uses it. |
| `placement` | [ref](#ref) or [placement](#placement) |  |  |
| `provides` | boolean |  | A recipe elsewhere can ask for it nearby (needsProps). It takes one of the game's 13 free places for crafting props, in every game that has the mod; a prop of code is there from the second start. Needs "clients": "mod". |
| `recipe` | [recipe](#recipe) |  | How the item that places it is made. |
| `sits` | [spot](#spot) |  | Where the player sits. Default: the starter's spot. |
| `texts` | [textPlaces](#textplaces) |  |  |
| `tweak` | [tweak](#tweak) |  |  |
| `tweakPlaced` | [tweak](#tweak) |  | The same, set on the template it places (templates section paths). |
| `visual` | [visualRef](#visualref) |  | Its look: like (a game item that places something: model, collision and how it places), or model (item:<name>, or the GUID of a model your assets/assets.json serves). |
| `was` | [name](#name) |  |  |

## sight

What counts as in the way of a line of sight (Queries.LineOfSightBetween): voxels (true), terrain and building voxels; doors, closed doors, gates and hatches too, nothing else (no props, furniture or creatures); off (false), no check. Since 0.2.0-dev.32.37.

Type: `"voxels"` \| `"doors"` \| `"off"` or boolean

## sound

A sound of the mod's own: one or more clips (each play picks one), how loud and how far it carries.

| Key | Type | Required | Notes |
|---|---|---|---|
| `clips` | array of string | yes | Audio files in the mod's folder: WAV, FLAC, Ogg Vorbis, MP3. Mono for a sound with a range. min items 1 |
| `comment` | string |  |  |
| `loop` | boolean |  | It plays until stopped: a station's running sound, an ambience. |
| `normalize` | number |  | The sources' active RMS in dBFS, as the cook sets it (the game's effects: about -23; outside -96..48 dB warns). |
| `pitchRandomness` | number |  | How much each play's pitch varies (0..1 is known to work; above 1 warns). min 0 |
| `range` | array of number |  | [min, max] metres: full volume within min, silent beyond max. Without: heard alike everywhere (UI, music). min items 2 max items 2 |
| `scene` | `"Sfx"` \| `"Music"` \| `"Ui"` \| `"Voice"` |  | The player's volume slider it follows. |
| `volume` | number |  | The cue's volume (0..1 is known to work; above 1 warns). Default 1. min 0 |

## spell

| Key | Type | Required | Notes |
|---|---|---|---|
| `bonus` | object |  | What having it selected adds, with the game's tooltip row: the spell then names the game's equipment impact (the staff's), which runs for the spell slot while a staff is in use with this spell selected; a mod's own attribute goes to Kiln's worn program (lab: a spell's Health 40 reached the player with a staff in hand). |
| `cast` | [cast](#cast) | yes |  |
| `damage` | [damage](#damage) |  | The kinds of damage a like spell's own hit deals (its power follows from level), when it keeps the game spell's delivery ({ "type": "game" }). A delivery of Kiln's says its damage in its effects. |
| `delivery` | [delivery](#delivery) or object | yes |  |
| `description` | string |  |  |
| `eternal` | [eternalSpell](#eternalspell) |  |  |
| `level` | integer |  | min 1 max 55 |
| `like` | string |  | The game spell it starts from, by item name (Ammo_T5_Spell_Fog_Beam_Channel_lvl30) or GUID: its cast, what it launches, its look in the hand, its tooltip rows and numbers. What the block says replaces those parts: a delivery of Kiln's is launched from its cast; { "type": "game" } keeps its delivery. min length 1 |
| `maxCharges` | integer |  | Charges in one stack (default 500). min 1 max 65535 |
| `name` | string | yes | min length 1 |
| `onCast` | [effects](#effects) |  | On the caster, the moment it leaves the staff. |
| `perks` | [perks](#perks) |  | Enhancement slots, as a weapon's: the game spawns the unlocked ones while the spell is the equipped one. |
| `rarity` | [rarity](#rarity) |  | Default: the starter's (a plain spell is common). Above common it needs that many perks (one more than the rank), as a weapon's. |
| `recipe` | [recipe](#recipe) |  |  |
| `texts` | [texts](#texts) |  | Its name and description per language (fr, de, pt-BR, ...), shown on its item in each player's game language; a language without a text shows name and description (English). A description in a language needs description too. Since 0.2.0-dev.33.23. |
| `tweak` | [tweak](#tweak) |  |  |
| `was` | [name](#name) |  |  |

## spot

Where the player sits or lies: metres from the thing's origin in its own axes, and which way they face, in degrees.

| Key | Type | Required | Notes |
|---|---|---|---|
| `at` | array of number |  | min items 3 max items 3 |
| `facing` | number |  |  |

## state

One of the game's player states or actions, by Kiln's name or the game's own (Gliding, HangGliding, ActionPrimary, Sitting, ...): docs/kiln/modding/player-states.md. A trigger also takes eating and eaten. min length 1

Type: string

## states

min items 1

Type: array of [state](#state)

## station

A station a player builds: a prop that makes things. With processing it works on its own, over time, from its own inventory, like a forge; without, a player crafts at it at once, like a workbench.

| Key | Type | Required | Notes |
|---|---|---|---|
| `comfort` | [ref](#ref) or [comfort](#comfort) |  |  |
| `description` | string |  |  |
| `kind` | `"workbench"` \| `"carpenter"` \| `"kitchen"` \| `"forge"` \| `"oven"` \| `"alchemy"` \| `"drying-rack"` \| `"charcoal-kiln"` \| `"kiln"` \| `"smelter"` \| `"fireplace"` \| `"grinder"` \| `"tannery"` \| `"table-saw"` \| `"loom"` |  | The game's station it starts from: model, collision, sound and the menu it opens. Default: drying-rack with processing, else workbench. |
| `light` | [vfx](#vfx) |  | A VFX on it for as long as it stands: where the game's lamps have their light. |
| `loot` | [loot](#loot) |  |  |
| `menu` | [ref](#ref) or [menu](#menu) |  |  |
| `name` | string | yes | min length 1 |
| `onInteract` | [interactionRef](#interactionref) |  | What happens when a player uses it. |
| `ownWorkshop` | boolean |  | A workshop of its own, which decides which recipes it runs. Default: yes for a kind that works on its own, with processing or recipes. |
| `placement` | [ref](#ref) or [placement](#placement) |  |  |
| `processing` | [ref](#ref) or [processing](#processing) |  |  |
| `provides` | boolean |  | A recipe elsewhere can ask for it nearby (needsProps). It takes one of the game's 13 free places for crafting props, in every game that has the mod; a prop of code is there from the second start. Needs "clients": "mod". |
| `recipe` | [recipe](#recipe) |  | How the item that places it is made. |
| `recipes` | array of [recipe](#recipe) |  | What it makes, each with output. |
| `texts` | [textPlaces](#textplaces) |  |  |
| `tweak` | [tweak](#tweak) |  |  |
| `tweakPlaced` | [tweak](#tweak) |  | The same, set on the template it places (templates section paths). |
| `visual` | [visualRef](#visualref) |  | Its look: like (a game item that places something: model, collision and how it places), or model (item:<name>, or the GUID of a model your assets/assets.json serves). |
| `was` | [name](#name) |  |  |

## stationMenuSet

A set of recipes in a tab.

| Key | Type | Required | Notes |
|---|---|---|---|
| `heading` | [uiText](#uitext) |  | The heading over the set; none on a tab's first set. |
| `key` | [menuKey](#menukey) | yes | Unique in its tab. |
| `recipes` | array of string | yes | The recipes it lists, in this order, by their menuKey: "key" for the station's mod, "other-mod:key" for another's. Each one once in the menu, at most 512 in a tab. max items 512 |

## stationMenuTab

A tab of a station's menu: its name, the icon it borrows, and its sets of recipes.

| Key | Type | Required | Notes |
|---|---|---|---|
| `iconFromTab` | integer |  | The icon of the n-th tab (0 the first) of the menu the station is like, as the game shipped it. -1 (the default): the first. min -1 max 14 |
| `key` | [menuKey](#menukey) | yes | Unique in the menu; the tab's id follows from it, so keep it. |
| `name` | [uiText](#uitext) | yes | What the tab says. A language map: at most 35 languages, each text 1 to 4096 bytes. |
| `sets` | array of [stationMenuSet](#stationmenuset) | yes | Its sets of recipes. The first has no heading: the tab's name heads it. max items 28 |

## status

A buff or debuff, shown in the game's buff bar. It lasts its seconds, or while a player is in a state.

| Key | Type | Required | Notes |
|---|---|---|---|
| `absorbs` | object |  | A shield (since 0.2.0-dev.32.37): damage whoever has it takes comes out of this pool first, until it is used up or the status ends. |
| `breakOnAction` | boolean |  | Since 0.2.0-dev.32.37: the status ends when whoever has it attacks, casts, uses an item or their special ability, or deals a hit (not the action that applied it). |
| `controls` | `"none"` \| `"root"` \| `"stun"` |  | Since 0.2.0-dev.32.37: root (no moving: move-speed -1) or stun (a creature stands and does nothing; since 1.0.0 a player's actions are also held and cut unless stunPlayers is false). |
| `description` | string |  |  |
| `icon` | string |  | The icon, when it is not the look's: a game status by its id, whose icon it takes, or a PNG in the mod's folder (square, 256x256 as the game's; then clients "mod"). |
| `invisible` | boolean |  | Since 0.2.0-dev.32.37. Hides the player on every client, including their own, for the duration of the status. Add shelter to prevent enemies from targeting them. |
| `invisibleOutline` | string |  | Since 1.0. With invisible enabled, outline the player on their own screen. Use #rrggbbaa, where alpha controls strength, for example #92c9ff40. |
| `kind` | `"debuff"` \| `"buff"` |  |  |
| `look` | `"frost"` \| `"poison"` \| `"fire"` |  | Its icon and body effect. Default: a timer's icon for a debuff, a blessing's for a buff, and no body effect. |
| `modifies` | object |  | Stats changed for as long as it runs. Whole-number stats take whole numbers; the rest are shares, 0.1 being 10%. A premade's key, any of the game's attributes by its GameAttributes name ("CritChance_Adder_Melee"; ":points", ":share" or ":resist" picks the kind) or id ("0xaca624c1"), a mod attribute by its key ("mymod:spell-echo", "mymod:spell-echo:base", ":multiplier" or ":adder"), or a GUID (as a share). |
| `name` | string | yes | min length 1 |
| `onApply` | [effects](#effects) |  |  |
| `onExpire` | [effects](#effects) |  |  |
| `onHitDealt` | object |  | Runs on what whoever has it hits (since 0.2.0-dev.32.37): the next hits hits they deal (every hit without it; a hit on a weak spot is one hit on its creature, an area hit one on each creature), of the kinds attacks names; with consume the status ends with the last. The effects' caster is whoever has the status. |
| `onTick` | [effects](#effects) |  |  |
| `refreshes` | boolean |  | Applied again while it runs: the timer starts over (true, the default), or the new one replaces the old. |
| `screen` | [screenRef](#screenref) |  | A full-screen effect on the screen of the player who has it, while they have it. |
| `seconds` | number |  | How long it lasts unless whoever applies it says otherwise. Not needed with while. min 0 |
| `shelter` | boolean |  | Since 0.2.0-dev.32.37: a player who has it is no one's target while it lasts (Combat.Shelter: enemies lose track of them, and no creature's hit or debuff lands). |
| `stunDiminish` | object |  | With controls: stun, diminishing returns: each stun within window seconds of a creature's earlier ones lasts factor times the one before. Since 0.2.0-dev.32.37. |
| `stunImmune` | `"none"` \| `"boss"` \| `"elite"` |  | With controls: stun, who shrugs it off: bosses, or elites and bosses; the status ends as it starts on them. Since 0.2.0-dev.32.37. |
| `stunPlayers` | boolean |  | With controls: stun, whether the stun also holds a player's actions until it ends (moving, gliding, dodging, building, attacking, casting, blocking and using items; what is running is cut), after the game's trap stagger (about 1.1 s) as it starts. Default: true in a mod made for mod API 1.0.0 or later, false in one made for 0.x (the player is only rooted). Since 1.0.0. |
| `tags` | array of [buffTag](#bufftag) |  | What kind of status it is (since 0.2.0-dev.32.37): what cleanses and Abilities.RemoveBuffsTagged take off. |
| `texts` | [texts](#texts) |  | Its name and description per language (fr, de, pt-BR, ...), shown in the buff bar in each player's game language; a language without a text shows name and description (English). A description in a language needs description too. Since 0.2.0-dev.33.23. |
| `tickEvery` | number |  | Seconds between onTick (default 1). |
| `tweak` | [tweak](#tweak) |  |  |
| `vfx` | [vfx](#vfx) |  |  |
| `was` | [name](#name) |  | The name this block had before a rename. Ids come from the oldest name, so saves keep it. |
| `while` | [state](#state) |  | A player has it for as long as they are in this state. |

## statusRef

Type: [ref](#ref) or [status](#status)

## strength

What it takes to dig a material. Cost per block = health / (the tool's damage for this hardness x the server's mining factor x the class modifier). A field left out stays what it was.

| Key | Type | Required | Notes |
|---|---|---|---|
| `breaks` | `"none"` \| `"wood"` \| `"stone"` \| `"metal"` |  | The tool's class modifier that applies. none: 1.0, whatever the tool. |
| `drops` | string |  | The loot item: a game item's name or a GUID, or on a new material "block": its own block item. A new material that doesn't say gives back its recipe's first input at the recipe's ratio, as the game's blocks do. |
| `hardness` | `"soft"` \| `"slightlyHard"` \| `"moderatelyHard"` \| `"hard"` \| `"veryHard"` \| `"unbreakable"` |  | The damage column a tool or an explosion uses. Unbreakable takes no damage from anything, and can't be dismantled. |
| `health` | integer |  | Health points of a block. Rough Stone is 250, an Iron Block 2000. min 1 max 1000000 |
| `itemsPerBlocks` | integer |  | How many blocks dug give one loot item. min 1 max 100000 |

## strengthRef

A strength, inline or by name.

Type: string or [strength](#strength)

## surface

What it sits on: floor, wall, ceiling, or several ("wall, ceiling"): the first is tried first. Pattern `^(floor\|wall\|ceiling)(, ?(floor\|wall\|ceiling))*$`.

Type: string

## surfaceColor

#rrggbb, sRGB. Pattern `^#[0-9a-fA-F]{6}$`.

Type: string

## surfaceLayer

One layer of a surface: maps of your own, a game material's layer ("game", "layer") with maps of yours on top, or the name of another layer of this surface.

Type: [surfacePart](#surfacepart) or object

## surfacePart

Type: `"side"` \| `"top"` \| `"bottom"` \| `"edge"` \| `"edgeTop"` \| `"noise"`

## surfacePng

A PNG in the mod's folder, a power of two on both sides, 4 to 16384 (above 4096 warns). Pattern `^[^/\\].*\.[pP][nN][gG]$`. A file that must exist.

Type: string

## surfaceValue

A PNG (its red channel) or a value 0 to 1.

Type: [surfacePng](#surfacepng) or number

## talent

A node: in the game's own tree with game, or in a talent tree. It works for as long as a character has it.

| Key | Type | Required | Notes |
|---|---|---|---|
| `characterLevel` | integer |  | In a tree: the character level needed. min 0 |
| `column` | integer |  | min 0 max 31 |
| `cost` | integer |  | Points per level (default 1). min 0 |
| `description` | string |  | Default: what modifies says. |
| `game` | object |  | A place in the game's own tree: its screen draws it, its skill points pay for it. |
| `icon` | string |  | A PNG in the mod's folder. Pattern `\.[pP][nN][gG]$`. |
| `keeps` | [statusRef](#statusref) |  | A status they have for as long as they have the talent. |
| `maxLevel` | integer |  | Levels (default 1). The game's tree keeps at most 7. min 1 max 99 |
| `modifies` | [modifies](#status) |  | Stats changed, per level. |
| `name` | string | yes | min length 1 |
| `onHit` | [hits](#hits) |  |  |
| `onHitTaken` | [hits](#hits) |  |  |
| `onKill` | [hits](#hits) |  |  |
| `onStart` | [effects](#effects) |  | On them when it starts to work: at the unlock and at each join. |
| `pointsSpent` | integer |  | In a tree: points spent in it first. min 0 |
| `requireAll` | boolean |  | In a tree: all of requires, not any one. |
| `requires` | array of string |  | In a tree: its node names. In the game's tree: talents of this mod by name, or game nodes by 0x id. |
| `row` | integer |  | min 0 max 31 |
| `texts` | [texts](#texts) |  |  |
| `unlocks` | [ref](#ref) |  | An ability only those with this talent can cast. |
| `was` | [name](#name) |  |  |

## talentTree

A whole tree on Kiln's screen in the game's look. Kiln keeps each character's unlocks with the character.

| Key | Type | Required | Notes |
|---|---|---|---|
| `description` | string |  |  |
| `key` | string |  | min length 1 |
| `menu` | string |  | Its pause-menu entry. Default: name. min length 1 |
| `name` | string | yes | min length 1 |
| `nodes` | object | yes | Node name -> a talent, inline or by name. Keep the names: saves hold them. |
| `points` | object |  | Where its points come from (default 1, and 1 more per character level). |
| `respec` | boolean |  | Everything can be given back for free (default). |
| `was` | [name](#name) |  |  |

## taming

A taming: its creatures, its steps (the last one tames), how close, the timeouts, the refund policy and the pet a tame makes.

| Key | Type | Required | Notes |
|---|---|---|---|
| `comment` | string |  |  |
| `creatures` | array of string or [creature](#creature) | yes | Each named as a pet's creature is: a game creature by its creatures registry id (game:enemy_wildbeast_wolf_earlygame; a trailing * matches a prefix of game ids), a creature block of this mod (by name) or of another ("other-mod:name"), or one written here. min items 1 |
| `holdRefundsSeconds` | number |  | With refundOnFail or escrow: seconds Kiln holds a refund for an owner who left, and gives it when the same character is in game again in this world (default 0: no hold). min 0 max 86400 |
| `inactivitySeconds` | number |  | Seconds of simulation without an applied step before the attempt expires (default 30). min 1 max 300 |
| `maxAttemptSeconds` | number |  | The longest an attempt lasts, at least inactivitySeconds (default 300). min 1 max 3600 |
| `pet` | [ref](#ref) or [pet](#pet) |  | The pet a tame makes: a pet block of this mod (by name) or of another ("other-mod:name"), or one written here. None: no pet. |
| `rangeMeters` | number |  | How close the player must be (default 3). min 1 max 8 |
| `refund` | `"nonRefundable"` \| `"refundOnFail"` \| `"escrow"` |  | What happens to paid steps when the attempt ends without a tame (default nonRefundable). |
| `removeTarget` | boolean |  | With a pet: the tamed wild body is removed (default true). |
| `requireThresholdUntilCommit` | boolean |  | The latest weaken threshold holds until the tame (default true). |
| `steps` | array of [tamingStep](#tamingstep) | yes | The steps, in order. min items 1 max items 64 |
| `summonPet` | boolean |  | With a pet: the new pet is summoned at once (default true). |
| `was` | string |  | The name before a rename: the id comes from the oldest name. Pattern `^[A-Za-z0-9_.-]+$`. |

## tamingStep

One step: feed (item, count), weaken (maxHealthFraction), tool (item, wear, allowBreak) or native (steps).

| Key | Type | Required | Notes |
|---|---|---|---|
| `allowBreak` | boolean |  | tool: the use may break the tool (default false). |
| `count` | integer |  | feed: how many of a plain stack item (default 1). min 1 max 999 |
| `item` | [itemRef](#itemref) |  |  |
| `kind` | `"feed"` \| `"weaken"` \| `"tool"` \| `"native"` | yes |  |
| `maxHealthFraction` | number |  | weaken: the target's health is at most this share of its maximum. max 1 |
| `steps` | integer |  | native: how many of the game's own steps (default 1). min 1 max 255 |
| `wear` | integer |  | tool: durability one use takes off the selected gear item (default 1). min 0 max 32767 |

## terrainBrush

| Key | Type | Required | Notes |
|---|---|---|---|
| `description` | string |  | max length 16384 |
| `identity` | [identity](#identity) |  |  |
| `name` | string | yes | min length 1 max length 1024 |
| `radius` | number | yes | min 0.25 max 8 |
| `shape` | `"sphere"` |  |  |
| `was` | [name](#name) |  |  |

## terrainMaterial

A new terrain material: it starts from a game terrain material and looks like one.

| Key | Type | Required | Notes |
|---|---|---|---|
| `comment` | string |  |  |
| `description` | string |  |  |
| `flatten` | boolean |  | The game's flatten tool works on it. Default: like's. |
| `icon` | string |  | The item's picture: a PNG in the mod's folder, or item:<name>. Default: the game's stone's. min length 1 |
| `like` | string |  | The game terrain material it starts from: a GameMaterials Terrain name or Cell<1..127>. Its strength, loot, sounds, friction and buffs come along. Default TerrainStone. min length 1 |
| `look` | string |  | The game terrain material whose look it takes. Default: like's. min length 1 |
| `name` | string | yes | What players read: its item's name when it's placeable. min length 1 |
| `placeable` | boolean |  | It has an item the game's terrain shapes place, and digging gives it back. Default false: only found and dug, as the game's ores. |
| `recipe` | [recipe](#recipe) |  | How its item is made; needs placeable. |
| `sliding` | boolean |  | Feet slide on it, as on ice. Default: like's. |
| `strength` | [strengthRef](#strengthref) |  |  |
| `was` | string |  | The block's old name, after a rename: the material's id comes from it, so its cells stay in every world. |

## terrainToolAction

| Key | Type | Required | Notes |
|---|---|---|---|
| `mode` | `"remove"` \| `"add"` | yes |  |
| `removeMaterials` | array of integer |  |  |
| `terrainOnly` | `true` |  |  |

## textPlace

A rectangle on a placed thing where text stands, flat on its surface (TextPlace). Kiln keeps the text with the world and shows it to every player with Kiln 1.0.

| Key | Type | Required | Notes |
|---|---|---|---|
| `align` | `"left"` \| `"center"` \| `"right"` |  | Where the lines stand (default center). |
| `at` | array of number | yes | The rectangle's centre in metres from the model's origin: x right, y up, z to its front. min items 3 max items 3 |
| `color` | string |  | The paint, #rrggbb or #rrggbbaa (default: by surfaceBrightness, #2a1a10, a dark brown, or below 0.35 #e8dcc0, a light cream). Pattern `^#([0-9a-fA-F]{6}\|[0-9a-fA-F]{8})$`. |
| `depthBias` | number |  | Metres rough wood may stick out in front of the rectangle without hiding the text (default 0.05). min 0 max 1000 |
| `facing` | array of number |  | The direction the text faces, to its reader (default [0, 0, 1], the model's front). min items 3 max items 3 |
| `font` | `"default"` \| `"game"` \| `"gameBold"` \| `"gameItalic"` \| `"gameBoldItalic"` |  | The letters (default game). |
| `formatting` | boolean |  | Players and mods can format the text with tags: [b], [i], [color=#rrggbb], and [left], [center] or [right] at the start of a line (default true); false: tags are letters like any other. |
| `glows` | boolean |  | It shines by itself, also at night (default false: as light or dark as what it stands on). |
| `height` | number | yes | Metres from top to bottom. max 65536 |
| `letterSize` | number |  | The largest letters, in metres (default: as large as the lines fit in the height). max 65536 |
| `lines` | integer |  | How many lines there can be (default 3). min 1 max 65535 |
| `maxLetters` | integer |  | How many letters a text can have, tags not counted (default 80; tried up to 500). min 1 max 16000 |
| `name` | string |  | Its name in this block (default "text"); the world's save keeps the text under it. Pattern `^[a-z0-9_-]{1,32}$`. |
| `nightBrightness` | number |  | How bright the letters stay in the dark so that they can still be read (default 0.35; 0: as dark as what they stand on). min 0 max 1 |
| `seenFrom` | number |  | Metres from which players see it (default 24; tried up to 64). |
| `smallestLetters` | number |  | The smallest letters, in metres: a long text shrinks to this before it is cut (default 0.02). max 65536 |
| `surfaceBrightness` | number |  | How bright its surface is in daylight (default 0.45, brown wood; 0.8 for white plaster). min 0.0625 max 1 |
| `up` | array of number |  | Where the top of a letter points (default [0, 1, 0]). min items 3 max items 3 |
| `width` | number | yes | Metres across. max 65536 |
| `wrap` | boolean |  | A line too long goes on in the next (default true); false: it shrinks. |
| `writers` | `"builders"` \| `"everyone"` |  | Who may write in the text window (default builders: whoever may build there). |

## textPlaces

Places on it where text stands that players or the mod write while the game runs (since 1.0).

Type: array of [textPlace](#textplace)

## texts

Texts per language (en, de, pt-BR, ...).

Type: object

## tool

What a tool does: what it is for, and how well. Each class takes the fields it has a number for.

| Key | Type | Required | Notes |
|---|---|---|---|
| `breaksInto` | [itemRef](#itemref) |  | What it becomes when its durability runs out: a game item or an item of this mod. A torch, or a tool with enhancement slots. |
| `durability` | number |  | Seconds a torch burns while held, the tooltip's Duration (600). Only a torch. max 2147483647 |
| `fishing` | object |  | A fishing rod's pull and stamina. |
| `harvests` | `"wood"` \| `"stone"` \| `"rake"` \| `"sieve"` \| `"glider"` \| `"grappling-hook"` \| `"fishing-rod"` \| `"torch"` | yes | wood: an axe. stone: a pickaxe, for stone and metal, and it digs. rake: flattens the ground. sieve: the mining sieve. glider, grappling-hook, fishing-rod, torch: the game's. |
| `power` | integer |  | How hard it bites: an axe's wood damage, a pickaxe's or a sieve's stone damage (the rest scales along), a rake's flattening strength (the game's: 500, 1000). |
| `range` | number |  | Metres: how far a rake flattens around where it aims (3), how far a grappling hook reaches (13.5). max 32 |
| `staminaCost` | integer |  | Stamina each use costs; the tooltip follows. Not for a fishing rod or a torch. min 0 |
| `wearPerDebit` | integer |  | What each of the game's wear debits costs the tool's durability (1: the game's own; 0: it does not wear). Per debit, not per swing. A tool with enhancement slots (an axe, a pickaxe, a sieve). Set where the world runs. Needs items.tool_wear_debit. min 0 max 32767 |

## toolMaterialPool

| Key | Type | Required | Notes |
|---|---|---|---|
| `entries` | array of object | yes | min items 1 max items 64 |
| `name` | string | yes | min length 1 max length 1024 |
| `was` | [name](#name) |  |  |

## trigger

A state entered, an action started, or a consumable eaten, driving effects on the player. Runs on the server world.

| Key | Type | Required | Notes |
|---|---|---|---|
| `cooldown` | number |  | Seconds, per player. min 0 |
| `do` | [effects](#effects) |  |  |
| `item` | [itemRef](#itemref) |  | Only with this item: what an action uses, what is eaten, or for a state what is in hand or worn. |
| `on` | [state](#state) | yes |  |
| `onEnd` | [effects](#effects) |  | When they leave the state. A state only. |
| `stop` | boolean |  | Stops the action, or the eating. |
| `unless` | [states](#states) |  | Not while the player is in any of these. |
| `was` | [name](#name) |  |  |
| `when` | [states](#states) |  | Only while the player is in one of these. |

## tweak

Game fields this block does not cover, by the path a data pack writes, set on what it makes. They win over what the block sets.

Type: object

## uiAction

What a button or a key does: exactly one of command, toggle, set, castAbility, applyEffect, openWindow, closeWindow, toggleWindow, toast (a command may add commandTarget). Runs on the player's game, never on a dedicated server.

| Key | Type | Required | Notes |
|---|---|---|---|
| `applyEffect` | [effectRef](#effectref) |  | Applies an effect to the player, through a hidden ability named ui-apply.<name>. The server needs the mod. |
| `castAbility` | [ref](#ref) |  | Asks the server to cast an ability of this mod (or "other-mod:name"), as its key would. The server needs the mod. |
| `closeWindow` | [ref](#ref) |  | Closes a window block. |
| `command` | string |  | A command line of this game's command registry, as the console runs it: as the host's own character when this game hosts the world, else as the console. It does not reach a server this game joined, unless commandTarget is server. min length 1 max length 256 |
| `commandTarget` | `"local"` \| `"server"` |  | Where the command runs: local (the default) as above, or server: on the server this game joined (or hosts), as this game's player there, with that player's rights. Only with command. A server without Kiln's kiln:ui-command runs nothing (a toast says so). |
| `openWindow` | [ref](#ref) |  | Opens a window block of this mod (or "other-mod:name"). |
| `set` | [uiSet](#uiset) |  |  |
| `toast` | [uiText](#uitext) |  | A short message in the corner of the screen. |
| `toggle` | [uiBind](#uibind) |  | Flips a true/false config entry. |
| `toggleWindow` | [ref](#ref) |  | Opens a window block when it is closed, closes it when it is open (since 0.2.0-dev.31). A key fires while a mod's window has the input (not while its text field has the keyboard), so it also closes the window; whileCapturing only adds firing over the Kiln menu. |

## uiBind

A value: state.<key> (the window's state), mod.<id> (the mod's own data), world.local.<name> / world.server.<name> (live game values), stats.<mod>/<id>, or game.<name> (fps, frameMs, state, inGame, screen, menuTab, language, clock) or config.<path> of this mod's config (config.<config id>/<path> when two configs have the path).

Type: string

## uiColor

#rrggbb, #rrggbbaa, or white, black, gray, red, green, yellow, orange, cyan.

Type: string

## uiColumn

| Key | Type | Required | Notes |
|---|---|---|---|
| `cell` | [uiText](#uitext) | yes | A template over the row's fields: {row.<field>}. |
| `id` | string | yes | The row's id, unique in the window (nested rows included). Pattern `^[a-z][a-z0-9_-]{0,63}$`. |
| `label` | [uiText](#uitext) | yes |  |

## uiField

| Key | Type | Required | Notes |
|---|---|---|---|
| `id` | string | yes | The row's id, unique in the window (nested rows included). Pattern `^[a-z][a-z0-9_-]{0,63}$`. |
| `type` | `"bool"` \| `"int64"` \| `"uInt64"` \| `"decimal"` \| `"float64"` \| `"string"` | yes |  |

## uiKeyContext

When the key fires: only while the value named in "of" equals "is". Keys that follow one value and wait for different values can never fire together, so the Keys page does not show them as sharing a key. While the value cannot be read the key does not fire. A key that types fires in play only: for one of the game's screens it needs onGameScreens too. Since 1.0.

| Key | Type | Required | Notes |
|---|---|---|---|
| `is` | boolean \| number \| string | yes | What it has to be: true or false, a number, or a text; one of its names for game.screen, game.menuTab, game.state, game.language and an enum entry. |
| `of` | [uiBind](#uibind) | yes | The value's name, any single value but a window's state, a row's or a node's: game.screen, game.menuTab, game.state, game.inGame, config.<path>, mod.<id>, world.local.<name>. |

## uiMenu

An entry in the game's pause menu and/or main menu that opens the window.

| Key | Type | Required | Notes |
|---|---|---|---|
| `in` | `"pause"` \| `"main"` \| `"both"` |  | Default pause. |
| `order` | integer |  | Lower first. Kiln's own Mods entry has 1000. |
| `text` | [uiText](#uitext) | yes |  |

## uiRow

One line of a window. "type" says which: text, value, toggle, slider, choice, separator, button, and (since 0.2.0-dev.31) input, table, tabs, tree, image.

Type: [uiRowText](#uirowtext) or [uiRowValue](#uirowvalue) or [uiRowToggle](#uirowtoggle) or [uiRowSlider](#uirowslider) or [uiRowChoice](#uirowchoice) or [uiRowSeparator](#uirowseparator) or [uiRowButton](#uirowbutton) or [uiRowInput](#uirowinput) or [uiRowTable](#uirowtable) or [uiRowTabs](#uirowtabs) or [uiRowTree](#uirowtree) or [uiRowImage](#uirowimage)

## uiRowButton

A button that runs an action.

| Key | Type | Required | Notes |
|---|---|---|---|
| `does` | [uiAction](#uiaction) | yes |  |
| `label` | [uiText](#uitext) | yes |  |
| `sameLine` | boolean |  | On the same line as the row before it. |
| `tooltip` | [uiText](#uitext) |  | Shown while the pointer rests on the row's widget. May show values like a text row does. |
| `type` | `"button"` | yes |  |
| `when` | [uiWhen](#uiwhen) |  |  |

## uiRowChoice

A drop-down on an enum config entry, with its options.

| Key | Type | Required | Notes |
|---|---|---|---|
| `bind` | [uiBind](#uibind) | yes |  |
| `label` | [uiText](#uitext) | yes |  |
| `sameLine` | boolean |  | On the same line as the row before it. |
| `tooltip` | [uiText](#uitext) |  | Shown while the pointer rests on the row's widget. May show values like a text row does. |
| `type` | `"choice"` | yes |  |
| `when` | [uiWhen](#uiwhen) |  |  |

## uiRowImage

A PNG of the mod's folder (since 0.2.0-dev.31): at most 8 MiB and 2048 x 2048; 8 pictures and 32 MiB of pixels per mod.

| Key | Type | Required | Notes |
|---|---|---|---|
| `asset` | string | yes | A relative path in the mod's folder, no "..". A file that must exist. |
| `does` | [uiAction](#uiaction) |  |  |
| `height` | number |  | min 0 max 4096 |
| `id` | string | yes | The row's id, unique in the window (nested rows included); not r followed by digits (an older row's place). Pattern `^(?!r[0-9]+$)[a-z][a-z0-9_-]{0,63}$`. |
| `sameLine` | boolean |  | On the same line as the row before it. |
| `tooltip` | [uiText](#uitext) |  | Shown while the pointer rests on the row's widget. May show values like a text row does. |
| `type` | `"image"` | yes |  |
| `when` | [uiWhen](#uiwhen) |  |  |
| `width` | number |  | min 0 max 4096 |

## uiRowInput

A text field (since 0.2.0-dev.31) on a text config entry or a string state entry: a draft until Enter (or, with commit blur, leaving the field) writes it; Escape puts the old text back. Only in an interactive window or a screen.

| Key | Type | Required | Notes |
|---|---|---|---|
| `bind` | [uiBind](#uibind) | yes |  |
| `commit` | `"blur"` \| `"enter"` |  | blur (default): Enter or leaving the field writes it. enter: only Enter. |
| `id` | string | yes | The row's id, unique in the window (nested rows included); not r followed by digits (an older row's place). Pattern `^(?!r[0-9]+$)[a-z][a-z0-9_-]{0,63}$`. |
| `label` | [uiText](#uitext) | yes |  |
| `maxBytes` | integer |  | At most this many UTF-8 bytes. Default 256. min 2 max 4096 |
| `multiline` | boolean |  | Several lines; Enter is a new line (commit blur). |
| `sameLine` | boolean |  | On the same line as the row before it. |
| `secret` | boolean |  | A masked field (mod API 0.2.30): only on a string state entry (state is never saved), never with multiline. A Kiln that cannot mask refuses the row at load. |
| `tooltip` | [uiText](#uitext) |  | Shown while the pointer rests on the row's widget. May show values like a text row does. |
| `type` | `"input"` | yes |  |
| `when` | [uiWhen](#uiwhen) |  |  |

## uiRowSeparator

A line, with a heading when it has text.

| Key | Type | Required | Notes |
|---|---|---|---|
| `sameLine` | boolean |  | On the same line as the row before it. |
| `text` | [uiText](#uitext) |  |  |
| `tooltip` | [uiText](#uitext) |  | Shown while the pointer rests on the row's widget. May show values like a text row does. |
| `type` | `"separator"` | yes |  |
| `when` | [uiWhen](#uiwhen) |  |  |

## uiRowSlider

A slider on a whole-number or decimal config entry. A drag writes the config once it rests for a moment.

| Key | Type | Required | Notes |
|---|---|---|---|
| `bind` | [uiBind](#uibind) | yes |  |
| `label` | [uiText](#uitext) | yes |  |
| `max` | number |  |  |
| `min` | number |  | Default: the entry's own range, which it must have when min and max are left out. |
| `sameLine` | boolean |  | On the same line as the row before it. |
| `tooltip` | [uiText](#uitext) |  | Shown while the pointer rests on the row's widget. May show values like a text row does. |
| `type` | `"slider"` | yes |  |
| `when` | [uiWhen](#uiwhen) |  |  |

## uiRowTable

A table (since 0.2.0-dev.31) of world.local.inventory or a mod's own rows source (mod.<id>), in the source's order, told apart by key.

| Key | Type | Required | Notes |
|---|---|---|---|
| `columns` | array of [uiColumn](#uicolumn) | yes | min items 1 max items 16 |
| `id` | string | yes | The row's id, unique in the window (nested rows included); not r followed by digits (an older row's place). Pattern `^(?!r[0-9]+$)[a-z][a-z0-9_-]{0,63}$`. |
| `items` | string | yes | Pattern `^(world\.local\.inventory\|mod\.[a-z][a-z0-9_-]{0,63})$`. |
| `maxRows` | integer |  | Default 128; a source with more shows a notice. min 1 max 512 |
| `sameLine` | boolean |  | On the same line as the row before it. |
| `selected` | string |  | A string state entry that holds the selected row's key. Pattern `^state\.[a-z][a-z0-9_-]{0,63}$`. |
| `tooltip` | [uiText](#uitext) |  | Shown while the pointer rests on the row's widget. May show values like a text row does. |
| `type` | `"table"` | yes |  |
| `when` | [uiWhen](#uiwhen) |  |  |

## uiRowTabs

Tabs (since 0.2.0-dev.31), each with its own rows.

| Key | Type | Required | Notes |
|---|---|---|---|
| `id` | string | yes | The row's id, unique in the window (nested rows included); not r followed by digits (an older row's place). Pattern `^(?!r[0-9]+$)[a-z][a-z0-9_-]{0,63}$`. |
| `sameLine` | boolean |  | On the same line as the row before it. |
| `selected` | string |  | A string state entry that holds the selected tab's id. Pattern `^state\.[a-z][a-z0-9_-]{0,63}$`. |
| `tabs` | array of [uiTab](#uitab) | yes | min items 1 max items 16 |
| `tooltip` | [uiText](#uitext) |  | Shown while the pointer rests on the row's widget. May show values like a text row does. |
| `type` | `"tabs"` | yes |  |
| `when` | [uiWhen](#uiwhen) |  |  |

## uiRowText

A line of text. {game.fps:0} and {config.clock.scale:0.00} in it show a value (refreshed at the window's pace); {{ and }} are braces.

| Key | Type | Required | Notes |
|---|---|---|---|
| `color` | [uiColor](#uicolor) |  |  |
| `sameLine` | boolean |  | On the same line as the row before it. |
| `text` | [uiText](#uitext) | yes |  |
| `tooltip` | [uiText](#uitext) |  | Shown while the pointer rests on the row's widget. May show values like a text row does. |
| `type` | `"text"` | yes |  |
| `when` | [uiWhen](#uiwhen) |  |  |
| `wrap` | boolean |  | Break long text at the window's edge. The overlay's wrapped text has no colour: not with color. |

## uiRowToggle

A checkbox on a true/false config entry. A click writes the config.

| Key | Type | Required | Notes |
|---|---|---|---|
| `bind` | [uiBind](#uibind) | yes |  |
| `label` | [uiText](#uitext) | yes |  |
| `sameLine` | boolean |  | On the same line as the row before it. |
| `tooltip` | [uiText](#uitext) |  | Shown while the pointer rests on the row's widget. May show values like a text row does. |
| `type` | `"toggle"` | yes |  |
| `when` | [uiWhen](#uiwhen) |  |  |

## uiRowTree

A tree (since 0.2.0-dev.31): a mod's own tree source (nodes) or one written here (roots).

| Key | Type | Required | Notes |
|---|---|---|---|
| `expanded` | string |  | A stringSet state entry that holds the open branches. Pattern `^state\.[a-z][a-z0-9_-]{0,63}$`. |
| `fields` | array of [uiField](#uifield) |  |  |
| `id` | string | yes | The row's id, unique in the window (nested rows included); not r followed by digits (an older row's place). Pattern `^(?!r[0-9]+$)[a-z][a-z0-9_-]{0,63}$`. |
| `nodeRows` | array of [uiRowText](#uirowtext) or [uiRowValue](#uirowvalue) |  | max items 8 |
| `nodes` | string |  | Pattern `^mod\.[a-z][a-z0-9_-]{0,63}$`. |
| `roots` | array of [uiTreeNode](#uitreenode) |  | min items 1 |
| `sameLine` | boolean |  | On the same line as the row before it. |
| `selected` | string |  | A string state entry that holds the selected node's key. Pattern `^state\.[a-z][a-z0-9_-]{0,63}$`. |
| `tooltip` | [uiText](#uitext) |  | Shown while the pointer rests on the row's widget. May show values like a text row does. |
| `type` | `"tree"` | yes |  |
| `when` | [uiWhen](#uiwhen) |  |  |

## uiRowValue

A label and a value that cannot be edited here: Label: value.

| Key | Type | Required | Notes |
|---|---|---|---|
| `bind` | [uiBind](#uibind) | yes |  |
| `format` | string |  | How a number shows ("0", "0.00", "#,##0") or a true/false ("yes\|no"). min length 1 |
| `label` | [uiText](#uitext) | yes |  |
| `sameLine` | boolean |  | On the same line as the row before it. |
| `tooltip` | [uiText](#uitext) |  | Shown while the pointer rests on the row's widget. May show values like a text row does. |
| `type` | `"value"` | yes |  |
| `when` | [uiWhen](#uiwhen) |  |  |

## uiScalar

A field value: true/false, a number (whole numbers read exactly), or a string (also for an int64 or decimal field, written exactly).

Type: boolean or number or string

## uiSet

A config entry and the value to give it: true or false, a number in its range, or an option of an enum.

| Key | Type | Required | Notes |
|---|---|---|---|
| `bind` | [uiBind](#uibind) | yes |  |
| `to` | boolean \| number \| string | yes |  |

## uiStateDefinition

A window's state entry (since 0.2.0-dev.31). int64 and decimal numbers are strings ("12", "1.5").

Type: object

## uiTab

| Key | Type | Required | Notes |
|---|---|---|---|
| `id` | string | yes | The row's id, unique in the window (nested rows included). Pattern `^[a-z][a-z0-9_-]{0,63}$`. |
| `label` | [uiText](#uitext) | yes |  |
| `rows` | array of [uiRow](#uirow) | yes | min items 1 |
| `when` | [uiWhen](#uiwhen) |  |  |

## uiText

A text: plain, or one per language ({ "en": "Save", "de": "Speichern" }, "*" for every other language). The game's language picks it: the exact key ("pt-br"), the primary language ("pt"), then "en", then "*".

Type: string or object

## uiTreeNode

| Key | Type | Required | Notes |
|---|---|---|---|
| `children` | array of [uiTreeNode](#uitreenode) |  |  |
| `key` | string | yes | Pattern `^[A-Za-z0-9._:-]{1,128}$`. |
| `label` | [uiText](#uitext) | yes |  |
| `values` | object |  |  |

## uiWhen

Shown only while this is true: a name (game.inGame, config.clock.show: true, not 0, not empty), !name, or name == value with == != < <= > >=, joined with &&. Examples: "game.inGame", "!game.inGame", "game.screen == InGame", "game.fps < 30 && config.hud.on". min length 1

Type: string

## upgradeAction

A rarity upgrade as what a use does (UpgradeAction): one step of a rarity upgrade rule, paid by the player, on the server.

| Key | Type | Required | Notes |
|---|---|---|---|
| `range` | number |  | How far from it, in metres, a player may stand when they pick an item in the choose window (default 6). min 1 max 64 |
| `rule` | string | yes | The rarity upgrade it runs: a rarityUpgrades block of this mod by name, or "other-mod:name". min length 1 Pattern `\S`. |
| `target` | `"held"` \| `"choose"` |  | held (default): the item in the player's hand, for every player; choose: a window lists the player's gear with each next step's cost and chance (Kiln players; others get held). |

## upgradeNeeds

Item -> count: a game item, an item of this mod by its block name, or "other-mod:name". Taken from the player's bag and their base's crafting stock.

Type: object

## upgradeStep

One step of a rarity upgrade: what reaching its rarity costs and how likely it is.

| Key | Type | Required | Notes |
|---|---|---|---|
| `chance` | number |  | How likely the step is to succeed (default 1). The server rolls it. min 0 max 1 |
| `cost` | object |  | The items it costs, by name (as in items; plain items such as materials, never gear or a gem), each 1 to 100000. Left out: free. |
| `levelScale` | number |  | The cost grows with the item's level: count x (1 + levelScale x (level - 1)), rounded up (default 0). min 0 max 1000 |
| `onFail` | `"keepItemLoseCost"` \| `"keepItemKeepCost"` \| `"downgrade"` |  | What a failed roll costs (default keepItemLoseCost: the item stays, the cost is spent; downgrade: the cost is spent and the item drops one rarity). |
| `unlock` | boolean |  | The new enhancement slot comes unlocked (one level, one more perk acting) instead of waiting for the workbench (default false). |

## vfx

A VFX and where it shows: a VFX block of this mod by name, "other-mod:name", or "game:<name>" for one of the game's (a template that carries it, a sequence that plays it, or a GUID). A new VFX needs "clients": "mod".

Type: [ref](#ref) or object

## villagerCombat

One villager combat block: the villagers, the move sets their graph gets, the brain they fight with.

| Key | Type | Required | Notes |
|---|---|---|---|
| `brain` | `"companion"` \| `"vukah"` \| `"scavenger"` \| `"heavy"` |  | The tuning premade (AIs.*) of his enemy brain. Default "companion". |
| `format` | `1` |  |  |
| `styles` | array of `"unarmed"` \| `"swordAndShield"` \| `"greatsword"` \| `"hammer"` \| `"dualDaggers"` |  | The player's melee move sets his graph gets. Default ["swordAndShield"]. min items 1 |
| `villagers` | array of string | yes | A game villager on the player's skeleton (game:townsfolk_male_villager_01_gunthergaleforth) or an NPC block cloned from one (mod:originalBlockName, using was after a rename). min items 1 |

## visual

What an item looks like. Empty: its starter's look.

| Key | Type | Required | Notes |
|---|---|---|---|
| `animated` | [animatedModel](#animatedmodel) |  |  |
| `carry` | `"None"` \| `"SingleAndShield"` \| `"SingleNoShield"` \| `"DualWield"` \| `"TwoHanded"` \| `"Bow"` \| `"Staff"` \| `"Wand"` \| `"GreatSword"` |  | How the item is carried: the pose a player takes with it, as with the game's weapons of that family. Default: the starter's. On a potion or food with a model of your own, it also puts that model in the hand. |
| `dropped` | [itemRef](#itemref) |  | An item whose model this shows lying on the ground. |
| `icon` | string |  | The icon alone: item:<name>, or a PNG in the mod's folder. A PNG asks nothing more of players' games: with clients "kiln" a player without the mod sees like's icon, or the starter's. |
| `like` | [itemRef](#itemref) |  | An item whose whole look this takes: held or worn model, dropped model, collection model and icon. A glider like another glider has its wing too (since 1.0). |
| `model` | string |  | The model alone: item:<name>, or the GUID of a model your assets/assets.json serves (then clients "mod"). A potion or food with a GUID here and a "carry" shows it in the right hand too ("None": held plainly); without "carry" the hand stays as it was. Every other item keeps its starter's held model, and a glider its wing (that is animated). |
| `tint` | string |  | The colour of the parts the game lets you tint. Pattern `^#[0-9a-fA-F]{6}$`. |
| `vfx` | [vfx](#vfx) |  | An effect on the held model or placed prop. Since 0.2.0-dev.33.42 held models follow the starter's hand or arm. Both daggers light up unless slot is leftHand or rightHand. Set offset to [0, 0, 0] for the origin. Each lit hand takes tint, size and parameters. For worn armor use look.vfx. Armor loads without this effect and warns once. |

## visualRef

A look: inline, or a block of looks by name.

Type: [ref](#ref) or [visual](#visual)

## wand

| Key | Type | Required | Notes |
|---|---|---|---|
| `class` | [weaponClassRef](#weaponclassref) |  |  |
| `description` | string |  |  |
| `heavy` | [wandAttack](#wandattack) |  | Default: the primary again. Its damage is exactly what it says. |
| `itemClass` | [itemClass](#itemclass) |  |  |
| `loot` | [loot](#loot) |  |  |
| `name` | string | yes | min length 1 |
| `onHit` | [hits](#hits) |  |  |
| `onKill` | [hits](#hits) |  |  |
| `perks` | [perks](#perks) |  |  |
| `primary` | [wandAttack](#wandattack) | yes | Its main damage is the wand's power: the tooltip's number, and what perks and stats scale. |
| `recipe` | [recipe](#recipe) |  |  |
| `source` | string |  | Where to get it, in the tooltip. Not given: nothing. |
| `special` | [wandAttack](#wandattack) |  | Once a player has the game's skill for it. Default: the primary again. Its damage is exactly what it says. |
| `stats` | [weaponStatsRef](#weaponstatsref) |  |  |
| `tweak` | [tweak](#tweak) |  |  |
| `visual` | [visualRef](#visualref) |  |  |
| `was` | [name](#name) |  |  |

## wandAttack

One of a wand's attacks: how it is cast and what it sends.

| Key | Type | Required | Notes |
|---|---|---|---|
| `cast` | [cast](#cast) | yes | The mana it costs and when it leaves the wand. animation is a staff's: a wand's motion is moves. |
| `delivery` | [delivery](#delivery) | yes |  |
| `moves` | `"bolt"` \| `"heavy"` \| `"special"` \| `"spread"` or object |  | The motion. Default: the attack slot's own. An object changes it: like (a premade; default the slot's own), animation, hitAt (the release, as cast.releaseAt). |
| `multishot` | integer |  | Projectiles each of the motion's shots sends, splitting the attack's damage between them as the game's spread wands do. The Multishot row shows the extra ones. Default 1. min 1 max 255 |
| `onCast` | [effects](#effects) |  | On the caster, the moment it leaves the staff. |

## weapon

| Key | Type | Required | Notes |
|---|---|---|---|
| `class` | [weaponClassRef](#weaponclassref) | yes |  |
| `description` | string |  |  |
| `itemClass` | [itemClass](#itemclass) |  |  |
| `loot` | [loot](#loot) |  |  |
| `moves` | [weaponMoves](#weaponmoves) |  |  |
| `name` | string | yes | min length 1 |
| `onHit` | [hits](#hits) |  | What every hit the wielder lands does to the target, while it is in hand, with no unlock. |
| `onKill` | [hits](#hits) |  | What a hit that kills does to what it killed, while it is in hand. |
| `perks` | [perks](#perks) |  |  |
| `recipe` | [recipe](#recipe) |  |  |
| `source` | string |  | Where to get it, in the tooltip. Not given: nothing. |
| `stats` | [weaponStatsRef](#weaponstatsref) |  |  |
| `tweak` | [tweak](#tweak) |  |  |
| `visual` | [visualRef](#visualref) |  |  |
| `was` | [name](#name) |  |  |

## weaponClass

Your own class of weapon. It brings its look, stats and perks to the weapons of the class.

| Key | Type | Required | Notes |
|---|---|---|---|
| `like` | `"sword"` \| `"axe"` \| `"mace"` \| `"greatsword"` \| `"greataxe"` \| `"hammer"` \| `"daggers"` \| `"bow"` \| `"staff"` \| `"shield"` \| `"wand"` | yes | The premade it starts from. |
| `perks` | [perks](#perks) |  |  |
| `stats` | [weaponStatsRef](#weaponstatsref) |  |  |
| `visual` | [visualRef](#visualref) |  |  |

## weaponClassRef

How it is held and swung: a premade, a block of weaponClasses by name, or your own.

Type: `"sword"` \| `"axe"` \| `"mace"` \| `"greatsword"` \| `"greataxe"` \| `"hammer"` \| `"daggers"` \| `"bow"` \| `"staff"` \| `"shield"` \| `"wand"` or [ref](#ref) or [weaponClass](#weaponclass)

## weaponMoves

What its attack slots play, slot by slot; a slot left out keeps its class's. A slot the class does not have is refused.

| Key | Type | Required | Notes |
|---|---|---|---|
| `block` | [move](#move) |  | No hitAt: a block lands no blow. |
| `dodgeAttack` | [move](#move) |  |  |
| `execution` | [move](#move) |  |  |
| `heavy` | [moveChain](#movechain) |  | The heavy attack on the ground: one move or a chain. |
| `heavyAir` | [move](#move) |  | The heavy attack in the air. Default: primary's first link when primary is given. |
| `jumpAttack` | [move](#move) |  |  |
| `parry` | [move](#move) |  | No hitAt: a parry lands no blow. |
| `plungeAttack` | [move](#move) |  |  |
| `primary` | [moveChain](#movechain) |  | The light attack on the ground: one move, or a chain whose links hand over in turn. |
| `sneakAttack` | [move](#move) |  |  |
| `special` | [move](#move) |  |  |

## weaponStats

A weapon's numbers: the tooltip's, made exactly so.

| Key | Type | Required | Notes |
|---|---|---|---|
| `arrowSpeed` | number |  | A bow's arrow speed, metres per second (the game's: 75 to 100). The Arrow Speed row follows (the share above 75). |
| `attackSpeed` | number |  | How much faster its attacks run, a multiplier of the class's motions (Kiln's action speed); the Attack Speed row shows the class's seconds divided by it. min 0.5 max 10 |
| `block` | number |  | A shield's block strength. min 0 max 1 |
| `bonus` | object |  | What holding it adds, as armor's bonus: the game's equipment program runs for a weapon in hand too. The tooltip row follows. A share (crit-chance-melee) is 0.05 for 5%. |
| `chargeTime` | number |  | A staff's charge time, seconds: a cast charges for the longer of the staff's and the spell's. A Charge Time row shows it. min 0 |
| `damage` | [damage](#damage) |  | The kinds it deals: the shares of the kinds that hurt count; wood, stone and metal are exact. |
| `drawTime` | number |  | A bow's draw time, seconds (the game's: 0.6 and 1.0). The Draw Speed row follows. min 0 |
| `extraArrows` | integer |  | A bow's extra arrows per shot, at no arrow cost, fanned out a little (Kiln's release hook, on the server): the Multishot row shows it. min 0 max 255 |
| `fireTime` | number |  | Seconds a shot or cast takes after the draw or charge (the game's bows: 0.5). No row. min 0 |
| `level` | [level](#level) |  |  |
| `overcharge` | number |  | A share: each hit deals up to this much more, a new roll every hit. A wand's own attacks roll it; melee swings never read it. The Overcharge row follows. Not given on a wand: none. min 0 |
| `parryPower` | number |  | Parry power (the game's two-handed weapons: 0.7, shields: 1.0). The Parry Power row follows. min 0 |
| `power` | integer |  | The tooltip's damage at that level. Default: what the class has, or damage's total. min 0 |
| `rarity` | [rarity](#rarity) |  |  |
| `staminaCost` | integer |  | Stamina each use costs; the tooltip follows. min 0 |

## weaponStatsRef

Type: [ref](#ref) or [weaponStats](#weaponstats)

## window

A window or a screen of rows: text, values, buttons, toggles, sliders, choices and separators. Drawn by each player's game from the mod's own file, so the mod needs "clients": "mod"; on a dedicated server it is checked and kept, and nothing is drawn. What it shows refreshes every "refresh" seconds, not every frame; a closed window costs nothing.

| Key | Type | Required | Notes |
|---|---|---|---|
| `alpha` | number |  | A window: how opaque the background is. min 0 max 1 |
| `autoResize` | boolean |  | A window: it grows and shrinks with its rows. |
| `comment` | string |  |  |
| `dim` | boolean |  | A screen: darken the game behind it (default true). |
| `height` | number |  | Pixels at UI scale 1. 0: a window fits its rows, a screen is 520 high. min 0 max 4096 |
| `interactive` | boolean |  | A window: false gives a panel the player only looks at (default true). |
| `kind` | `"window"` \| `"screen"` |  | window (default): an overlay window the player can drag. screen: a full screen in the game's look, dimming the game, closed by Escape. |
| `menu` | [uiMenu](#uimenu) |  |  |
| `openAtStart` | boolean |  | Open as soon as the game has it. Default: closed until a key, a button or a menu entry opens it. |
| `position` | array of number |  | A window: where its centre is, [x, y] as 0..1 of the screen. min items 2 max items 2 |
| `refresh` | number |  | Seconds between updates of the values and conditions it shows. Default 0.25. min 0.1 max 3600 |
| `rows` | array of [uiRow](#uirow) | yes | min items 1 max items 200 |
| `state` | object |  | The window's own typed state (since 0.2.0-dev.31), bound as state.<key>: kept while the player stays in one world, never saved. |
| `title` | [uiText](#uitext) | yes |  |
| `titleBar` | boolean |  | Default true. |
| `width` | number |  | Pixels at UI scale 1. 0: a window fits its rows, a screen is 720 wide. min 0 max 4096 |

## wornLook

What something looks like on the body: a model of your own or a game item's, what it hides and how the rest of the character fits around it.

| Key | Type | Required | Notes |
|---|---|---|---|
| `animated` | [animatedModel](#animatedmodel) |  | Only for a cosmetic glider: the wing, a skinned model of the mod's own and the graph that moves it. For another glider's wing say like. Since 1.0. |
| `attach` | string |  | A rigid model: a mesh with no skin, on this slot or j<index>; with bones, also one of the bone set's bones by name. Its origin is the joint. min length 1 |
| `bones` | string |  | The bone set this model is weighted to, by its block name (boneSets). Without it: the player's bones only. Since 0.2.0-dev.33.34. |
| `female` | [wornModel](#wornmodel) |  | A second file for a female body, instead of a morph target. |
| `fits` | [fits](#fits) |  |  |
| `hides` | array of [bodyPart](#bodypart) |  | What is not drawn while this is worn. Nothing else is hidden. |
| `hidesRegions` | array of string |  | Regions of the body (bodyRegions) not drawn while this is worn on a body part, hair or a beard: a block of the mod that wrote the look by name, or "mod-id:name". Armor and cosmetics hide none. Since 0.2.0-dev.33.34. |
| `icon` | string |  | A PNG in the mod's folder, or item:<name>. Default: like's icon, or the starter's, which is also what a player without the mod sees in place of a PNG (clients "kiln"). |
| `like` | [itemRef](#itemref) |  | A game item, or an item of this mod, whose whole look this takes. What else the look says wins. |
| `lods` | array of string |  | Coarser files of model, from the next level on. |
| `materials` | object |  | A glTF material's name, or "*" for every one, to a material block's name or a game material's GUID. One it leaves out becomes a block of its own. |
| `model` | [wornModel](#wornmodel) |  | Skinned on the player's skeleton, or a plain mesh with attach. A morph target named Female is the shape on a female body. |
| `pixelSizes` | array of number |  | When each level shows: one per level, 0 first, rising. |
| `variants` | object |  | Whole models for what the character wears or is: "shield", "female+tight". The most specific that applies is drawn, and model otherwise. |
| `vfx` | [vfx](#vfx) |  | An effect on the wearer while this armor or vanity piece is visible. By default it sits on the head, chest, both hands, both knees or both feet. Set slot for one attachment. On a cosmetic glider it is on the wing while the player glides. Since 1.0. |

## wornLookRef

A worn look: inline, or a block of wornLooks by name.

Type: [ref](#ref) or [wornLook](#wornlook)

## wornModel

A .glb or .gltf in the mod's folder, item:<name> for a game item's model, or the GUID of a model the mod's assets.json serves.

Type: string


# Data packs and data files

Wiki: [data packs](https://frostdev.io/kiln/wiki/data-packs), [new items](https://frostdev.io/kiln/wiki/new-items),
[game data](https://frostdev.io/kiln/wiki/game-data), [creatures](https://frostdev.io/kiln/wiki/creatures),
[assets](https://frostdev.io/kiln/wiki/assets). Prefer a pack over code whenever the change is data. `kiln lint` checks them. Data the game reads once at start
(Flame Altars per flame level, experience per level) is not a pack: use a resource patch ([boot.md](boot.md)).

## Where and when
`<mod>/content/*.json`. Applied when the world's registries have loaded (before the save is read), in mod load order,
then file-name order. A pack follows its mod: unload the mod and its pack comes off; edit a file and every pack is
re-applied (checked every ~2 s). Packs apply even when no mod references Kiln.Content.

## Format
```json
{
  "format": 1,
  "items": {
    "Material_T1_Wood_Logs": { "maxStackSize": 1000 },
    "*": { "@where": { "maxStackSize": ">1", "category": "Materials" },
           "maxStackSize": { "mul": 4, "max": 9999, "raiseOnly": true } },
    "Weapon_T1_1H_SwordEpic_01": { "damageSetup.dmgMod": 1.25, "rarity": "Epic" }
  },
  "recipes": {
    "Tool_basic_FishingRod_T0_PK": { "inputs": [ { "item": "Material_T1_Twigs", "count": 1 } ] },
    "Ammo_Arrow_T1_Flint": { "outputs": { "mul": 2 } },
    "*": { "@where": { "output": "Material_T1_Charcoal" }, "craftingDuration": 30 }
  },
  "loot":  { "Material_T1_Wood_Logs": { "stackSizeMin": 5, "stackSizeMax": 20 } },
  "drops": { "*": { "count": { "mul": 2 }, "chance": { "mul": 1.5, "max": 1 } } },
  "options": { "stackGuard": true }
}
```
- **Selectors**: a debug name, an id (`0x2b0cf1d5`), or a case-insensitive glob (`Material_*`, `*`).
- **`@where`**: conditions on the game's original values: equality, `">1"`, `">="`, `"<"`, `"<="`, `"!="`, a list
  = any of; `name` (glob); recipes also `output` / `input`.
- **Fields**: paths from the game's reflection. Get the real names from `kiln catalog search` or `Content.Dump()`
  (`kiln/data/content/dump.json`), never guess. Identity fields (ids, GUIDs, flags) are read-only.
- **Values**: numbers, bools, enum names, times in seconds, or ops on the original:
  `{"mul", "add", "min", "max", "raiseOnly", "lowerOnly"}`, `{"set": v}`, `{"reset": true}`.
- **Recipe lists**: `inputs` / `outputs` = the whole new list (1–32 `{"item", "count"}` or `{"category", "count"}`),
  or `{"mul": x}` to scale.
- **Conflicts**: later entries in a pack win; across packs the later mod wins; code changes win over packs. Conflicts
  and problems (unknown field, out of range, selector matching nothing) are logged per file and in
  `Content.PackReport()`; they never stop other entries.

## New items and recipes: `"add"`
```json
{ "format": 1,
  "items": { "add": [ {
      "guid": "7d3e9b52-1c84-4f0a-a6d7-5e2b8c9f1a03", "name": "MyMod_Glacier", "base": "Weapon_T1_1H_SwordEpic_01",
      "model": "item:Weapon_T4_1H_SwordEpic_02", "icon": "icons/glacier.png",
      "texts": { "en": { "name": "Glacier" }, "de": { "name": "Gletscher" } },
      "fields": { "damageSetup.dmgMod": 1.6, "rarity": "Epic" },
      "loot": { "like": "Material_T1_Metal_Scraps" },
      "drops": [ { "table": "like:Material_T1_Metal_Scraps", "countMin": 1, "countMax": 2, "chance": 0.25 } ] } ] },
  "recipes": { "add": [ {
      "guid": "84d38550-b3df-426d-a42d-5b1259156447", "name": "MyMod_Glacier_Recipe", "station": "hand",
      "inputs": [ { "item": "Material_T1_Twigs", "count": 2 } ], "outputs": [ { "item": "MyMod_Glacier", "count": 1 } ] } ] } }
```
- `guid` fixed forever (generate once). `name` unique debug name. `base` required: the clone's behaviour, stats, model
  and icon unless you change them. In `templates.add`, `"base"` and `"copyComponents"` take a bare template selector (template
  name, GUID, or `0x` id) for templates, or `"item:<itemName>"` for the template that item places (`equipment.placedEntity`),
  never `"item:<templateName>"`.
- Kitbash references (`model`, `icon`, `perks`, `weaponType`, `visual`, `impact`, `refs`) point at things the game
  already loaded (`item:<name>` or a GUID) or that kiln.assets serves. Changing a game item's references needs
  `"@refs": true` on the rule.
- `station`: `"hand"`, a recipe whose station to use, or `"0x<workshop id>"` (traders are workshops too). `unlock`:
  `Always` (default) or `LikeBase`.
- `water`: the recipe's water, charges a craft (0..1023; the recipe screen's "Water" row). A station with a tank (Seedbed,
  Oven, Cooking Station, Laboratory, Coffee Brewer, Beehive) takes it from its tank; a crafting menu from the crafter and
  the base's wells and barrels; a factory station without a tank never starts it (KL408). A rule on a game recipe sets
  `waterCharges`. Never use the item `Food_T1_raw_hydration_Water_Pouch_Filled_DEPRECATED` ("Water") as an input for
  this: it is an old canteen item, and a craft takes the item.
- Clients: new items need a stated `clients: "kiln"` (definitions are synced; a PNG icon is not: players without the mod see
  the base's icon) or `"mod"`.
- Removing a mod: its items stay registered until restart; after a restart, saved stacks become placeholders named
  `[Missing: <mod>:<item>]` and come back when the mod does.

## Game data sections (same files)
`templates` (creatures, projectiles, explosions; paths start with a component type name), `arsenals` (enemy
attacks), `sequences` (cast timing, cost events), `buffs`, `perks`, `skills` (skill-tree nodes), and `items` paths
into config values (`"impactValues.ManaCost": 30`).
```json
{ "format": 1,
  "items": { "Ammo_T1_Spell_Fire_Ball_lvl10": { "impactValues.ManaCost": 30 } },
  "templates": {
    "Enemy_Vukah_*": { "@where": { "Faction.faction": "Vukah" },
                       "Enemy01BehaviorState.combatCommitmentSetup.view.range": { "mul": 1.5 } },
    "add": [ { "guid": "…", "name": "MyMod_Elite_Vukah", "base": "Enemy_Vukah_Melee",
               "fields": { "Level.dataStorage[0]": 20, "ScaleComponent.uniformScale": 1.4 } } ] },
  "perks": { "Perk_Damage_Ice": { "damageModifier.distribution.magicalIceDamage": { "mul": 2 } } },
  "skills": { "item:Ability_DoubleJump": { "costs": 1 } } }
```
- Template edits are global (every entity of the template). Per-creature changes belong to kiln.creatures.
- An enemy's sight is `Enemy01BehaviorState.combatCommitmentSetup.view.range` (by day; times `nightRangeFactor` at night, the Vukah's 0.6),
  its cone `.view.coneHalfAngle`, the distance it engages a seen target at once `.gain.inRange.range`. Not `aggroSetup`: its `viewRange`
  only sizes the candidate search (never below 64 m), `aggroRange` and `viewConeHalfAngle` are not read.
- When a change shows: template-only data at once; spawned values (level, scale) at the next spawn; configs at the
  next cast or buff; costs at the next payment. Vanilla clients may show vanilla tooltips; Kiln clients get synced
  values.
- Perk and buff clones (`"add"` in `perks` / `buffs`) get their own names per language. dev.32.37+: a registry add in
  `items`, `perks` or `buffs` takes `"name"` / `"description"` too (a text, or `{"en": ..., "de": ...}`); left out, the copy
  shows its like entry's text. An alter edit `{"registry": "items", "select": "<mod>:<id>", "name": {...}}` renames entries a
  mod added (`docs/kiln/modding/registries/README.md#names-and-descriptions-of-added-entries`). dev.29+: room for 4,096 buff
  clones for all mods together; a pack publishes its buffs in one batch. dev.33.33+: every value set on a buff clone is its own;
  before, one the base already had in a list (`impactValues.<config>`, `uiValues[i]`, `whileApplied[i]`) was written into the game's
  buff and all its clones. A rule on the base doesn't reach its clones: set the value on each.
- dev.29.11+: a gem can be cloned through kiln.content with its own `impactValues`, and `"gemSlotOverride": true` lets any
  gear hold a socket ([gameplay.md](gameplay.md#gems-and-the-shroud-forge-kilnabilities-dev2911)).
- dev.32.25+ (#198): **cloned crop drop tables** use a `drops` registry `"add"` / `"like"` rule (C# `stage.Drops.AddLike`) to clone
  a vanilla table under `<mod>:<name>`, then **clear** its copied vanilla entries at `GameStart` (via `"fields": { "entries": [...] }`,
  `"list": { "clear": true }` + `"list": { "append": [...] }`, or C# `Entries.Clear()`), because plant harvests read direct
  root stacks and check bag space on `entries[0]`. Point the cloned harvest template's `DefaultInventory.defaultInventory` to
  `"<mod>:<name>"`; forward references between cloned templates in the same pack (such as `Upgrade.levels[k].upgradeEntity`)
  resolve cleanly (`docs/kiln/modding/registries/drops.md`).
- dev.32.30+ (#198): template clones run in order: `removeComponents`, `addComponents`, `copyComponents` (deep-copies whole
  components, including lists, strings, optionals, variants, and refs, from another template or `item:<name>`), `growArrays`
  (extends or seeds `BlobArray` lists before `fields`, using an int count or `{"count": N, "type": "<TypeName>"}` such as
  `BoxColliderData` on `BlobVariant` lists), then `fields`. In C#, set `GameDataClone.CopyComponents`,
  `GameDataClone.GrowArrays`, and `GameDataArrayGrow` (`docs/kiln/services/gamedata.md`).

## A buff of your own that is saved (dev.33.39+)
A buff clone can return with a character if its own definition or a later edit sets `isSaved` to true.
Inheriting the flag is not enough. This needs `gamedata.buff_clone_save` and room in the character file.
It was tried with test players only. See [the slot limits](api-content.md).
```json
{ "format": 1,
  "buffs": { "add": [ { "guid": "c7a1e5d2-49b6-4f80-a3d1-2e6b9f0c4a58", "name": "MyMod_Frostbite", "base": "0x5f425faf",
                        "displayName": "Frostbite", "fields": { "defaultLifeTime": 600, "isSaved": true } } ] } }
```
Give each buff a new GUID and keep it after release. On the server tick in a running world (`KilnServices`
`Content;Abilities;Players`), check the definition before granting it to a `Player`:
```csharp
if (!Capabilities.Is("kiln.gamedata") || !Capabilities.Is("abilities.buffs") ||
    !Capabilities.Is("abilities.buff_list")) return;
if (Content.Buffs.Get("MyMod_Frostbite") is not { } buff) return;
if (!Abilities.IsBuffSaved(buff.Id)) Log.Warn("Frostbite cannot carry over.");
var grant = await Abilities.GrantBuff(player.Entity, buff.Id, TimeSpan.FromMinutes(10), player.Entity);
if (!grant.Active) Log.Warn("Frostbite is no longer active.");
```
The grant ends when the player leaves. `IsBuffSaved` checks whether the effect can return, not whether it fit in the save.

## Creatures section
```json
{ "creatures": {
    "variants": [ { "id": "elite_vukah", "base": "Enemy_Vukah_Melee", "name": "Elite Vukah", "level": 20,
                    "scale": 1.4, "resistances": { "Fire": 0.5 }, "features": ["-FleeHome"],
                    "ai": { "combatCommitmentSetup.view.range": 30 } } ],
    "spawnRules": [ { "replace": "Enemy_Vukah_Melee", "with": "elite_vukah", "chance": 0.2, "night": true } ] } }
```

## Structures section (0.2.0-dev.32.16+)
Schematics in the mod's `structures/` folder, placed by Kiln.Build as the mod (`Build.PlaceOnce`, key
`structure:<name>`): `"once"` per world at `at` (default), on a `"command"` or on an `"event"`. Id `<mod>:<name>`.
```json
{ "structures": {
    "watchtower": { "at": [3024, 902.6, 1552], "rotation": 90 },
    "camp": { "schematic": "camp-small", "place": "command", "mode": "merge" },
    "shrine": { "place": "event", "event": "first-flame", "at": [3100, 905, 1600] } } }
```
Keys: `schematic`, `place`, `at`, `rotation` (0/90/180/270), `mode`, `clearProps`, `flags` (`inBases`, `respectZones`,
`allowAltars`, `transient`, `gameSave`), `event`, `repeat`, `displayName`. Code: `Build.PlaceStructure(id)`,
`Build.RaiseStructureEvent(name)`, `Build.Structures`, `Build.ForgetStructure(id)`; admins `/structure`. Row
`build.structures`; docs: `services/build.md`, "Structures in data packs".

## Assets: `assets/assets.json`
```json
{ "format": 1, "entries": [
  { "kind": "icon", "guid": "<item GUID>", "file": "icons/my_item.png" },
  { "kind": "texture", "guid": "<texture resource GUID>", "type": "keen::UiTextureResource", "part": 0, "file": "retex/x.png" } ] }
```
Kinds: `icon`, `texture`, `resource`, `blob`. Paths relative to `assets/`, no `..`. Icons and textures are client
only (skipped on a server). Models: write `assets/cook.json` and ship your glTF; `assets/cooked/` is made on the
player's machine and never shipped.

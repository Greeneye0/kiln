# World blocks

## Folder and package installs

World, station and prop blocks retain the same JSON and asset paths in `.kiln` packages. Kiln reads block files and native model/material inputs through the installed content view.

For your own file reads, use [`Context.Files`](mod-files.md) (`Open`, `ReadAllBytes`, `Exists`, `Enumerate`). Use `Context.DataDirectory` (`kiln/data/<id>/`) for writable state; settings stay under `kiln/config/`. Kiln’s `.kiln-content/<sha256>/` subtree is host-owned and replaced on package updates, not a place for mod writes.

Things a player builds into the world: props that stand there, stations that make things, furniture that does something, building materials and shapes. They're blocks like the rest ([blocks.md](blocks.md)): C# records, the same shape in `blocks/*.json`, no `base` to name, no GUIDs.

## Props and stations
Sample: `mods/samples/StationBlocks`. Every block below appears there in C#, and in `blocks/twins.json` as data.

```csharp
// works on its own, over time, from its own inventory, like the game's drying rack
Blocks.Define("herb-rack", new StationBlock
{
    Name = "Herb Rack",
    Processing = new ProcessingBlock { Slots = 12 },
    Recipe = new RecipeBlock { Station = StationKind.Workbench.Workshop, Needs = { [GameItems.Material_T1_Wood_Logs] = 6 } },
    Recipes =
    [
        new RecipeBlock { Seconds = 4, Needs = { [GameItems.Material_T1_Twigs] = 2 }, Output = GameItems.Material_T1_Wood_Logs, Makes = 3 },
    ],
});

// fuel is an input, as in the game's forge: Burns says which
var forge = Blocks.Define("cold-forge", new StationBlock
{
    Name = "Cold Forge",
    Kind = StationKind.Forge,
    Visual = new VisualBlock { Like = GameItems.Prop_Decoration_Comfort_T4_Illumination_Floor_HallowHalls_Brazier },
    Processing = new ProcessingBlock { Slots = 16, GoesOutInRain = false },
    Comfort = new ComfortBlock { Amount = 2, Category = ComfortCategory.Hearth },
    Recipes = [new RecipeBlock { Seconds = 3, Burns = { [GameItems.Material_T1_Charcoal] = 2 }, Needs = { [GameItems.Material_T1_Metal_Scraps] = 1 }, Output = GameItems.Material_T1_Metal_Sheets }],
});

// an item of your own says where it's made
Blocks.Define("frost-ingot", new ItemBlock
{
    Name = "Frost Ingot",
    Recipe = new RecipeBlock { Station = forge, Seconds = 2, Burns = { [GameItems.Material_T1_Charcoal] = 1 }, Needs = { [GameItems.Material_T1_Metal_Sheets] = 1 } },
});

Blocks.Define("old-table", new PropBlock
{
    Name = "Old Table",
    Visual = new VisualBlock { Like = GameItems.Prop_Decoration_Comfort1_T0_Table_Medium },
    Comfort = new ComfortBlock { Amount = 3, Category = ComfortCategory.Table },
});
```
```jsonc
{ "format": 1,
  "stations": {
    "cold-forge": { "name": "Cold Forge", "kind": "forge",
      "visual": { "like": "Prop_Decoration_Comfort_T4_Illumination_Floor_HallowHalls_Brazier" },
      "processing": { "slots": 16, "goesOutInRain": false },
      "comfort": { "amount": 2, "category": "hearth" },
      "recipes": [ { "seconds": 3, "burns": { "Material_T1_Charcoal": 2 }, "needs": { "Material_T1_Metal_Scraps": 1 }, "output": "Material_T1_Metal_Sheets" } ] } },
  "props": {
    "old-table": { "name": "Old Table", "visual": { "like": "Prop_Decoration_Comfort1_T0_Table_Medium" }, "comfort": { "amount": 3, "category": "table" } } } }
```
JSON sections: `props`, `stations`, and for parts `placements`, `comforts`, `processing`, `menus`. Schema: [schemas/kiln-blocks.md](schemas/kiln-blocks.md).

| Block | Fields |
|---|---|
| `PropBlock` | `Visual`, `Collider` or `Colliders`, `Placement`, `Comfort`, `Light`, `Provides`, `OnInteract` ([interactions](#furniture-and-interactions)), `Recipe`, `Loot`, `Tweak` (its item), `TweakPlaced` (its template) |
| `StationBlock` | all of a prop's, and `Kind`, `Processing`, `Recipes`, `OwnWorkshop`, `Menu` |
| `PlacementBlock` | `On` (`Surface.Floor`, `Wall`, `Ceiling`, or several: the first is tried first), `InBase`, `Size` (metres), `Snap`, `Water`, `Fog`, `Consumed` |
| `ComfortBlock` | `Amount`, `Category` (`ComfortCategory`), `Range` (metres, 5), `Warmth` (1) |
| `ProcessingBlock` | `Slots` (1..64), `GoesOutInRain`, `Running` (`Vfx`, `Sound`) |
| `MenuBlock` | `Like`: the station whose menu it opens, or `Workshop` (since 1.0): any game workshop `"0x…"` id; `Tabs`: tabs, sets and headings of its own (a workshop of its own, since 0.2.0-dev.31) |

All take `Name`, `Description` and `Was`. A field left out is what the block starts from.

- **What it starts from.** A station starts from its `Kind`: `Workbench`, `Carpenter` and `Kitchen` craft at once; `Forge`, `Oven`, `Alchemy`, `DryingRack`, `CharcoalKiln`, `Kiln`, `Smelter`, `Fireplace`, `Grinder`, `Tannery`, `TableSaw` and `Loom` work on their own. A prop starts from its look: `Visual.Like` names a game item that places something, which brings its model, collision and how it places. With only `Visual.Model`, a plain game prop for the surface in `Placement.On` brings the rest.
- **A station's look.** The Cold Forge above borrows the brazier's placed model, placement ghost and icon. When a station replaces its model (via `Visual.Like` or `Visual.Model`, including `"item:<name>"`), Kiln also removes the starter station's animation graph so rigid or differently-rigged models draw on animated kinds such as `Forge`, `Grinder`, `Tannery`, `TableSaw` and `Loom`. It keeps the starter kind's collision, workshop, interaction and menu (so a rigid starter such as `DryingRack` with `Menu.Like = StationKind.Forge` keeps the drying rack's rigid starter and collision while opening the forge's menu). It does not take the donor's flame, light or switches. A prop borrows the whole starting template instead. Use `Menu.Like` to change a station's menu independently.
- **Choosing a model.** `Visual.Like` on a station needs a game item whose placed template has a model, or an earlier placed block (prop, furniture or station). The item's inventory picture alone is insufficient. Kiln rejects known unsuitable items and non-placed blocks at definition time with a `visual.like` error. On another game build or for an item still loading, the clone checks the donor when it becomes available. Leave `Visual` out to keep the station's look or set `Visual.Model` explicitly to supply your own. An explicit model takes priority. `Model` is a glTF in the mod's folder (`"models/lantern.glb"`), `"item:<name>"`, or the GUID of a model your `assets/assets.json` serves ([models.md](models.md)). A glTF in a block of `blocks/*.json` is cooked by `kiln cook` with nothing else to write: modelcook finds it there, cooks it as a rigid model with its glTF materials, and adds it to `assets/assets.json`. Its GUID follows from `<mod>:model:<path without the extension>`, so the block and the cook agree. A glTF in a block written in code needs a model step in `assets/cook.json` (`{ "op": "model", "gltf": "../models/lantern.glb", "mode": "new", "materials": "gltf", "name": "models/lantern" }`). Until it is cooked, a client shows the starter's look and the block's warnings say so.
- **Its collision.** With a model of your own, what a player bumps into and what hits stop at is one box: the box around the glTF's meshes, or `Collider = new BoxCollider { Size = new Vector3(1, 0.5f, 1) }` (`Center` moves it; default: standing on the floor). It goes on what stands there, on the item's placement check, and on the box the cursor checks (unless `Placement.Size` says otherwise). On a ceiling the starter's collider is a capsule around the same box. A game item's look, a station and furniture keep the collision they start from, and refuse `Collider`.
- **Several boxes.** `Colliders` says a list in place of one box: a table's top and its legs, a doorway's two posts (at most 16, each as `Collider`; not with `Collider`). They are all solid and together one shape in the template: the game's collider holds a list of shapes, and Kiln makes the starter's list as long as yours (kiln.gamedata's `growArrays`, [services/gamedata.md](../services/gamedata.md)) before it sets each box by index. The physics shape has one hash for all of them, so a changed box is a new shape. The box a player's cursor checks for room, and the item's placement collider, stay one: the box around them all, unless `Placement.Size` says otherwise. A prop on a ceiling starts from one capsule, so several boxes need a floor or a wall. Only boxes are built: a sphere or a capsule among them is not.
```csharp
Blocks.Define("lantern", new PropBlock { Name = "Lantern", Visual = new VisualBlock { Model = "models/lantern.glb" }, Recipe = new RecipeBlock { Needs = { [GameItems.Material_T1_Twigs] = 1 } } });

// a table is its top and its legs: three boxes, one shape
Blocks.Define("trestle", new PropBlock
{
    Name = "Trestle Table", Visual = new VisualBlock { Model = "models/trestle.glb" },
    Colliders = [new BoxCollider { Size = new(2, 0.15f, 1), Center = new(0, 0.9f, 0) }, new BoxCollider { Size = new(0.15f, 0.85f, 0.8f), Center = new(-0.85f, 0.425f, 0) }, new BoxCollider { Size = new(0.15f, 0.85f, 0.8f), Center = new(0.85f, 0.425f, 0) }],
});
```
- **A workshop of its own.** A station that works on its own and has `Processing` or `Recipes` gets one: it runs those recipes and no others, and the game's stations of its kind don't run them. `OwnWorkshop = false` shares its kind's instead: it runs the game's recipes too, and its own also run at the game's stations. A bench shares by default. One of its own lists and makes only its own recipes: the server checks that a recipe's workshop is the bench's before it takes a craft. Since 0.2.0-dev.33.41, on verified client builds a station with its own workshop should show its item's picture beside its name under Requirements. It uses `Visual.Icon` or the icon of the item it is made from (not yet seen in a real game).
- **Crafting props.** Some of the game's recipes ask for a prop near the station that makes them. `Provides = true` makes your prop one that a recipe of yours can ask for: `NeedsProps = [thatProp]` in a `RecipeBlock` (a station's list, an item's recipe, or a block of its own), or `"needsProps": ["rune-table"]` in JSON, by name (`"other-mod:name"` for another mod's; at most 8). The game keeps 13 free places for such props, for every mod together; yours takes the next one in every game that has the mod ([services/worldtables.md](../services/worldtables.md)), so a mod that provides one says `clients: mod`. The game's normal craft request succeeds only while a placed prop of yours stands near the station, and its own check refuses it otherwise. This is for manual stations such as workbenches. The automated factory path passes no nearby-prop context to that check, so factory block recipes refuse `NeedsProps` rather than register a recipe that never runs. The game's table is read once at its start: a prop of code is in it from the second start, and the block and the recipes that ask for it are made then (the log says so on the first); a prop in a data file is there from the first. The recipe's tooltip names the prop by its item's name.
```csharp
var runeTable = Blocks.Define("rune-table", new PropBlock { Name = "Rune Table", Visual = new VisualBlock { Like = GameItems.Prop_Decoration_Comfort1_T0_Table_Medium }, Provides = true });
Blocks.Define("rune-bench", new StationBlock
{
    Name = "Rune Workbench", Kind = StationKind.Workbench,
    Recipes = [new RecipeBlock { Needs = { [GameItems.Material_T1_Twigs] = 2 }, Output = GameItems.Material_T1_Wood_Logs, NeedsProps = [runeTable] }],
});
```
- **Its recipes.** `Recipes` lists what it makes, each with `Output`. An item says the same from its side with `Recipe = new RecipeBlock { Station = thisStation, ... }`. At a workshop of its own a recipe needs `Seconds`: there are no recipes of the game to take a time from. `Seconds` is at the game's normal speed: a world's production speed setting divides it as it does the game's own recipes, so a 4 s recipe takes 2 s in a world set to twice the speed. A cycle takes its inputs when it starts and gives its outputs when it ends; with nothing left it stops, and starts again by itself when given more.
- **Fuel.** `Burns` lists fuel the way `Needs` lists ingredients. It's an input, as charcoal is in the game's forge, so a station out of fuel stops like one out of anything else. A burn timer that runs on its own isn't a block yet.
- **The menu.** A station with a workshop of its own has a menu of its own: its recipes and no others, each once, under the tabs and headings its kind's menu (or `Menu.Like`'s) would list them under, and titled with the station's name. Its screen offers its first recipe until a player picks one, and its recipe picker ("Change recipe") lists the same. The game's stations of its kind don't list these recipes. A station that shares its kind's workshop opens its kind's menu, or `Menu.Like`'s, and its recipes are listed there among that station's own. With `Menu.Tabs` it lays its menu out itself: see [Menus with tabs of their own](#menus-with-tabs-of-their-own-since-020-dev31).
- **Where its item is crafted and listed.** `Recipe` makes the block's item at a station (by hand without one). In that station's menu it is listed beside the game's recipe for the item it starts from, when the station makes that one too, else with the first group of placed things there: at the workbench, a station goes with the chests and a table with the game's tables.
- **Where it places.** As its starter: the item is the starter item's in everything the game's placement check reads (box, colliders, angles, base and no-build rules), apart from what `Placement` says.
- **Comfort.** `Comfort` gives the placed thing the game's comfort, also where its starter had none, and the item's tooltip gets the Comfort row. The game's rule applies: only the best of a category counts near a player.
- **Rain and roofs.** `GoesOutInRain = false` keeps it lit in any rain. A station that works on its own never checks a roof: the game's don't either, so their recipes refuse `Sheltered`. On a bench recipe, `Sheltered` is the game's own flag.
- **Light and running VFX.** A station has one effect slot. For a torch that stays lit even when the station is idle, set `Light` or `Visual.Vfx`. For a torch that lights only while crafting, put the same effect in `Processing.Running.Vfx`. This works on all timed station kinds, including `Loom`. Choose just one of these fields. `Processing.Running.Sound` can accompany either choice. Factory effects may also change their own intensity as the station runs, so choose a lamp or torch for a steady glow.
```csharp
// manual station: no crafting toggle, so Light stays steadily lit
Blocks.Define("lit-bench", new StationBlock
{
    Name = "Lit Workbench", Kind = StationKind.Workbench,
    Light = VfxRef.Game("Prop_Torch01_Wall_On_Craftable"),
});

// timed station: use Processing.Running.Vfx for its running effect (not Light alongside it)
Blocks.Define("ember-rack", new StationBlock
{
    Name = "Ember Rack", Kind = StationKind.DryingRack,
    Visual = new VisualBlock { Like = GameItems.Prop_Decoration_Comfort_T4_Illumination_Floor_HallowHalls_Brazier },
    Menu = new MenuBlock { Like = StationKind.Forge },
    Processing = new ProcessingBlock { Slots = 12, Running = new RunningBlock { Vfx = VfxRef.Game("T1_Forge_Factory") } },
    Recipes = [new RecipeBlock { Seconds = 10, Needs = { [GameItems.Material_T1_Metal_Scraps] = 1 }, Output = GameItems.Material_T1_Metal_Sheets }],
});
```
```jsonc
{ "format": 1,
  "stations": {
    "lit-bench": { "name": "Lit Workbench", "kind": "workbench", "light": "game:Prop_Torch01_Wall_On_Craftable" },
    "ember-rack": { "name": "Ember Rack", "kind": "drying-rack",
      "visual": { "like": "Prop_Decoration_Comfort_T4_Illumination_Floor_HallowHalls_Brazier" },
      "menu": { "like": "forge" },
      "processing": { "slots": 12, "running": { "vfx": "game:T1_Forge_Factory" } },
      "recipes": [ { "seconds": 10, "needs": { "Material_T1_Metal_Scraps": 1 }, "output": "Material_T1_Metal_Sheets" } ] } } }
```

### Menus with tabs of their own (since 0.2.0-dev.31)
A station with a workshop of its own can lay its crafting menu out: tabs with names, sets of recipes in each tab, a
heading above every set but the first. Recipes are named by a key of yours (`MenuKey`), never by the game's names.
```csharp
var forge = Blocks.Define("rune-forge", new StationBlock
{
    Name = "Rune Forge", Kind = StationKind.Forge, Processing = new ProcessingBlock(),
    Menu = new MenuBlock
    {
        Like = StationKind.Workbench,   // the menu whose tab icons it reuses
        Tabs =
        [
            new StationMenuTabBlock { Key = "metal", Name = new UiText(new Dictionary<string, string> { ["en"] = "Metal", ["de"] = "Metall" }), IconFromTab = 0,
                Sets = [new StationMenuSetBlock { Key = "main", Recipes = ["reclaim", "bolts"] }] },
            new StationMenuTabBlock { Key = "fine", Name = "Fine", IconFromTab = 1,
                Sets = [new StationMenuSetBlock { Key = "main", Recipes = ["wire"] },
                        new StationMenuSetBlock { Key = "plates", Heading = "Fine work", Recipes = ["other-mod:plate"] }] },
        ],
    },
    Recipes = [new RecipeBlock { MenuKey = "reclaim", Seconds = 6, Needs = { [GameItems.Material_T1_Metal_Sheets] = 1 }, Output = GameItems.Material_T1_Metal_Scraps }],
});
// an item says the same from its side
Blocks.Define("bolts", new ItemBlock { Name = "Bolts", Recipe = new RecipeBlock { Station = forge, MenuKey = "bolts", Seconds = 2, Needs = { [GameItems.Material_T1_Metal_Scraps] = 1 } } });
```
```json
"menu": { "like": "workbench", "tabs": [
  { "key": "metal", "name": { "en": "Metal", "de": "Metall" }, "iconFromTab": 0, "sets": [ { "key": "main", "recipes": ["reclaim", "bolts"] } ] },
  { "key": "fine", "name": "Fine", "iconFromTab": 1, "sets": [ { "key": "main", "recipes": ["wire"] },
      { "key": "plates", "heading": "Fine work", "recipes": ["other-mod:plate"] } ] } ] },
"recipes": [ { "menuKey": "reclaim", "seconds": 6, "needs": { "Material_T1_Metal_Sheets": 1 }, "output": "Material_T1_Metal_Scraps" } ]
```
- **Recipes by key.** `MenuKey` (`[A-Za-z0-9._-]`, 1..64, case counts, no colon) names a recipe in a station's list or an
  item's recipe; it changes nothing else about the recipe. A menu names it as `"key"` (this mod's) or `"mod:key"`
  (another mod's recipe at this station). Two recipes that make the same thing are fine with two keys. The menu lists
  exactly what it names, once each: a recipe it doesn't name stays valid but is not shown. A name that matches no recipe
  at this workshop, or two, is a mistake.
- **Tabs, sets, headings.** At most 15 tabs, 28 sets in a tab and 512 recipes in a tab. The first set of a tab takes no
  heading: the game shows the tab's name there, with "Unassorted" after it when the tab has more sets. For a tab of headings only, leave the first set empty (read in the game's code, not yet seen in a real game).
  A menu needs at least one tab and a tab at least one set: a menu that lists nothing is one tab with one empty set (an empty set is fine; whether the game shows such a tab is for the game to say). Texts are a string (every language) or a map of languages (at most 35, `"en"`, `"de"`, ...), 1 to
  4,096 bytes each.
- **Icons.** `IconFromTab`: the icon of that tab (from 0) of the menu it is `Like`, as the game has it; -1 (the default)
  is its first. A tab the game's menu does not have is refused when a player's game builds the menu: the menu is then
  listed the way it is without tabs, never with another tab's icon. Icons of your own are not supported yet.
- **Only a workshop of its own.** Tabs on a station that shares its kind's workshop are refused: the game's own stations
  keep the game's own menus on every player's game.
- **More than one layout.** `StationMenus.Define(station, new StationMenuDefinition { Key = "forge.winter", Tabs = [...] })`
  (or `StationMenus.DefineForNpc(villager, ...)` since 1.0 for a villager with `RosterBlock.OwnWorkshop`)
  on the tick thread puts a layout of code over the block's (another mod may do it for your station or villager too). The newest
  wins; `Registration.Dispose()` takes it off and the one before shows again. Defining the same layout again changes
  nothing. A refusal comes back as `Ok = false` with a reason: `PendingContent` (a recipe it names is not registered
  yet; the block's own menu is retried with the next content), `ContentSyncDisabled` (the server does not send its
  content), `PeersLackStationMenus` (a player in the world has a Kiln too old for menus), `NoHoldGate`.
  `StationMenuDefinitionChangedEvent` follows every change; on a game client `StationMenuAppliedEvent` says when the
  game built the menu (or refused it, with the reason).
- **Read it back** (API contract, section 5; since 1.0). On the tick thread, `StationMenus.Find(key)` gives the calling
  mod's layer of that key as `StationMenus.Define` or `StationMenus.DefineForNpc` took it: a `StationMenuLayer` with
  `Station` (or `Npc` for a villager layer, the other null), the definition (a
  copy, as written: a recipe the store left out later is still listed), its `DefinitionId` and the `Generation` the
  store took it at. Null when the mod has none of that key: never defined (an `Ok = false` changed nothing), disposed,
  or the mod unloaded. `StationMenus.Layers(station)` and `StationMenus.LayersForNpc(villager)` list every mod's layers
  over a station or villager in the order the store
  took them, the last lying over the others; a layer of a mod that unloaded leaves the list with it. These are the mods'
  code layers only: the block's own tabs, the `kiln:stationMenus` registry and, on a joined game, the server's menus
  can still change what the menu shows.
- **Players.** A server sends its menus to Kiln players (channel `kiln:station-menu`, [../sync.md](../sync.md#station-menus)).
  While a menu exists, a player whose Kiln is too old for it is refused before entering the world ("station-menu
  protocol1 required"). Players without Kiln are not refused for it: they never get a mod's own station.

### From code
```csharp
var rack = Build.PlaceProp("my-mod.herb-rack.station", position);    // a clone by name or GUID, or the item that places it
Stations.Start(rack, recipe.Id);                                     // as a player's choice in its menu
Stations.Status(rack);                                               // State (Running, MissingMaterials, ...), the recipe, when the cycle started, what it needs
```
A station's template is `<mod>.<block>.station`, a prop's `<mod>.<block>.prop`. `Build.PlaceProp` sets what dismantling gives back to the block's item.

A prop collider is at most 32 m along each axis, including one derived from a model. Centers and dimensions must be finite. Changing its dimensions
or center changes the physics-shape hash too, so a reload uses the new collision instead of a shape cached from the previous definition.

### Saves and limits
- Ids come from the mod id and the block's name, the workshop's too: placed stations and what they hold come back after a restart, still running. Inside a base, that is: one placed outside a base by `Build.PlaceProp` didn't come back, with or without its item.
- The game reserves its workshop map once, with room for 128, and uses 46. Kiln keeps a quarter free so lookups stay short, which leaves 50 new workshops for all mods. A station past that is refused with its name.
- A station's item counts against the world's factory budget, as the game's stations do.

### Mistakes
A wrong block registers nothing, and the message names the block and the field:
```
blocks/forge.json: block station bad, processing: a workbench doesn't work on its own: a player crafts at it at once. Give it a kind that does (forge, oven, ...), or leave processing out
blocks/forge.json: block station rack, recipes[0].seconds: a station of its own has no recipes of the game to take a time from: say how many seconds
blocks/forge.json: block station glow-forge, light: it has processing.running.vfx already: a station carries one VFX component, so light would overwrite processing.running.vfx (and a timed station's crafting toggle drives that slot). Keep processing.running.vfx alone, or remove it if you only want one effect
```

### What players' games need
`clients: kiln`: a new item, template and recipe (a menu with tabs needs nothing more: Kiln sends it), with [a PNG icon of your own](blocks.md#a-png-icon-of-your-own) too (since 1.0). A model or a cue of your own or `Provides` needs `mod`.

Not proven with a client: a cooked prop model drawn, the cursor's ghost, and bumping into its box or boxes. The lab reads the boxes back from the template and the item (`mods/tests/blocks-more-test`, `mods/tests/furniture-test`). Also not proven with a client: that a recipe's tooltip lists a crafting prop under its item's name, and that a station's screen offers the recipe once the prop stands near it (the server's check is the lab's).

### Test
`mods/tests/stations-test` runs on a dedicated server with no player: the exact cycle, running out, burning fuel, a workshop of its own, placing clones, comfort through the game's own system, C# and JSON the same, the errors a mistake gets, and that every placed thing of the block samples loaded with it (stations, props, furniture) has its starter's item and template apart from what the block sets. Start it twice: the second run checks what the first one saved. It logs `stations-test: PASS` and `FAIL` lines and `stations-test done: N PASS, M FAIL`.

## Furniture and interactions
Sample: `mods/samples/FurnitureBlocks` (C#, and `blocks/twins.json` as data).

```csharp
// the game's own lock: no scrap in the bag, no opening, and the player's game shows it locked
Blocks.Define("lockbox", new ContainerBlock
{
    Name = "Lockbox", Slots = 8,
    OnInteract = new InteractBlock { Requires = new RequiresBlock { Item = GameItems.Material_T1_Metal_Scraps } },
});

// the game's sleep and rest; Kiln adds a spawn point and a night slept through
Blocks.Define("camp-bed", new BedBlock
{
    Name = "Camp Bed", Visual = new VisualBlock { Like = GameItems.Prop_Decoration_Comfort1_T0_Bed_Cot },
    SpawnPoint = true, SkipsNight = true,
});

// a container that holds something when it is placed, once: a loot table by name (or written in place)
Blocks.Define("scrap-pile", new LootTableBlock { Entries = [new LootEntry { Item = GameItems.Material_T1_Metal_Scraps, CountMin = 3 }, new LootEntry { Item = GameItems.Material_T1_Twigs, CountMin = 2 }] });
Blocks.Define("supply-cache", new ContainerBlock { Name = "Supply Cache", DefaultLoot = "scrap-pile" });

// a custom magic chest with its own slot count, base crafting stock, area deposits and open-window title
Blocks.Define("icebox", new ContainerBlock
{
    Name = "Icebox", Slots = 56, CraftingStock = true, AreaDeposit = true, WindowTitle = "Cold Storage",
});

// a barrel has no lid to lift; a door that swings one way and is used from one side
Blocks.Define("barrel", new ContainerBlock { Name = "Barrel", Lid = new LidBlock { Moves = false } });
Blocks.Define("one-way-door", new DoorBlock { Name = "One Way Door", Opens = DoorSide.Front, Sides = DoorSide.Front });

// an interaction is a part: Kiln checks the player on the server, and declines the way the game does
var pray = Blocks.Define("pray", new InteractBlock { Verb = InteractVerb.Use, Requires = new RequiresBlock { Unless = ["InCombat"] }, Effects = [new EffectBlock { Heal = 25 }] });
Blocks.Define("prayer-bench", new SeatBlock { Name = "Prayer Bench", Visual = new VisualBlock { Like = GameItems.Prop_Decoration_Comfort1_T0_Bench }, OnInteract = pray });
```
```jsonc
{ "format": 1,
  "containers": {
    "lockbox": { "name": "Lockbox", "slots": 8, "onInteract": { "requires": { "item": "Material_T1_Metal_Scraps" } } },
    "supply-cache": { "name": "Supply Cache", "defaultLoot": "scrap-pile" },
    "icebox": { "name": "Icebox", "slots": 56, "craftingStock": true, "areaDeposit": true, "windowTitle": "Cold Storage" },
    "barrel": { "name": "Barrel", "lid": { "moves": false } }
  },
  "beds": { "camp-bed": { "name": "Camp Bed", "visual": { "like": "Prop_Decoration_Comfort1_T0_Bed_Cot" }, "spawnPoint": true, "skipsNight": true } },
  "lootTables": { "scrap-pile": { "entries": [ { "item": "Material_T1_Metal_Scraps", "countMin": 3 }, { "item": "Material_T1_Twigs", "countMin": 2 } ] } },
  "doors": { "one-way-door": { "name": "One Way Door", "opens": "front", "sides": "front" } },
  "interactions": { "pray": { "verb": "use", "requires": { "unless": ["InCombat"] }, "effects": [ { "heal": 25 } ] } },
  "seats": { "prayer-bench": { "name": "Prayer Bench", "visual": { "like": "Prop_Decoration_Comfort1_T0_Bench" }, "onInteract": "pray" } } }
```
JSON sections: `containers`, `doors`, `beds`, `seats`, and `interactions` for parts (loot tables are the `lootTables` section, [item-blocks.md](item-blocks.md)).

| Block | Starts from | Fields of its own |
|---|---|---|
| `ContainerBlock` | the game's small chest: its lid and sounds, not its upgrade | `Slots` (in rows of 8, up to 128), `Accepts`, `CraftingStock`, `AreaDeposit`, `Upgrade`, `StockUpgrade`, `WindowTitle`, `DefaultLoot`, `Looks` ([looks by contents](#looks-by-contents)), `Lid` (`LidBlock`: `Moves`, `Graph`, `OpenState`, `ShutState`) |
| `DoorBlock` | the game's wooden door: opens both ways, paths and water follow it | `Opens`, `Sides` (`DoorSide.Both`, `Front`, `Back`) |
| `BedBlock` | the game's wooden bed: its sleep, comfort of the bed category | `Lies`, `SpawnPoint`, `SkipsNight` |
| `SeatBlock` | the game's wooden chair: its sitting, comfort of the chair category | `Sits` |
| `InteractBlock` | the part in `OnInteract` | `Verb` or `Prompt`, `Plays`, `Toggle` (`On`, `Off`, `OnPrompt`, `OffPrompt`, `StartsOn`), `Requires`, `Effects`, `OnRefused` |
| `RequiresBlock` | | `Item`, `Count`, `Uses`, `Time` (`DayPart.Day`, `Night`), `When`, `Unless`, `If` (code) |

All four take a prop's fields (`Visual`, `Placement`, `Comfort`, `Light`, `Recipe`, `Loot`, `Tweak`, `TweakPlaced`), and so does `OnInteract`, which every prop and station has. `Visual.Like` names another game item of the kind (a kingsize bed, a stool) and brings its model, collision and spot to sit or lie on; with `Visual.Model` the starter's collision stays, and on beds and seats the starter's spot stays too, so say `Sits` or `Lies` (`new SpotBlock { At = new(0, 0.45f, 0), Facing = 90 }`: metres in the thing's own axes, degrees about the vertical). On a `ContainerBlock`, `BedBlock`, `SeatBlock`, or a `PropBlock` with an animated `Visual.Like`, setting a rigid or mismatched `Visual.Model` (glTF, GUID or `"item:<name>"`, with or without `Visual.Like`) removes the starter's animation graph and clears its skinned cursor ghost (`equipment.cursorSkinnedModel`) so the rigid model and cursor ghost should draw (not yet seen in a real game); an `"item:<name>"` whose model shares the starter's skeleton (for instance another chest on the same rig) keeps its animation graph and lid unchanged. With `Visual.Animated` ([a lid and a door of your own](#a-lid-and-a-door-of-your-own)) the animation stays and `Visual.Model` is only the ghost and the icon. Else, on a `DoorBlock`, `Visual.Model` warns at definition and keeps the starter's animation graph: a door's opening, moving panel collision and path blocking depend on that graph, so a rigid model on a door most likely won't draw — use `Visual.Like` to name a game door instead.

- **The prompt and what the player plays.** `Verb` is one of the game's words (`InteractVerb.Open`, `Sit`, `Sleep`, `Use`, `Read`, `Search`, ...), so every language has it; `Prompt` is a text of your own, the same in every language. `Plays` is one of the game's sequences (`InteractPlay.Sit`, `Sleep`, `Toggle`, `Chest`, ...) or a sequence's GUID.
- **A toggle.** `Toggle` gives anything two states that each use flips, as a door's; `StartsOn` places it on. The player's sequence flips it (the game's `Interaction_Toggle`). Its prompts are `On` and `Off` (game words) or `OnPrompt` and `OffPrompt` (your own); one left out is the starter's, a door's open and close.
- **What it takes.** `Item`, `Count`, `Uses` and `Time` are the game's own lock: it refuses in the player's game, which shows it locked; `Uses` takes the item, as a lockpick goes. `When`, `Unless` (player states, [player-states.md](player-states.md)) and `If` are checked by Kiln on the server, which declines the use the way the game does: the object never accepts and the player's sequence stops. `OnRefused` runs then; it isn't allowed with only the game's lock, which refuses where nothing of Kiln's runs.
- **Effects** run on the player once the game has accepted the use: a seat sat on, a bed lain in, a door used. Villagers that use furniture get nothing.
- **Beds.** `SpawnPoint` brings a player who dies back to the last such bed they used in this world, if it still stands. Kiln checks for the same kind of bed within a quarter metre of its saved place. If a placed bed is gone at respawn, Kiln clears that player's choice in this world only. `SkipsNight` brings the morning when every player in the world sleeps in a bed with that setting. Both run on the server. The game still gives the usual rest based on nearby comfort.
  - The host or server keeps `kiln/data/blocks/spawn-beds.json` by player and world GUID (`Saves.WorldId`). A new world's beds get that GUID on its first save. Renaming or restoring a world with the same GUID keeps its choices. Back up the bed file too if you want to restore the choices as they were at the time. A copy with a different GUID has its own choices.
  - An older file has no world IDs. The first world where the player needs that choice and a matching bed stands gets it, even if another world has an identical bed. Sleeping in a new bed there supersedes the old choice. A bed saved just before an interrupted first world save can be recovered by the same match. Older Kiln versions keep the new records when they write the file but cannot use them.
  - If the file is damaged, Kiln keeps a copy beside it with `.unreadable.` and a unique suffix. If reading or copying fails, Kiln leaves the file alone and tries again next time.
- **Hard-coded cases.** A prop whose look has no interaction of its own has nothing to start: say `Plays`, or start from a game item that has one. Kiln says so by name when the game's templates are there. Such a look also has no distance to be offered from: Kiln gives it the 32 m of the game's chests and doors. A look that has one keeps it, and `TweakPlaced` with `CheckPlayerInRange.distanceInMeter` sets your own (the game offers it to players up to 2 m less than that; the prompt itself shows within about 1.25 m of the thing).
- **How many slots a container has.** The game counts a chest's slots in rows of 8, 16 rows at most, so `Slots` is 8, 16, 24 and so on up to 128. Another number gets the next whole row (30 gives 32) and one above 128 gets 128. Kiln never refuses it: `kiln lint` warns when the number stands in a file ([KL317](lint.md#kl317-container-slots)), and `kiln.log` warns when the block loads. A chest that was placed with such a number before had no slots; it gets them the next time its world loads.
- **The game's storage upgrade.** Upgrading replaces the mod's chest with the game's next chest. A chest already replaced stays that way. In a server test the items survived the change from 48 to 32 slots, including the stack in slot 47. Whether players can reach the extra slots on screen is unknown.
  - Kiln removes the inherited `UpgradeStorage` from a `ContainerBlock` and from a `PropBlock` with a chest's look. This should hide the upgrade button. An older client may still show it. With `gameplay.container_ops` available the updated server cancels those upgrade requests before the game takes payment. Use matching Kiln versions on the server and clients so both have the same templates.
  - Upgrades of your own (`Upgrade`, `StockUpgrade`, [below](#a-container-that-takes-only-some-items-and-one-that-can-be-upgraded)) are offered in its place, and the server lets only those through.
  - Setting an `UpgradeStorage` field in `TweakPlaced` keeps the upgrade, including when the look comes from another block that omitted it. Other fields keep their original values, so check both targets and recipes.
- **A look of another kind: containers.** `Visual.Like` on a `ContainerBlock` may name something that is no chest (a cabinet, a crate, a prop of your own). It is then the game's small chest with that look: its model, collision, sounds, effect and comfort. The contents are saved as a chest's are. It has no lid that moves, and it doesn't fall when the wall behind it goes. Only something that keeps things in its own way (a station, a creature) can't lend its look so: it stays what it is, and Kiln warns when the block loads. If the look has no model to copy, Kiln warns and keeps the chest's model. To choose just the model, use `Visual.Model = "item:<name>"` with an item that has one.
- **A look of another kind: seats and beds.** `Visual.Like` on a `SeatBlock` or a `BedBlock` may name something nobody can sit or lie on (a rock, a table). It gets the place, the prompt and the sequence of the game's wooden chair or bed, and a bed is one for villagers too. The spot is the chair's or the bed's, so say `Sits` or `Lies` for a thing of another height. A bed used as a seat loses its sleeping places. A bench used as a bed loses its extra seats.
- **Container crafting stock, area deposits and open-window title.** `CraftingStock = true` gives the container `InventoryCraftingStock` so stations and crafting from base storage draw from it (like Magic chests); `CraftingStock = false` takes it off even on a Magic chest starter (`Visual.Like`). `AreaDeposit = true` turns on quick-stack area deposits into base storage (and enables `CraftingStock` when `CraftingStock` is left out; refused when `CraftingStock` is `false`); `AreaDeposit = false` turns area deposits off while keeping crafting stock. `WindowTitle` is opt-in: set it and the chest screen shows that title in place of `"Storage Chest"` (any text within the game's Rename limits of 48 characters and 64 UTF-8 bytes; for the block's own name, set it to the same text as `Name`). Left out (or `""`), the block has no title: nothing is renamed and Kiln does not look for its containers. Kiln gives the title as the container's name, on the server, once for each container (by template and spot, recorded in the world's data as `DefaultLoot`'s fills are), within a few seconds of it being placed or loaded, and only to one that has no name: a player's Rename or a mod's `Items.SetContainerName` is never overwritten, and a name cleared later stays cleared. A container taken away and placed again on the same spot is not titled again.
- **What it takes, and what it can be upgraded to.** `Accepts`, `Upgrade` and `StockUpgrade`: [below](#a-container-that-takes-only-some-items-and-one-that-can-be-upgraded).
- **What a container holds when it is placed.** `DefaultLoot` is a loot table (a `lootTables` block by name, or one written in the block: [item-blocks.md](item-blocks.md)). Kiln rolls it on the server and gives the stacks into the container, once for each container: it looks through the world every second for containers of the block, and records each it fills, by template and spot (to 1/16 m), in the world's data (`WorldData`, a bundle of Kiln.Blocks'; it reaches the disk with the world save that holds the container). A restart, a mod reload, or taking the container away and placing it again on the same spot fills nothing again, and what a player took out stays out. A new spot is a new fill, so for a container players can make, each placement is a fill: give a loot container no `Recipe`, or place it from code (`Build.PlaceProp`). The game's own `DefaultInventory` isn't used: it puts its stacks in twice at placement and sets the inventory back to them at every load. What does not fit is lost; the world's Loot Amount setting does not scale the table. The log says `blocks: <mod>: container <block> ... default loot scrap x3, twigs x2`.
- **Its lid.** The game's lid is a toggle animation (`ToggleAnimation`: two states of the container's animation graph) that using the container flips. `Lid = new LidBlock { Moves = false }` takes it off: the container still opens its screen and nothing moves. With a rigid or differently-rigged `Visual.Model` (and no explicit `Graph` or states), Kiln removes the starter's animation graph whether or not `Lid.Moves = false` is set, so the model should draw without a lid animation (not yet seen in a real game; the starter's collision stays); an `"item:<name>"` whose model shares the starter's skeleton keeps the lid as-is. `Graph`, `OpenState` and `ShutState` (GUIDs: `kiln catalog graphs` lists the game's graphs with their states) name another graph and its two states; a state left out is the game's (every game lid and door uses the same two). The graph has to be one the container's model is skinned for, which is what a game graph of another container is for: a cooked glTF model of your own is rigid, so combining it (or a known rigid item) with `Lid.Graph` or explicit states contradicts itself and Kiln warns and leaves the animation graph in place (a rigid model most likely won't draw). If you supply a skinned model of your own by GUID and want to keep the starter's lid, say so explicitly with `Lid` (`Graph`, `OpenState`, or `ShutState`, e.g. `Lid = new LidBlock { OpenState = LidBlock.Open }`): Kiln keeps the animation graph and warns that a model not skinned for it most likely won't draw. For a model with a lid of its own, see [A lid and a door of your own](#a-lid-and-a-door-of-your-own). The lid is a client sight.
- **A door's swing and sides.** The game's door has a front way and a back way to swing (`DirectionalInteraction`: the state it plays when used from the front, and from the back). `Opens = DoorSide.Front` makes both ways the front swing, as the game's doors that swing one way only have it; `Back` the back swing; `Both` (the wooden door's) swings away from whoever uses it. The angle is in the animation: the game's data has no angle to set (an [animation of your own](#a-lid-and-a-door-of-your-own) opens as far as you make it). Because a game door's directional interaction, moving collision panels and path blocking all depend on its starter's animation graph, Kiln keeps that graph and warns when a `DoorBlock` sets `Visual.Model`; a rigid model on a door most likely won't draw (use `Visual.Like` to name a game door, or give the door [a model and an animation of its own](#a-lid-and-a-door-of-your-own)). `Sides` is Kiln's: `Front` or `Back` declines a player on the other side of the door, the way Kiln's other checks decline (`OnRefused` runs), so a door that is a wall from one side. The front is the door's own +z side, turned with it (a door placed at yaw 0 has its front towards +z). The swing is a client sight.

### Looks by contents
Since 1.0.0. A container can look like what is in it: an empty shelf, one with a few things on it, a full one. `Looks` is a list, the first look whose conditions are met shows, to every player, and with none met the container shows its own. No code runs in your mod.

```jsonc
{ "format": 1, "containers": { "bookshelf": {
    "name": "Bookshelf", "slots": 16,
    "visual": { "model": "item:Prop_Decoration_T1_Shelf_Carved_Wooden" },
    "looks": [
      { "model": "item:Prop_Decoration_T0_Shelf_Roughwood", "fullAtMost": 0 },
      { "model": "item:Prop_Decoration_T5_Shelf", "fullAtLeast": 0.75 }
    ] } } }
```
```csharp
Blocks.Define("bookshelf", new ContainerBlock
{
    Name = "Bookshelf", Slots = 16, Visual = new VisualBlock { Model = "item:Prop_Decoration_T1_Shelf_Carved_Wooden" },
    Looks =
    [
        new ContainerLook { Model = "item:Prop_Decoration_T0_Shelf_Roughwood", FullAtMost = 0 },    // empty
        new ContainerLook { Model = "item:Prop_Decoration_T5_Shelf", FullAtLeast = 0.75 },          // 12 of its 16 slots and more
    ],
});
```
This works as it is, with three shelves of the game. Put your own models in their place: `"model": "models/bookshelf-full.glb"`, a file in your mod's folder that `kiln cook` finds by itself in `blocks/*.json`.

| Field | Meaning |
|---|---|
| `model` | a `.glb` or `.gltf` of your mod, `item:<name>` (an item's model), `prop:<template name>` (a placed piece's) or a model's GUID |
| `fullAtLeast`, `fullAtMost` | the share of its **slots** that hold something, 0 to 1. `fullAtMost: 0` is empty, `fullAtLeast: 1` full. How many items are in a slot doesn't count |
| `holds` | it holds at least one of these items, named as everywhere in Kiln: `"game:*_food_*"`, `{ "where": { "category": "food" } }`, or a list of them |

A look with two conditions needs both. One without any always fits, so it goes last. A shelf that shows bread when there is bread on it, and else how full it is: put the `holds` look first.

- **Few changes.** Twenty stacks moved in one go are one change of the picture. Kiln queues a check when the contents have been still for 0.4 s or after 2 s of continuous sorting. It checks up to 16 containers per step and changes each at most once a second.
- **Unavailable items.** If the item list is still missing after 10 seconds or a selector fails, Kiln warns and skips that condition's look. Other looks keep working. Kiln retries the selector and checks the affected containers again when it succeeds.
- **The models must fit the container.** A chest whose lid moves is drawn with a skeleton and takes only models with the same one (another chest of the kind). For any other model give the container a `visual.model` without a lid, as above, or `"lid": { "moves": false }`. A model that doesn't fit is refused in the player's game, and the container keeps its own look; it never disappears.
- **Only the picture changes:** not the collision, the slots, the name or what is inside. No item is touched.
- **Your code goes first.** A model a mod sets on one placed container ([`PropModels.Set`](../services/prop-model.md)) shows until it is taken back. `PropModels.TryGet` says what a container shows now.
- **Nothing is saved.** After a restart Kiln looks at the contents again. Without the mod or without Kiln, and in the game of a player without Kiln, the container shows its own look.
- **What it costs.** Nothing without looks. With them the server lists the world's containers once a second in one pass, however many kinds have looks, and reads at most 16 containers a step. A change is 41 bytes to each player.
- **What players need.** `clients: kiln` with models of the game, `clients: mod` with a model of your own.

### A container that takes only some items, and one that can be upgraded
Since 1.0.

```csharp
Blocks.Define("large-pantry", new ContainerBlock { Name = "Large Pantry", Slots = 48, Accepts = ItemSelector.Where("category", "food") });
Blocks.Define("pantry", new ContainerBlock
{
    Name = "Pantry", Slots = 16, Accepts = ItemSelector.Where("category", "food"),
    Upgrade = new ContainerUpgrade { To = "large-pantry", Needs = new Dictionary<ItemRef, int> { ["Material_T1_Twigs"] = 20, ["Material_T1_Metal_Scraps"] = 5 } },
    StockUpgrade = new ContainerUpgrade { Needs = new Dictionary<ItemRef, int> { ["Material_T1_Metal_Scraps"] = 10 } },
});
```
```jsonc
{ "format": 1,
  "containers": {
    "large-pantry": { "name": "Large Pantry", "slots": 48, "accepts": { "where": { "category": "food" } } },
    "pantry": { "name": "Pantry", "slots": 16, "accepts": { "where": { "category": "food" } },
      "upgrade": { "to": "large-pantry", "needs": { "Material_T1_Twigs": 20, "Material_T1_Metal_Scraps": 5 } },
      "stockUpgrade": { "needs": { "Material_T1_Metal_Scraps": 10 } } } } }
```

**`Accepts`** is an `ItemSelector`: an item, a glob, a registry selector (`where`, `has`, `hasNot`), or a list of them. It counts for every way a player puts something in: dragging, half or part of a stack, a swap (the item that would go in is what counts), "move all", quick stack and the area deposit. With the buttons, what fits the filter goes in and the rest stays with the player. A refused player reads why in their language. What is inside already stays, and can always be taken out. A mod's own calls (`Items.Give`, `Items.Move`) and `DefaultLoot` are not refused: ask `Containers.Accepts(container, item)` first if it matters. One placed container can have a filter of its own: [inventory.md](inventory.md#one-containers-own-settings).

**`Upgrade`** is another container block, of this mod or (`"other-mod:name"`) of another. The storage window shows the game's own upgrade button with your price; the materials come from the player's bag and their base's crafting stock, and the button shows once the player knows one of them. The other container then stands in the same place with the same name and items, and what was set on this one container goes over to it. It is a **new entity**: what your mod keeps by `EntityId`, or protects by it, has to follow. `ContainerUpgradedEvent` gives both.
- The target needs at least as many slots as the original. Otherwise Kiln leaves the button out and logs a warning. An eight-slot container can grow too.
- Without `Upgrade` there is no button. The game's own upgrades would turn your container into one of the game's chests, so a `ContainerBlock` never offers them, unless you set `UpgradeStorage` yourself with `TweakPlaced`.

**`StockUpgrade`** makes this container crafting stock for its base. It keeps its look, slots, items and entity. The setting is saved with the world and rests while your mod is absent. Taking it down returns the original item. The price is never refunded. **To keep the upgrade when the player moves it, use `Upgrade` to a second `ContainerBlock` with `CraftingStock = true`.** Outside a base the upgrade is refused and nothing is paid. A container that starts as crafting stock can't have this upgrade.

- **Two requests for the same container** can reach the server in one step, even from different players. Kiln accepts one upgrade and refuses the other before taking materials. A mod can check `ContainerUpgradeRefusedEvent.Reason` for `ContainerUpgradeRefusal.Busy`. The player can try again next step on the container that stands there then. A paid stock setting from an earlier step follows the larger container.
- **Refuse an upgrade** with `ContainerActionEvent` (its action is `Upgrade`): it comes first, and a cancelled one costs nothing. The `BuildCost` rule at 0 makes these upgrades free, as it does the game's.
- **Read it back** with `Containers.Of(container)`: `Upgrade` and `StockUpgrade` are what its window offers now.
- **Without the mod** the container stays in the world as a plain one with everything in it, takes every item and is no crafting stock; with the mod back it is as it was, the paid upgrade too. That goes for the larger container as well. Without Kiln, or with a Kiln before 1.0, the game leaves out a mod's containers and what is in them, as before: Kiln 1.0 doesn't change that.
- **Players** need Kiln 1.0 and not your mod to see the buttons. With an older Kiln they have the container and no upgrade; without Kiln they can't join a server with containers of a mod, as before. A filter or crafting stock set on one of the game's chests works for every player, also without Kiln: the server decides, and an item that was refused is back in the bag after a moment.
- **If the server stops**, Kiln records paid stock upgrades during normal save staging even before the next tick. A crash before the world and its settings are saved together can still leave an upgrade unpaid or unrecorded. The upgrade never moves the contents.
- Checked against the game's code and with tests that stand in for the game; nobody has pressed the buttons in a game yet.

### A lid and a door of your own
Since 1.0.0. A chest or a door with a model **and** an animation you made: `Visual.Animated` names both. The game does the rest, as with its own: it decides who may open it, opens and closes it, and tells every player. Kiln adds no rule, no state and no message of its own.

```csharp
Blocks.Define("toolbox", new ContainerBlock { Name = "Toolbox", Slots = 20,
    Visual = new VisualBlock { Animated = new AnimatedModel { Model = "toolboxBody", Graph = "toolboxLid" } } });

Blocks.Define("workshop-door", new DoorBlock { Name = "Workshop Door",
    Visual = new VisualBlock { Animated = new AnimatedModel { Model = "doorBody", Graph = "doorSwing" } } });
```
```jsonc
{ "format": 1,
  "containers": { "toolbox": { "name": "Toolbox", "slots": 20, "visual": { "animated": { "model": "toolboxBody", "graph": "toolboxLid" } } } },
  "doors": { "workshop-door": { "name": "Workshop Door", "visual": { "animated": { "model": "doorBody", "graph": "doorSwing" } } } } }
```
`Model` and `Graph` are the names of two steps of `assets/cook.json` (or GUIDs).

**1. Make the model.** One glTF file with the mesh skinned to a few joints: a root that stands still, and a joint for the lid or the leaf. Its animations are the closed pose, and for each way it opens: opening, the open pose, and closing. A chest has one way. A door has two, `front` and `back`, and swings away from whoever uses it.

**2. Cook it.** The steps are those of any animated model ([models.md](models.md#skinned-models), [animations.md](animations.md#a-recipe)), and the graph step has `furniture` in place of `states`:
```json
{ "format": 1, "steps": [
  { "tool": "animcook", "op": "skeleton", "name": "doorRig", "gltf": "door.glb" },
  { "tool": "animcook", "op": "clips", "skeleton": "doorRig", "gltf": "door.glb", "clips": {
      "door-shut":  { "animation": "Shut" },
      "door-push":  { "animation": "Push" },  "door-pushed": { "animation": "Pushed" }, "door-pull-back": { "animation": "PullBack" },
      "door-pull":  { "animation": "Pull" },  "door-pulled": { "animation": "Pulled" }, "door-push-back": { "animation": "PushBack" } } },
  { "tool": "animcook", "op": "graph", "name": "doorSwing", "skeleton": "doorRig", "furniture": {
      "kind": "door", "closed": "door-shut", "leaf": "Hinge",
      "front": { "open": "door-push", "opened": "door-pushed", "close": "door-pull-back" },
      "back":  { "open": "door-pull", "opened": "door-pulled", "close": "door-push-back" } } },
  { "op": "model", "name": "doorBody", "gltf": "door.glb", "skeleton": "doorRig", "materials": "gltf" } ] }
```
A chest's graph step is shorter: `"furniture": { "kind": "lid", "closed": "box-shut", "lid": { "open": "box-lift", "opened": "box-up", "close": "box-drop" } }`.

| Key | Meaning |
|---|---|
| `kind` | `lid` for a container, `door` for a door |
| `closed` | the clip of the closed pose |
| `lid`, or `front` and `back` | a way it opens: `open` and `close` play once, `opened` is held while it is open. A door with `Opens` set to one side needs only that way |
| `leaf` | doors: the joint the solid part follows |
| `blend` | seconds one clip fades into the next (default 0.3; above 60 s Kiln warns). The way out of an `open` or `close` clip takes at most that clip's length |

`tools/animcook/samples/make_furniture.py` in Kiln's repository writes a chest, a door and a double door with a recipe for all three: `python3 make_furniture.py mod <folder>`.

**3. Put a door's leaf where the game's is.** What a player bumps into is not your mesh. It is the solid leaf of the game's door you start from, and it follows the joint you name in `leaf`. So in the closed pose that joint should sit where the game's door hangs its leaf, or the solid collider can block beside the door you see. Kiln checks it against the tested tolerance (15 cm, 5 degrees, 0.1 scale), warns with the right place if it sits farther away, and still applies your door ([limits](limits.md#known-to-work-and-above-it)).
- The game's wooden door (the default): the joint at **(0.75, 1.516, 0)** in glTF's axes, metres, with no rotation. The leaf goes from there towards -x, and its solid part is 1.8 x 2.5 x 0.2 m.
- A bone from Blender usually has a rotation. Then add an empty child bone at that place with no rotation, and name it in `leaf`.
- A double door (`Like` one of the game's) has two solid leaves, so name a joint for each: `"leaf": { "FootL": "HingeL", "FootR": "HingeR" }`. The names are the game's; the message of a missing one says which your starter has. Where they hang depends on the starter:

| `Visual.Like` | `FootL` | `FootR` | Rotation (glTF) |
|---|---|---|---|
| `Prop_Door_Large_Steel_Crafted` (the sample's double door fits this one) | (1.75, 1.75, 0) | (-1.75, 1.75, 0) | none |
| the other double doors players build (`Prop_Door_Large_Wood_Crafted`, `…_T0_…`, `…_T1_…`, `…_T5_…`, `…_Castle_…`, `…_Desert_…`, `…_Steppe_…`) | (-1.75, 1.75, 0) | (1.75, 1.75, 0) | 0, 1, 0, 0: half a turn around the up axis |

A chest has nothing to line up: its solid part is the game chest's and stands still.

**All or nothing.** Kiln shows your model and your animation together, or neither. When something is missing or incompatible, the block still works, looks and moves as the game's chest or door it starts from, and the mod's log says what is wrong and what to do. A still leaf joint or a leaf resting outside the tested tolerance warns and still cooks/applies as asked.

Good to know:
- `Visual.Model` is then only the picture: the ghost while placing, the icon and the item on the ground. `Visual.Like` picks the game's chest or door to start from, and its collision stays.
- `Visual.Like` with the name of such a block of yours gives another block the same look and movement. What that other block says itself goes first. With its own `Visual.Model` it shows that one. With `Lid.Moves = false`, another `Lid.Graph` or other states, a `TweakPlaced` of the model or the graph, or a manifest without `clients: mod`, it starts from the game's chest or door instead, and the log says which of these it was. So giving an old chest an animation never breaks a block that looks like it.
- Leave `Lid` out, or keep it empty. `Lid.Moves = false`, another `Lid.Graph` or other states contradict the look and are refused.
- The manifest says `clients: mod`: every player needs the mod, and the launcher cooks it before the game starts. It needs Kiln 1.0 on both sides: an older one refuses the block. So put `"kiln": ">=1.0.0"` under `dependencies` ([manifest.md](manifest.md)), and players with an older Kiln read that in plain words. **The server needs a door cooked too** (`kiln cook <server>/kiln/mods/<mod> --game <server>`, [cooking.md](cooking.md)), since it moves the solid leaf; it skips the model. A chest needs nothing there.
- **Joining a server.** A door is solid on the server, which moves it with your animation. So a player whose game has another version of the door, or has not cooked it, is told so and not let in, as with [NPC bodies](npc-blocks.md): the message names the mod and the door. With `modSync` `off` the server lets them in; they see the game's own door there, which opens the same ways but not exactly as yours does. A server that could not take your door uses the game's, and turns nobody away. A chest's lid is only seen, so it never keeps anyone out.
- The check is made when a player joins. After you reload a changed door on a running server, players who are already in have to join again.
- What counts as the same door is what you wrote: the steps, the GUIDs and what the glTF files hold. Another machine, operating system or line ends in a text `.gltf` make no difference. Saving the glTF again from your 3D program usually does, so give the server and the players the same build of your mod.
- A door used again while it still moves finishes opening, then closes. Someone who arrives while it is open sees it open once more.

**Not seen in a game yet.** The cook and everything Kiln checks are tested; nobody has watched such a chest open or walked through such a door. Try these first and tell us: whether the solid leaf is where the door is drawn, closed, half way and open; a door used twice quickly; a second player who joins while it is open; and villagers and water at your door.

### Furniture the game already has
Since 1.0. A `GameFurnitureBlock` (`gameFurniture` in `blocks/*.json`) names pieces the game already has and gives them storage, a prompt or a place to sit. It counts for every such piece a player placed, the ones that stood in the world before your mod came too. No piece is replaced, moved or placed anew, and players need nothing new in their build menu.

```csharp
var mirrors = Blocks.Define("mirrors", new GameFurnitureBlock
{
    Pieces = ["Prop_Decoration_T5_Mirror_*"],
    OnInteract = new InteractBlock { Verb = InteractVerb.Inspect },
});
// said once, for every mirror there is and every one still to come
GameFurniture.OnUse(mirrors, use => Log.Info($"{use.Player} looks into {use.Entity}"));

// a tub to sit in, which heals whoever does
Blocks.Define("baths", new GameFurnitureBlock
{
    Pieces = ["Prop_Decoration_*_BathroomTub"],
    Sits = new SpotBlock { At = new(0, 0.35f, 0), Facing = 0 },
    OnInteract = new InteractBlock { Effects = [new EffectBlock { Heal = 50 }] },
});

// carved cabinets hold food, and the area deposit fills them
Blocks.Define("pantries", new GameFurnitureBlock
{
    Pieces = ["Prop_Decoration_T1_Cabinet_Carved_*"],
    Holds = new FurnitureStorage { Slots = 48, WindowTitle = "Pantry", Accepts = ItemSelector.Where("category", "food"), AreaDeposit = true },
});
```

```json
{
  "gameFurniture": {
    "mirrors": { "pieces": ["Prop_Decoration_T5_Mirror_*"], "onInteract": { "verb": "inspect" } },
    "baths": {
      "pieces": ["Prop_Decoration_*_BathroomTub"],
      "sits": { "at": [0, 0.35, 0], "facing": 0 },
      "onInteract": { "effects": [{ "heal": 50 }] }
    },
    "pantries": {
      "pieces": ["Prop_Decoration_T1_Cabinet_Carved_*"],
      "holds": { "slots": 48, "windowTitle": "Pantry", "accepts": { "where": { "category": "food" } }, "areaDeposit": true }
    }
  }
}
```

- **`Pieces`** are named by the item that places them: a `GameItems` constant, `"other-mod:name"`, or a pattern with `*` over the game's item names. Only pieces a player placed count, not the ones that belong to the world.
- **`Sits`** is a place in the piece's own axes, as a seat block's. One player at a time.
- **`OnInteract`** is [an interaction](#furniture-and-interactions) with two things missing, because the game reads them from a piece's template and that stays the game's: `Toggle`, and `Requires.Uses`. Everything in `Requires` is checked by Kiln on the server here, `Item` and `Time` too. So the prompt always shows, and `OnRefused` can answer any refusal.
- **`Holds`** makes each piece a chest: `Slots` (whole rows of 8, up to 128), `WindowTitle`, and `Accepts`, `CraftingStock`, `AreaDeposit` and `Looks` as [a container block](#furniture-and-interactions) has them. `Containers`, `Items` and the container events work with a piece as with every chest. It has no storage upgrade of the game's. A piece that has an inventory or a prompt of its own stays the game's.

**Chairs, stools and benches need no mod.** The game's own chairs, stools, benches, toilets and beds already have a prompt, and players can sit or lie on them without any mod. A piece with a prompt of the game's own keeps it: a workbench or a chest can't become something else this way.

One piece has one prompt: it is a chest, a seat or something to press. When two blocks name the same piece, the one defined later counts, and the log says so when they are of two mods. A prompt that another mod put on a piece with `Offers` stays there.

What there is can be asked on the tick thread:

```csharp
if (GameFurniture.Of(entity) is { } piece)
    Log.Info($"{piece.DisplayName}: {piece.Block}, {piece.Status} {piece.Why}");
if (Blocks.Find("mirrors") is BlockHandle<GameFurnitureBlock> known)
    Log.Info($"{GameFurniture.Placed(known).Count} mirrors stand in this world");
```

`Settings` and `Interaction` of the answer are what the block says. `Status` is `Waiting` for a step or two (longer while a large world loads), then `Ready` or `Refused`.

**What players see.** A 1.0 server supplies the seat, the game's interaction and the inventory. Use a game `Verb` and `clients: none` for players on 33.x or without Kiln. They should see the original model and the game's prompt and storage window. A custom `Prompt` needs [prompt sync](offers.md) on a compatible Kiln client. [Looks by contents](#looks-by-contents) needs Kiln 1.0 and the model on the player's side. A 1.0 client joining a 33.x server sees what that server loaded, including ordinary boxes from a 1.0 save. The client alone adds no seats or storage.

**Without the mod** the pieces are what they were. Nothing about a prompt or a seat is saved, so there is nothing to clean up. A mod that unloads takes both off again; a place somebody is sitting on goes when they get up.

#### What becomes of the items
The game has no place in a save for what a cabinet holds. So Kiln saves a piece that holds something as one of the game's own storage boxes, and it is itself again when the world loads with your mod. An empty piece is saved as the game always saved it.

| What happens | The items |
|---|---|
| You fill, empty and refill a piece, then reload with the mod | A successful save keeps one record. Each saved stack returns to its slot in the piece. |
| You remove the mod or Kiln, or open the world on 33.40 | Each filled piece is a storage box in the same place. A shelf's box may hang in the air. Players can take the items out. |
| You save there and return to 1.0 with the rule | The piece comes back with the contents the box had at the last save. |
| A mod unloads or stops naming the piece while the world runs | A filled piece keeps its storage prompt until emptied. Without a storage rule at the next load, a filled piece becomes a box. Empty pieces lose the prompt. |
| A second mod names it | The later definition wins. A seat or another use waits until the piece is empty. |
| You change `Slots` | The new size applies on the next load. Occupied rows stay through the highest used slot. The game uses rows of eight, so 0 gives 8 and anything above 128 gives 128. |
| A player tries to dismantle a filled piece or undo its placement | The game checks the inventory for dismantling. Kiln also refuses pickup by undo while the piece holds items. Filled pieces get the game's protection from damage. |
| A mod or admin calls `Build.RemoveProp` | Set `KeepFilledContainers` to protect filled pieces. Otherwise the items go with the piece. `Build.Undo` of that removal restores both. |
| You copy and paste a schematic | The copy is empty. The original keeps its contents. |
| You give up the base | Empty the pieces first. The world save drops pieces outside a base, including chests. |
| The game build lacks a required hook or the world has no usable box template | No piece gets new storage. Filled pieces already saved as boxes remain boxes. |
| Kiln reports that a piece could not be saved safely | **Stop playing and restart immediately.** World saves stop for that session. Changes since the last successful world save, including later deposits, will be lost. |
| The server stops during a save | Recovery depends on the last complete world file. Tests stopped the server before and after a write. They did not interrupt the file write itself. |

If saving stops, Kiln warns players as they play or join and repeats the warning every five minutes. Mods can read [`Saves.SavingStopped`](../services/saves.md#when-world-saving-stops) or listen for `WorldSavingStoppedEvent`.

A player name also makes an empty piece save as a box. A mod's default title alone does not. The largest game box has 72 slots. Saved rows beyond that can survive a round trip, but the box window may hide them. Empty those rows before removing the mod. This covers items the game still knows. A mod's own `InstanceData` may stay behind when the holder changes between a box and a piece.

Kiln scans when the blocks resolve and again about ten seconds later. It then follows pieces as they come and go. If the game cannot report those changes, Kiln repeats the scan about every ten seconds. With no such block it installs no furniture hooks or listeners.

**Still to check in game.** A bot exercised the dedicated server with an earlier build. Player screens, windows over 72 slots, sitting poses, removal and undo with a player, simultaneous users, unloading during use, mixed clients, hosted worlds and the revised save hooks still need a game run.

### From code
```csharp
var box = Build.PlaceProp("my-mod.lockbox.prop", position);   // furniture's template is <mod>.<block>.prop
Barber.Wear(player, shortCrop);                                // hair or beard blocks on a character
```

### Saves
Placed furniture is a placed prop: in a base it comes back after a restart with what a container holds, outside one the world's save keeps none of it. It needs your mod for that: loading a world without the mod, or while the mod or that block fails to load, the game skips what it does not know, and a chest goes with the items in it (read from the game's code, not tried yet). So copy the world and empty the chests before you remove the mod, drop a block or rename one without `Was`. A door comes back shut, as the game's own doors do. A container's default loot is recorded in the world's data once given, so it comes back with what is left in it; the record is kept with that world, not the mod, so a world played with the mod removed and back doesn't fill again.

Each rolled stack's progress is saved with the inventory, including a native inventory commit whose normal item callback has not run yet. The journal is staged again after the save's final simulation, before the game takes its snapshot. This needs kiln.items' result-peek function and kiln.saves' final Post staging; without either, default loot gives nothing and the log says why. Closing and reopening the same hosted world reads its saved progress again.
Pending stacks keep their item GUIDs, so an item's `Was` rename does not strand a partially filled container. Older name-only records are backfilled from the current item registry, or an unambiguous explicit `Was` alias. An unresolved or ambiguous name leaves its roll pending and is reported; Kiln does not guess another item.

### What players' games need
`clients: kiln`: new items and templates on the game's art, with [a PNG icon of your own](blocks.md#a-png-icon-of-your-own) too (since 1.0). A model of your own or `Provides` needs `mod`. Default loot, `Sides` and the checks of `OnInteract` are the server's, and ask nothing of a player's game.

Not proven with a client: the lid and the door moving, in the swing `Opens` says, with `Lid.Graph` and its states, and with a model and an animation of a mod's own; that a container, bed, seat or animated prop with a rigid `Visual.Model` draws and shows its placement ghost on a player's screen; that a player's use of a door on its back side is declined without a stuck prompt; that a player opens the cache and sees what it was given. The lab proves the template's fields, and that the game's interaction code accepts a guest on the front side and Kiln declines one on the back.

### Mistakes
```
blocks/house.json: block door bad-count, onInteract.requires.count: 0 is outside 1..65535
blocks/house.json: block door refused-lock, onInteract.onRefused: only Kiln's checks (requires.when, unless, if) can refuse with effects: the game's own lock refuses in the player's game, where nothing runs
blocks/house.json: block container barrel, lid: it doesn't move (moves = false), so a graph and states have nothing to do: leave them out
blocks/house.json: block container toolbox, lid.moves: visual.animated brings a lid that moves: leave one of the two out
block workshop-door, visual.animated: the model doorBody and the graph doorSwing have different skeletons: name the same one in both steps of assets/cook.json. Until then it looks and moves as Prop_Decoration_T0_Door_Wooden
blocks/house.json: block container cache, defaultLoot.entries: a loot table with no entries drops nothing: give it at least one
```

### Test
`mods/tests/furniture-test` runs on a dedicated server with no player: what the templates say, interactions through the game's own interaction code with a spawned character as the guest (accepted, declined by the game's lock, by the time of day and by Kiln's checks, effects once accepted, an item used up), C# and JSON the same, the errors a mistake gets, and what a restart keeps. It also runs default loot (filled once, not again after a restart, nor when placed again on the same spot, nor when a player took something out), a barrel's lid, a door's swing and sides (a guest on each side), a prop with three boxes (what its template holds and that it places), and a crafting prop (its place in the game's table, the station's mask with and without the prop near, the recipe running only with it near; the code's twin from the second start). Start it twice. It logs `furniture-test: PASS` and `FAIL` lines and `furniture-test done: N PASS, M FAIL`.

The save-boundary test stages the real WorldData bundle from the first of two item callbacks, while both container tasks are still pending, and checks the blob before requesting a game save and restarting. It calls the existing staging method through test-only reflection because `Saves.Request` queues its work for a later step; that call alone would not exercise this interval.
Another fixture queues a grant from the request-time save event: the initial stage sees an empty inventory, and the final Post stage must journal the subsequent simulation's commit before its callback. The committed manifest and a restart must preserve exactly one grant.

### Text players write on it
Since 1.0. `Texts` gives a placed thing places where text stands, and `Write` in its interaction lets players type it: signs, graves, labels. A page of its own: [signs players can write on](placed-texts.md).

## Upgrade stations
Since 0.2.0-dev.30. A placed thing whose use raises an item's rarity: `Upgrade` on its interaction runs one
step of a rarity upgrade rule (`RarityUpgradeBlock`, [item-blocks.md](item-blocks.md#rarity-upgrades-rarityupgradeblock)) on the
server, paid by the player. Sample: `mods/samples/RarityAnvil` (C#, and `blocks/twins.json` as data).

```csharp
Blocks.Define("standard-upgrades", new RarityUpgradeBlock
{
    Items = ["Weapon_*", "Armor_*"],
    Steps =
    {
        [Rarity.Uncommon] = new UpgradeStep { Cost = { [GameItems.Material_T1_Metal_Scraps] = 10 } },
        [Rarity.Rare]     = new UpgradeStep { Cost = { [GameItems.Material_T1_Metal_Sheets] = 5 }, Chance = 0.9 },
    },
});

// the item in the player's hand: every player
Blocks.Define("rarity-anvil", new PropBlock
{
    Name = "Rarity Anvil", Visual = new VisualBlock { Like = GameItems.Prop_Decoration_Comfort1_T0_Table_Medium },
    Recipe = new RecipeBlock { Needs = { [GameItems.Material_T1_Metal_Sheets] = 10 } },
    OnInteract = new InteractBlock { Prompt = "Upgrade held item", Upgrade = new UpgradeAction { Rule = "standard-upgrades" } },
});

// a window that lists the player's gear: Kiln players (others get the held item)
Blocks.Define("rarity-forge", new PropBlock
{
    Name = "Rarity Forge", Visual = new VisualBlock { Like = GameItems.Prop_Decoration_Comfort1_T0_Table_Medium },
    OnInteract = new InteractBlock { Prompt = "Upgrade gear", Upgrade = new UpgradeAction { Rule = "standard-upgrades", Target = UpgradeTarget.Choose } },
});
```
```jsonc
{ "format": 1,
  "props": {
    "rarity-anvil": { "name": "Rarity Anvil", "visual": { "like": "Prop_Decoration_Comfort1_T0_Table_Medium" },
      "onInteract": { "prompt": "Upgrade held item", "upgrade": { "rule": "standard-upgrades" } } },
    "rarity-forge": { "name": "Rarity Forge", "visual": { "like": "Prop_Decoration_Comfort1_T0_Table_Medium" },
      "onInteract": { "prompt": "Upgrade gear", "upgrade": { "rule": "standard-upgrades", "target": "choose", "range": 6 } } } } }
```

- **`rule`**: a `rarityUpgrades` block of this mod by name, or `"other-mod:name"`. A name no loaded mod defines is an error once
  the mods have loaded (`block rarity-anvil, onInteract.upgrade.rule: no loaded mod defines the rarity upgrade ...`).
- **`target`**: `held` (the default) upgrades the item in the player's hand: a weapon, shield or tool on the action bar (armour and
  rings are worn, not held: use `choose` or code for them). `choose` opens a window on the player's game that lists every piece of
  gear they carry with its next step, cost and chance, and an Upgrade button for each one the rule takes and they can pay for; the
  window comes again after each upgrade with the new prices. A player whose game cannot show it (no Kiln, or a Kiln older than
  0.2.0-dev.30) gets `held` instead.
- **`range`** (1 to 64 metres, default 6): with `choose`, how far from the station the player may stand when the pick arrives.
- **What the player plays**: without `plays` the hand on it (`toggle`), which replaces what the look's own use did: a station
  kind's crafting menu does not open. `plays` says otherwise. An upgrade and a `toggle` together are refused.
- **What the server checks**: everything. The rule, the cost and the chance are `Items.UpgradeRarity`'s
  ([../services/items.md](../services/items.md#upgrading-rarity-v8-since-020-dev30)): `GearUpgradingEvent` handlers can change the
  price or cancel, and the server rolls the chance. A window's pick is taken only for an item the server listed in that window
  (a token per player, for 2 minutes), from a player still within `range` of that station, for an item still in their inventory.
  Nothing a player's game sends can name another item, another price or another rule.
- **What the player is told**: a toast on a Kiln player's game, a server chat line for others (`Kiln.Chat`): the new rarity and
  that the new enhancement waits at a workbench (or is unlocked, with a step's `unlock`), what was paid, a failed roll and its
  chance, or why nothing happened (not enough, at the rule's top, no enhancement slot, the station does not take the item).
- **Requirements** (`requires`) and `effects` work as on any interaction: a refused player is not upgraded.

### From code
```csharp
var action = new UpgradeAction { Rule = "standard-upgrades" };
UpgradeStation.Offer(blacksmithTable, action, out var why);          // an "E" prompt (the game's word Use) on any entity of the world
UpgradeResult? r = await UpgradeStation.Use(player, station, action); // as if the player used a station: a chat command, an NPC
```
`UpgradeStation.Offer` puts the use on an entity that has no offer of its own, through `Offers` ([offers.md](offers.md)): no new
template, so it works with players without Kiln. `Items.UpgradeRarity` is the call for any other trigger. Capability
`blocks.upgrade_station` (follows `items.gear.upgrade`).

### What players' games need
A prop or station of your own is a new template: `clients: kiln` (Kiln on the player's game, not your mod). The upgrade, its cost
and what the item becomes are the server's and the game's own state: the item's colour, its "LEVEL x/y" and its enhancement
slots are what every player's game shows of it. The window is drawn by Kiln on the player's game (no mod needed there).
An offer on an existing entity (`UpgradeStation.Offer`) needs nothing on the player's game.

Not proven with a client: the whole player loop (the prompt, the hand on it, the toast or chat line, the window and its button,
the item's new colour and enhancement slot without re-joining, the workbench's unlock after an upgrade, the durability bar). The
guided client checks `equip.c1` to `equip.c4` cover them (`mods/tests/client-pass/EquipStation.cs`).

### Mistakes
```
blocks/anvil.json: block prop rarity-anvil, onInteract.upgrade.rule: names a rarity upgrade (rarityUpgrades): a block of this mod or "other-mod:name"
blocks/anvil.json: block prop rarity-anvil, onInteract.upgrade.range: 0 is outside 1 to 64 metres
blocks/anvil.json: block prop rarity-anvil, onInteract.upgrade: an upgrade and a toggle: each use would flip it too; use one interaction for each
```

### Test
Offline: `managed/tests/Kiln.Blocks.Tests/UpgradeStationBlockTests.cs` (the lowering, the mistakes, the JSON, the messages) and
`managed/tests/Kiln.Stations.Tests/UpgradeStationTests.cs` (the use on the test kit: held, the window and its picks, what a player is
told). Lab: `mods/tests/upgrade-station-test` (a dedicated server with no player: the template's fields, the use run with a chest
standing in for the player, the window's checks); it logs `upgrade-station-test: PASS` / `FAIL` lines and
`upgrade-station-test done: N PASS, M FAIL`.

## Materials
Sample: `mods/samples/MaterialTweaks` (C#, and `blocks/twins.json` as data). The service under these blocks: [services/worldtables.md](../services/worldtables.md).

```csharp
// what it takes to dig a game material: the server's tables only, so players need nothing
Blocks.Define("tough-logs", new MaterialTweakBlock { Material = GameMaterials.WoodRough, Strength = new StrengthBlock { Hardness = Hardness.ModeratelyHard } });

// a strength is a part: write it once, use it on several materials
var vault = Blocks.Define("vault", new StrengthBlock { Hardness = Hardness.Unbreakable });
Blocks.Define("vault-stone", new MaterialTweakBlock { Material = GameMaterials.StoneFancy, Strength = vault });

// a new building material: an id in every world, and a block item the game's walls, floors and stairs list
Blocks.Define("moss-brick", new BuildingMaterialBlock
{
    Name = "Moss Brick",
    Strength = new StrengthBlock { Hardness = Hardness.Hard, Health = 1200, Breaks = Breaks.Stone },
    Recipe = new RecipeBlock { Makes = 20, Station = GameWorkshops.Workbench, Needs = { [GameItems.Build_TerrainMaterial_T1_Stone] = 10 } },
});
```
```jsonc
{ "format": 1,
  "strengths": { "vault": { "hardness": "unbreakable" } },
  "materialTweaks": {
    "tough-logs": { "material": "WoodRough", "strength": { "hardness": "moderatelyHard" } },
    "vault-stone": { "material": "StoneFancy", "strength": "vault" } },
  "buildingMaterials": {
    "moss-brick": { "name": "Moss Brick", "strength": { "hardness": "hard", "health": 1200, "breaks": "stone" } } } }
```

| Block | Fields |
|---|---|
| `MaterialTweakBlock` | `Material` (a `GameMaterials` name, `Cell<id>`, or the material's GUID), `Strength`, `Surface` |
| `BuildingMaterialBlock` | `Name`, `Description`, `Strength`, `Roof`, `Surface`, `Icon`, `Recipe`, `Was` |
| `StrengthBlock` | `Hardness`, `Health`, `Breaks` (`None`, `Wood`, `Stone`, `Metal`), `ItemsPerBlocks`, `Drops` (an item, or `StrengthBlock.OwnBlock`) |

A strength field left out stays what it was: the game material's own, or for a new material the game's plainest material of that `Breaks` (stone when unset).

- **The materials registries (0.2.0-dev.32).** A game material's strength is also a registry field: `materials` and `terrainMaterials` (`hardness`, `health`, `breaks`, `blocksPerLoot`). A registry edit of the same field sits above a `MaterialTweakBlock`: the tweak leaves that field out, applies its others, and kiln.log names the edit ([services/worldtables.md](../services/worldtables.md), "The materials registries").

- **How hard.** A tool or an explosion has a damage per `Hardness` category; a block costs `Health / (damage × the server's mining factor × the class modifier)`. An iron pickaxe does 100 to `Soft` and `SlightlyHard`, 95 to `ModeratelyHard`, 60 to `Hard`, 50 to `VeryHard`; a stone pickaxe 60, 50, 35, 20, 5. Rough Stone is `ModeratelyHard` 250, an Iron Block `VeryHard` 2000. A category a tool has 0 for is untouched by it: the weakest enemies' strikes have 0 against anything past `SlightlyHard`.
- **Unbreakable** takes no damage from anything, tools, explosions or enemies, and can't be dismantled. The game's TNT removes 504 of 729 cells of Rough Stone; with `Unbreakable`, none.
- **Bases aren't a shelter from unowned blasts.** A player's digging, and an explosion a player caused (their thrown TNT: its crater keeps the thrower as the impact's permission check), is held to that player's base permissions. Only an **unowned** blast digs a base as far as its numbers reach: a creature's terrain damage, a barrel, a mine, a meteor, or a Kiln impact run without an owner. Hardness is what protects walls from those. Kiln's own protection zones ([`Gameplay.Protect`](../services/gameplay.md), Kiln.Rules' `NoTerraforming`) refuse unowned blasts too, over the blast's whole sphere, since 0.2.0-dev.32.37. To make a blast yourself, see [Explosions](../services/abilities.md#explosions-since-020-dev3237) and [`Terrain.Damage`](../services/terrain.md#terrain-damage-since-020-dev3237).
- **When.** The game reads these tables once at start. A block in `blocks/*.json` is in them from the first start. One defined in C# is kept and is there from the next start: its handle's `Status` says `Pending`, then `Registered`. A C# block taken out of the code still applies for one more start.
- **How many.** Custom pools below provide an alternative selector only for opt-in new shapes. A material is a byte in a cell, so the game has room for 49 new building materials, for every mod together. The build menu is tighter: a player's game lists at most 64 materials for the game's walls and has 61 of its own, so **3 new wall materials** fit across all mods (roofs: 50; placeable terrain: 8). A 65th stops the player's game, so Kiln refuses the material past the room by name, in sorted GUID order, before it takes an id; one a world already has walls of is kept as an absent mod's is, so they stay. Ids are refused past 49 the same way (KL330 says so before you ship; KL331 warns at 5 in one mod). An id may change between sessions: worlds follow the material's GUID, which comes from your mod id and the block's name. Rename with `Was`.
- **A mod taken away.** Each world remembers the materials it ran with. When their mod is absent, Kiln keeps them in the tables, so the walls stay, dig as before and draw the shader's fallback; enable the mod again and they're as they were. `WorldTables.Forget(guid)` lets one go. A world opened in a game without Kiln loses them: the game turns cells it doesn't know into air.
- **What digging gives back.** As the game's own blocks: the first of its recipe's `Needs`, at the recipe's ratio (Rough Stone is made 100 from 2 stone, and 50 dug give a stone back). `Drops` and `ItemsPerBlocks` say otherwise; `Drops = StrengthBlock.OwnBlock` (`"drops": "block"`) gives its own block item back, one per block. Without a recipe it gives what its starting material gives.
- **Its look.** `Surface`, below. Without one a new material looks like the game's Rough Stone.

### Surfaces
Sample: `mods/samples/SurfaceSample` (C#, and `blocks/twins.json` as data; `make_textures.py` made its PNGs). The service: [services/surfaces.md](../services/surfaces.md).

```csharp
Blocks.Define("moss-brick", new BuildingMaterialBlock
{
    Name = "Moss Brick",
    Surface = new SurfaceBlock
    {
        Side = new SurfaceLayer { Albedo = "textures/moss-brick.png", Normal = "textures/moss-brick_n.png", Roughness = "textures/moss-brick_r.png", Height = "textures/moss-brick_h.png" },
        Top = new SurfaceLayer { Albedo = "textures/moss-top.png", Tiling = 2 },
        Edge = SurfaceLayer.Of(GameMaterials.StoneAncientMoonstone),     // a game material's layer, as it is
        Bevel = 0.2f,
    },
    Strength = new StrengthBlock { Hardness = Hardness.Hard, Health = 1200, Breaks = Breaks.Stone },
});

// a game material's layer with a map of your own on top
Blocks.Define("rune-stone", new BuildingMaterialBlock
{
    Name = "Rune Stone",
    Surface = new SurfaceBlock { Side = SurfaceLayer.Of(GameMaterials.StoneRough) with { Emissive = new SurfaceEmissive { Map = "textures/runes.png", Strength = 3 } } },
});

// a retexture: the same material, new pixels on the sides
Blocks.Define("snowy-logs", new MaterialTweakBlock { Material = GameMaterials.WoodRough, Surface = new SurfaceBlock { Side = new SurfaceLayer { Albedo = "textures/snowy-logs.png" } } });
```
```jsonc
"buildingMaterials": {
  "moss-brick": { "name": "Moss Brick",
    "surface": { "side": { "albedo": "textures/moss-brick.png", "normal": "textures/moss-brick_n.png", "roughness": "textures/moss-brick_r.png", "height": "textures/moss-brick_h.png" },
                 "top": { "albedo": "textures/moss-top.png", "tiling": 2 }, "edge": { "game": "StoneAncientMoonstone" }, "bevel": 0.2 } } },
"materialTweaks": { "snowy-logs": { "material": "WoodRough", "surface": { "side": { "albedo": "textures/snowy-logs.png" } } } }
```

A surface can be written inline or defined once and named, like other parts: `var moss = Blocks.Define("moss", new SurfaceBlock { ... })` and `Surface = moss` (or `"moss"`), or a `surfaces` section in JSON and `"surface": "moss"`. A data file names surfaces of its own mod.

A surface has six layers: `Side`, `Top` and `Bottom` are the faces of a block, `Edge` and `EdgeTop` its worn edges, `Noise` a layer mixed in by noise to break up repeats. On a new material a layer left out repeats `Side` (`EdgeTop` repeats `Edge`); on a retexture it stays the game's. A layer can be another one's name: `Top = SurfacePart.Side`, `"top": "side"`.

| Layer field | Value | Default |
|---|---|---|
| `Albedo`, `Tint` | PNG, sRGB; `#rrggbb` multiplies it, or is the colour without one | required, unless the layer starts from a game material's |
| `Normal` | PNG, green up as in glTF and Blender; or with `Strength`, `YDown` for a DirectX map | flat |
| `Roughness`, `Metallic`, `Reflectance`, `Height`, `Ao` | PNG (its red channel) or a value 0 to 1 | 0.8, 0, 0.5, 0.5, 1 |
| `Emissive` | PNG, `#rrggbb`, or `Map`, `Color`, `Strength` (1), `Exposure` (0.75), `Gi` (how much it lights its surroundings, 4) | none |
| `Tiling` | repeats every 4 m | 1, as most of the game's |
| `Displacement` | `Scale`, `Offset` in metres: how far `Height` pushes the surface | 0.1, -0.05 with a height map |
| `Game`, `Layer` | start from a game material's layer: what you write replaces that map, the rest stays the game's. `SurfaceLayer.Of(material, part)` | the same part |

On the surface: `Bevel` (metres, 0.01), `EdgeCurve` (0 to 1: 1 a hard edge), `NoiseRange` (where the noise layer starts and covers all, 0.33 to 0.75), `EdgeOnlySide` (true), `Mapping` (`Default`, `Wood`; a roof is always a roof), `Decoration` (a game material whose edge decoration it shows, or `"none"`). A surface whose `Side` names a game material starts from all of that material's look, decoration included.

PNGs are in your mod's folder, a power of two on both sides, 4 to 16384 (above 4096 warns: heavy on memory and cook time); maps of one layer may differ in size. Numeric knobs (`normal.strength`, `emissive.strength`, `emissive.exposure`, `emissive.gi`, `tiling`, `displacement`, `bevel`, `edgeCurve`, `noiseRange`) outside the game's usual ranges warn and still cook; scalar maps (`roughness`, `metallic`, `reflectance`, `height`, `ao`) stay 0 to 1 because they pack into 8-bit UNORM textures. Each client cooks them at start, the first time, and keeps them in `kiln/data/surfaces/cache`. The game has room for about 2,200 new streamed textures for all mods together, materials' too; a surface past that is refused by name and its material looks like Rough Stone. A map shared by layers or materials counts once.

**Its block's icon.** A new material's block item shows a block of its surface, drawn by each client at start from the side and top albedo. `Icon` (`"icon"`) gives a PNG of your own, or `"item:<name>"` for a game item's.

A mistake names the block and the field, on every side: `block buildingMaterial moss-brick (mod x), surface.side.tint: "#12345" is not a colour: "#rrggbb"`. A wrong surface refuses its block. A PNG that is missing or the wrong size is a client's to find: the material then looks like Rough Stone, and kiln.log says why. `kiln lint` says so first ([KL333](lint.md#kl333-surface-texture), KL501, KL503), and also when a map's channels or colour space aren't what it's read as.

### Shapes
A shape of your own: by default it uses the same wall/roof pool as the game's shapes. Set `MaterialPool` to opt only the new shape into a custom building-material pool.
```csharp
string[] Row(string cells) => [cells];
Blocks.Define("arched-window", new BlueprintBlock
{
    Name = "Arched Window Wall",
    Cells = [Row("########"), Row("########"), Row("##....##"), Row("##....##"), Row("##....##"), Row("###..###"), Row("########"), Row("########")],
});
```
```jsonc
"blueprints": { "arched-window": { "name": "Arched Window Wall", "cells": [ ["########"], ["########"], ["##....##"], ["##....##"], ["##....##"], ["###..###"], ["########"], ["########"] ] } }
```
`Cells` are half a metre each, 32 at most each way: layers from the bottom up, in a layer rows from the back to the front, `#` a cell and `.` none. `Roof` lists the roof materials instead of the walls'. `Recipe`, `Was` and `Tweak` as every block.

**What a placement takes.** One block of the chosen material for every cell it fills, as with the game's own shapes: the arched window above takes 50, the game's 4 m wall 64 and its door wall 44. Cells that are already built are left as they are and cost nothing, so the number under the cursor drops where the shape overlaps a wall or a floor. `Cost` is obsolete: the game never read it.

**In a bag.** The game shows every shape item in an inventory as its Construction Hammer (name, text and the "Blueprints" line), whoever made it: its own shapes never sit in one. A shape a `Recipe` makes shows its own name in build mode.

A shape is an entry in a table every shape shares, merged at each game's start like the materials' tables, so every player needs the mod (`clients: mod`). Kiln makes its blueprint item, the table entry with its cells, and the model the client draws under the cursor (one of the item's own, so the ghost is the shape, not the wall it starts from). The game reads the table once at start: a shape from a data file is there from the first start; one defined in C# is kept and is there from the next start (`Status` says `Pending`, then `Registered`). The item's id comes from the mod and the block's name, so a placed shape's item stays the same across restarts.

### Bigger game shapes (since 0.2.0-dev.32.16)
One of the game's own shapes at 2, 3 or 4 times its size, as a hammer entry of its own: the 4 m wall as an 8 m wall, a stair as a grand stair.
```csharp
if (WorldTables.ScaledShapesAvailable)
    Blocks.Define("great-wall", new ScaledShapeBlock { Of = "game:blueprint_voxel_block_wall_straight_4m", Scale = 2 });
```
```jsonc
"scaledShapes": { "great-wall": { "of": "game:blueprint_voxel_block_wall_straight_4m", "scale": 2 } }
```
`Of` is the game shape's Kiln id, as the items registry names it: `game:` and its debug name in lower case. `WorldTables.GameShapes` lists
every shape this build has, with its size and the name players read; `shape.WhyNotScale(3)` says whether it fits. Each cell of the game's
shape becomes `Scale` x `Scale` x `Scale` cells, its boxes and colliders grow with it, and it takes the materials the game's shape takes, one
block per cell it fills. Its name is the game shape's and the factor (`Wall ×2`) unless you give `Name`. `Description`, `Recipe`, `Was` and
`Tweak` as every block. Terrain shapes scale too.

A scaled shape fits in 32 cells each way, as every shape, and its box is at most 4,096 cells: the 4 m wall (8 x 8 x 1 cells) scales x2, x3
or x4, a 4 m stair (8 x 8 x 8) only x2, and the 4 m roof pieces (9 cells or more each way) not at all; 44 of the game's 50 shapes scale by
at least 2. A bigger one is refused with the size it would have.

**The ghost under the cursor.** The game draws a shape's ghost only up to 1,024 cells. On a client with `WorldTables.LargeShapePreviewAvailable`
Kiln gives it room for 4,096 (`WorldTables.ShapePreviewCapacity`), only at a start that has such a shape. Without it the shape still places;
players just see no ghost. A dedicated server draws none and reports `wrong-side`.

Every player needs the mod (`clients: mod`), and as every shape a scaled one from C# is there from the next start (`Status`: `Pending`,
then `Registered`). Not yet tried in a game: how a scaled shape feels to place and snap, and its ghost past 1,024 cells
([worldtables.md](../services/worldtables.md#scaled-game-shapes-020-dev3216)).

### Custom pools for new shapes (dev.29)

A `BuildingMaterialPoolBlock` groups 1..64 distinct building-material block items. `BlueprintBlock.MaterialPool` names it; a wall/roof shape and every member must agree on `Roof`. Use named material references or handles, and stable `GameMaterials` names for game entries. A cross-mod reference requires an enabled declared dependency. The pool and shape spend no additional material IDs. Both sides require `clients: mod`.

```json
{
  "format": 1,
  "buildingMaterials": {"ice": {"name": "Ice Block"}, "frost_stone": {"name": "Frost Stone Block"}},
  "buildingMaterialPools": {
    "cold_walls": {"name": "Cold Walls", "materials": [{"material": "ice"}, {"material": "frost_stone"}]}
  },
  "blueprints": {"cold_wall": {"name": "Cold Wall", "cells": [["########"]], "materialPool": "cold_walls"}}
}
```

Only the opted-in shape uses that group. Existing walls still have room for three extra items, roofs 50, terrain eight. An accepted pool's own mod materials (and a declared dependency's) are not appended to the game's lists as well; a refused pool leaves every material in them. Invalid groups refuse dependent shapes; they do not redirect them to a vanilla pool. A material may remain registered for scripted Build. Game materials remain in their original pool, and one mod material shared across groups uses one material ID.

Pool GUIDs use `BlockIds.Derive(mod, "materialpool", Was ?? key)`. Use Was to preserve identity on a rename. Entries retain declared order; a `gameMaterial` entry is the block item the game's build menu lists for that material. Duplicate resolved item IDs, roof mismatch, malformed entries and 65 entries are rejected before serving; the error names the entries (`materials[1] (gameMaterial WoodRough) and materials[2] (gameMaterial WoodRough) are the same building item ...`). Missing mods, dependencies, game names or block items are named refusals. Terrain selector groups are not supported.

Read budgets with `WorldTables.GetMaterialBudget(WorldMaterialCategory.Building)` and `GetPoolBudget("mod:key")`. The explicit-options `Blocks.Define(name, pool, options)` returns Registered, AcceptedNextStart or Refused. RequireRegistered never writes pending storage. Registered means the identical definition is in the immutable boot table; AcceptedNextStart has zero live slots and is rechecked on the next process start. Query the receipt with `GetMaterialPoolRegistration`. A successful result also makes the named block available for a blueprint reference. See [worldtables.md](../services/worldtables.md#custom-building-material-pools-dev29) for accounting, errors, events and storage.

With `<KilnBakeWorldTables>true</KilnBakeWorldTables>`, the SDK bakes these declarations to `blocks.tables.json` (off by default to preserve runtime-dependent C# declarations) without writing a game profile or pretending the game registered them. No-pool profiles retain their old hash. Pool membership order and shape bindings are hashed so peers must agree before custom data streams.

**Not run in a game or lab for this package:** appended registry ingestion, exact selector contents/order, first/last selection, preview, count/cost, placed surface, mined loot, restart/rejoin and a second hosted world. These paths ship enabled; `17-material-pools` records those outstanding checks. Use disposable worlds: as with other custom materials, opening their cells without Kiln can turn them into air.

### Terrain materials
Ground, rock and ore of your own. Sample: `mods/samples/TerrainSample` (C#, and `blocks/twins.json` as data; the admin commands `/glacier-vein` and `/snow-mound` put some on the ground 6 m east of you, or at `x y z` from a server console, and fail when no cell changed).

```csharp
// digs like copper ore, looks like celesthium ore, and gives celesthium: one per 12 cells dug
var ore = Blocks.Define("glacier-ore", new TerrainMaterialBlock
{
    Name = "Glacier Ore",
    Like = "Cell26",                 // copper ore: an id no item places answers to Cell<id>
    Look = "Cell115",                // celesthium ore
    Strength = new StrengthBlock { Health = 12, Drops = "Material_T7_Celesthium_Ore", ItemsPerBlocks = 12 },
});

// placed with the game's terrain shapes, slippery; digging gives it back
Blocks.Define("packed-snow", new TerrainMaterialBlock { Name = "Packed Snow", Like = "TerrainSnow", Look = "TerrainIce", Sliding = true, Placeable = true });

// a vein in the ground: cells of it, written by code
await Build.Paint(BuildShape.Sphere(at, 1.5), (byte)ore.CellId);
```
```jsonc
"terrainMaterials": {
  "glacier-ore": { "name": "Glacier Ore", "like": "Cell26", "look": "Cell115", "strength": { "health": 12, "drops": "Material_T7_Celesthium_Ore", "itemsPerBlocks": 12 } },
  "packed-snow": { "name": "Packed Snow", "like": "TerrainSnow", "look": "TerrainIce", "sliding": true, "placeable": true } }
```

| Field | What | Default |
|---|---|---|
| `Like` | the game terrain material it starts from: its strength, what digging it gives, its sounds, friction, footing for NPCs and buffs (tar's, mud's). A `GameMaterials` Terrain name or `Cell<1..127>` | `TerrainStone` |
| `Look` | the game terrain material whose look it takes: the same layers and particles | `Like` |
| `Strength` | as for building materials; a field left out is `Like`'s. A terrain cell is weak next to a block: dirt has 2..5 health, stone 5, ores 8..25 | `Like`'s |
| `Flatten`, `Sliding` | the game's flatten tool works on it; feet slide on it, as on ice | `Like`'s |
| `Placeable` | an item named `Name` that the game's terrain shapes place, and that digging gives back. Without it, it is only found and dug, as the game's ores | false |
| `Icon`, `Recipe`, `Description` | the item's, with `Placeable` | the game's stone's icon; not crafted |

All take `Was`. Ids: a terrain material is a byte in a cell, 1..127, and the game uses 116, so 11 fit for every mod together, apart from the building materials' 49, and 8 of them `Placeable` (the terrain shapes list at most 64 items, 56 of them the game's); past that one is refused by name (KL330 says so before you ship). Ids may change between sessions, as building materials' do: code reads `CellId` each session, and worlds follow the GUID. A world keeps its cells of a removed mod's terrain the same way: they stay, dig as before and come back with the mod. When the game reads its tables, how C# and data files arrive, and what players need are as for building materials: every player needs the mod (`clients: "mod"`, side `both`).

Where it appears is up to code: the world's own terrain is baked into the game's files, so new terrain doesn't grow there by itself yet. Its look is a game material's; textures of your own for terrain aren't a field yet.

### What players' games need
A `MaterialTweakBlock` changes only the server's dig, or only pictures: `clients: none`, and vanilla clients may join. A player with the mod sees a retexture; one without sees the game's own look. A `BuildingMaterialBlock` needs `clients: "mod"` and side `both`: cells reach players as ids, so every player needs the same materials. A client whose ids differ is refused at join, with the materials named; restarting with the same mods fixes it.

### Mistakes
```
worldtables: wt: blocks/walls.json: block materialTweak vault, strength.hardness: "steely" is not a hardness; there are soft, slightlyHard, moderatelyHard, hard, veryHard, unbreakable
worldtables: block materialTweak typo (mod wt), material: this game build's data has no material named "StoneRuogh" (game build 26430625; a newer or older game build may have it)
worldtables: block buildingMaterial m49 (mod wt): refused: the game has room for 49 new building materials across all mods
worldtables: block buildingMaterial w03 (mod wt): refused: the game's build menu lists at most 64 wall materials and has 61 of its own: 3 new ones fit across all mods
worldtables: block terrainMaterial bad-like (mod wt), like: "WoodRough" is a building material: it takes a terrain material, a GameMaterials Terrain name or Cell<1..127>
```
A wrong block changes nothing; the file's other blocks load. On a game build whose tables Kiln can't read, none load and kiln.log says why; the game's own tables are untouched.

### Test
`mods/tests/worldtables-test/run.py` drives a lab server through one start per scenario (tweaks against the game's own explosions, a new material, restarts, a changed mod list, a removed mod, the join check with fake clients, the limit); `native/services/worldtables/tests/run.sh` checks ids and the table writers on the host. Surfaces: `tools/surfacecook/tests` against the game's own tables, and `mods/tests/surfaces-test/run.py` on a lab server ([services/surfaces.md](../services/surfaces.md#tests)). Terrain: `mods/tests/terrain-test/run.py` ([services/worldtables.md](../services/worldtables.md#tests)).

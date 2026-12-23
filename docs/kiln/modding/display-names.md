# Display names

Every Kiln API type that names a game thing a player can see has a name for players: an item, a creature, a buff, a
skill node, a quest, an NPC, a station, a place. Since 0.2.0-dev.31.35 it is a `string` property that is **never null**
and **never a debug name as it stands**. Show it instead of names like `Material_T2_Ore_Copper`.

```csharp
foreach (var slot in Items.Read(player.Entity)!.Slots)
    if (!slot.IsEmpty) Log.Info($"{slot.Count} x {slot.DisplayName}");   // "12 x Copper Ore"
foreach (var buff in Abilities.BuffsOf(player.Entity))
    Log.Info($"{buff.DisplayName} ({buff.DisplayNameSource})");          // "Chill (Game)"
```

## Where a name comes from

Kiln uses four sources. Their order depends on the type, as shown in the table below. A mod can
name its own creature even when it borrows a game body.

For a [stock item, perk or buff with a registry translation](registry-and-world-identities.md), Kiln first checks the
active replacement for that entry and language. Its source is `Mod`. The usual chain below applies when
no replacement matches. Other entries sharing a tag and clones borrowing the original name keep it.

1. **Game**: the game's own text. On a game client it is in the game's text language (German on a German client),
   read from the game's data; `DisplayNameIn(language)` asks for another language the game ships. A dedicated
   server's data has no texts (see [What a server can name](#what-a-server-can-name)).
2. **Catalog**: the English names Kiln ships with itself: its item catalog (4,390 items since 0.2.0-dev.32.8: the game data of Enshrouded Patch #2 plus the items older builds
   still have; 4,262 before) and its creature catalog.
3. **Mod**: the name the mod that added the thing gives it in its definition (`displayName`, or its `texts` in the
   player's language): kiln.content's new items, gamedata perk and buff clones, Kiln quests.
4. **Derived**: a readable name made from the debug name by `DisplayNames.FromDebugName` (below). It is readable, but
   it is not the game's name: `Weapon_T1_1H_Sword_01` is "Sword (T1)", while the game calls it "Rusty Sword".

`DisplayNameSource` (an enum: `Game`, `Catalog`, `Mod`, `Derived`) says which one answered, so a mod can tell a real name
from a made one. A mod that used to check `DisplayName` for null or "" ("does the catalog know this?") tests
`DisplayNameSource != DisplayNameSource.Derived` instead, for example to fall back to its own name list:

```csharp
var name = info.DisplayNameSource == DisplayNameSource.Derived ? myNames.GetValueOrDefault(info.Name, info.DisplayName) : info.DisplayName;
```

The names are worked out each time they are read, from tables Kiln reads in the background: they never wait. The first
read of a game client's texts or of the game's buff and skill lists starts the read and answers with the next source
meanwhile (a fraction of a second). Keep a name per frame, not per call, when you draw many.

### An item name warms two tables (on a client)

The Game step of an item name — `ItemInfo.DisplayName`, the item-name step of placed props, beds and feeders
(`AnimalTargetInfo.DisplayName`, 0.2.0-dev.33.7) — needs two tables, and a read never waits for them (`ItemNames.Known`,
any thread):

1. **The item's name tag.** `GameNames` indexes the game's `keen::ItemInfo` resources on the first read and answers
   `null` until that lands — so read #1 falls back to the Catalog (English). `Items.TextTags(item)` answers an item's
   tags and is `null` until the game's item list has been read; the first call starts that read, so calling it warms
   this step.
2. **The language's text table.** Once a name tag is known, a read resolves it against the client's own text table for
   the game's language (`GameLanguage.Current`, the game's `Ui.Screens.Current.LanguageId`, read through `kiln.gate`):
   `GameTextStore` loads that table in the background — about a quarter of a second for a client language — and
   answers `null` while it does, so a read in that time falls back to the Catalog too.

Since 0.2.0-dev.33.17 the first item-name read starts **both** loads at once (`ItemNames.Known` calls
`GameNames.Preload()` once per load of the game's data; kiln#322 follow-up, crypticjunk). Before, the text table only
started loading at a read made after the item list was in, so a second read still got the Catalog name. Re-resolving
what the Catalog answered (below) is still needed: the first read itself never waits.

Both loads run on a game client even in the main menu once `kiln.assets` and `kiln.types` are ready, and do not wait
for a world's load (`Items.TextTags` also works on a dedicated server; only the game's text table is client-only). They
are also **not** the `content.item_names` copy: that row tracks kiln-content's copy of the item-name texts for the
native C ABI (`KilnContentApi.item_name()`, which answers `KILN_ERR_UNAVAILABLE` until the copy lands and flips the row
once per process); C#'s `DisplayName` never reads that copy, and watching the row is not a ready signal for cached names.

A mod that caches a name — a snapshot row, a list built once, a toast queued at load — warms both tables and
re-resolves what the Catalog answered, and again when the game's language changes:

```csharp
await Content.LoadTextsAsync(null);        // the text table of the player's game language
Items.TextTags(item);                      // warms the item's name-tag index (null until the item list is read)
// then re-resolve every cached entry whose DisplayNameSource == DisplayNameSource.Catalog,
// and again when GameLanguage.Current changes (a language switch is another table to load).
```

`Content.TryGetTexts(null)?.Source == GameTextSource.Game` answers without waiting whether the current language's text
table has finished loading (`content.game_texts` — `Content.GameTextsCapability` — only reports whether a client can
read game texts at all, before the table loads). On a dedicated server the game's texts are not there and the Catalog is
the answer by design ([What a server can name](#what-a-server-can-name)).

## The item the game shows

Since 0.2.0-dev.32.1 Kiln knows the item the game shows in a slot. A building tool's slot holds the shape or brush last picked
with it (the Construction Hammer's slot holds e.g. "Single Terrain Block 0,5m"), and the game names and draws that slot as
the tool (client 26430625's item view, `docs/re/building.md` "In an inventory"). By the item's flags, the first that matches:

| Flag | Shown as |
|---|---|
| IsBlueprint (building and terrain shapes, the hammers) | Construction Hammer (`Tool_Quickbuilder_Hammer`) |
| IsBuildingOvergrowthTool (Overgrowth brushes, the tools) | Overgrowth Tool (`Tool_Building_Overgrowth`) |
| IsBuildingDecayTool (Decay shapes, the tools) | Decay Tool (`Tool_Building_Decay`) |
| IsBuildingScrewdriverTool (Sparkworks logic items) | Sparkworks Tool (`Tool_Building_Screwdriver`) |
| IsNpc (villagers) | Summoning Staff (`NpcSummoner_Intro`) |

The improved tools and a mod's clones of a shape are shown as the tool too, as the game shows them.

**A copy of a tool is a tool of its own** (since 0.2.0-dev.32.9). A kiln.content item copies its base's flags, so the game
named a copy of the Construction Hammer "Construction Hammer" in the action bar, the bag and the workbench, whatever its own
name. Now, where the game would show a new item as its root base (the game item at the end of its `BaseOn` chain), it shows
the new item itself: on a Kiln client the game's own screens (`content.shown_self*`, [content.md](../services/content.md#client-side-the-mod-is-side-both)),
and `Items.ShownAs`, `ItemInfo.ShownAs` and `InventorySlot.DisplayName` everywhere. A copy of a shape still shows as the tool
that picks it, a copy of the improved hammer as the Construction Hammer. A pick still replaces the tool in its slot with the
picked shape (the game's building menu does that), and that shape shows as the Construction Hammer.

**Two kinds of name.** `DisplayName` names the item itself; for what a player sees in a slot use `InventorySlot.DisplayName`
or `InventorySlot.ShownItem`.

| Names what a player sees in a slot or a hand (the tool) | Names the item itself (the shape) |
|---|---|
| `InventorySlot.DisplayName`, `InventorySlot.ShownItem` | `ItemInfo.DisplayName` (and `Label`), `Items.DisplayName(id)` |
| `PlayerItem.DisplayName` (held, worn, used items) | `Items.DisplayNameIn`, `Items.Description` |
| `Items.ShownAs(item)`, `ItemInfo.ShownAs` (the item, not a name) | the items, loot, stations and itemInfo registries' entries |
| `ui.ItemIconAsShown`, `ui.ItemIconTrimmedAsShown`, `Ui.ItemImageAsShown` | `ui.ItemIcon`, `ui.ItemIconTrimmed`, `Ui.ItemImage` |

So every shape keeps a name of its own in catalogs, item search, the admin Content page and the launcher's Conflicts rows,
while a mod's inventory window shows the hammer as the hammer. The shown item's name by id is
`Items.DisplayName(Items.ShownAs(item))`; its description `Items.Description(Items.ShownAs(item))`. Give, take and move the item
itself (`InventorySlot.Item`). Icons: [ui.md](../ui.md).

The flags come from the world's item registry on the host and from the item's own game data on a client that joined
another's world (a kiln.content item's from kiln.content's listing of it), so every player sees the same answer.

## Made from the debug name

`DisplayNames.FromDebugName(debugName)` turns a game debug name into words:

| Debug name | Derived name |
|---|---|
| `Material_T2_Ore_Copper` | Copper Ore (T2) |
| `Consumable_Potion_Mana_T5` | Mana Potion (T5) |
| `Weapon_T1_1H_Sword_01` | Sword (T1) |
| `Armor_T1_Warrior_DPS_Arms` | Warrior DPS Arms (T1) |
| `Enemy_Vukah_Melee` | Vukah Melee |
| `Base_Enemy_Fogger_Soldier_hook_AG2` | Fogger Soldier |
| `NPC_Workshop_Bard01` | Workshop Bard |
| `Perk_Resistance_Ice_T1` | Resistance Ice (T1) |
| `Prop_Decoration_T6_Boardwalk_2m_01_A` | Boardwalk 2m (T6) |
| `buff_1a2b3c4d` | Buff 1a2b3c4d |
| `VC_Beard02_chincurtain` | Beard: Chin Curtain |
| `VC_Body_LowerArms_Female_05_elder` | Lower Arms: Female Elder |

The rules:
- The name is split into parts at `_ - . : /` and spaces. Parts that mark a designer's variant go: animation graph
  versions (`AG2`), hook templates (`hook`, `hookPtE`), `WIP`, `OLD`, boss health bar copies (`BossHealthBar`), `Gen0`,
  `_DEPRECATED_`, map sizes (`8k`), `REWARD`.
- The first tier tag `T1` to `T9` moves to the end in brackets.
- Leading kind words go, as whole parts, while another part follows: `Material`, `Weapon`, `Armor`, `Consumable`,
  `Food`, `Ammo`, `Prop`, `Vanity`, `Craft`, `Tool`, `Shield`, `Blueprint`, `Build`, `Block`, `Enemy`, `NPC`, `Base`,
  `Wildlife`, `Wildbeast`, `Ability`, `Animal`, `Perk` and the like (`WeaponStandWall` keeps its "Weapon"; after
  `Perk` the next word stays: `Perk_Armor_Cut` is "Armor Cut").
- The parts are split inside CamelCase (`HammerEpic` is "Hammer Epic").
- Handedness (`1H`, `2H`, `2Hander`), level tags (`lvl47`), designer markers (`Loot`, `CRAFTING`) and a trailing variant
  (`_01`, `_01_a`) go.
- A kind noun the game puts first moves behind its qualifier: `Ore_Copper` is "Copper Ore", `Potion_Mana` "Mana
  Potion", `Torch_Wall` "Wall Torch".
- Words are capitalised. Short acronyms (`DPS`, `NPC`), roman numerals (`III`), sizes (`4m`, `2x2`) and hexadecimal ids
  keep their case.
- A character's looks (the game's customization items, `VC_...`: hair, beards, body parts, which have no text of their
  own) are "Part: Style" (since 0.2.0-dev.32.9): the part is the first word (`Beard01` is "Beard", `Haircap` "Hair Cap"),
  or for `VC_Body_` the body part after it; the rest is the style, variant numbers out and the game's run-together words
  apart (`chincurtain` is "Chin Curtain"). With no style left: the part alone, "Body: Chest" for a body part.

Kiln's shipped item list writes the debug name where the game has no text for an item; Kiln reads that as no name (since
0.2.0-dev.32.9; before, such an item's `DisplayName` was its debug name, `Catalog`), so the derived name answers
(`DisplayNameSource.Derived`), and `Items.DisplayName` / `Items.DisplayNameIn` answer null for it, as for any item Kiln
knows no name of. Lookups by the debug name (`Items.Lookup`, a setting's item) find it as before.

Its unit tests run every name of Kiln's shipped item list; a run over a client catalog's item, perk, recipe, workshop,
boss, place and template names and Kiln's creature catalog (9,994 names) gave no empty one.

A GUID comes back as it is, and null or blank gives "". Every `DisplayName` falls back to an id ("Item 2b0cf1d5",
"Entity 0000002a") when there is not even a debug name, so it is never empty; an empty slot is "Empty" and no item
"Nothing".

## The types

The table lists types with both `DisplayName` (a nonempty string) and `DisplayNameSource`.

Some dev.33 types expose just `DisplayName`. An `NpcHandle` uses the roster name, a `GroundMover` uses
the trimmed name supplied at spawn, and each extra equipment slot uses the mod's label. A
`CreatureVisualHandle` uses the definition name. Its `CreatureVisualAttachment` keeps that original
name even after `Change`. A directly constructed `OwnedEntityRecord` derives a missing or blank name
from the definition ID. When saving with `OwnedEntityRecords.Create`, supply a nonblank name.

**Behaviour change in 0.2.0-dev.31.35.** Eight types already had a `DisplayName` that was null or "" when Kiln's catalog
had no name: `ItemInfo`, `CreatureTemplate`, `TemplateInfo`, `GemInfo`, `StationInfo`, `ClientStationInfo`,
`StationRecipe` and `SelectedEntity`. Since 0.2.0-dev.31.35 it is the whole chain, never null or empty, like every
other `DisplayName`:
- Its declared type is the same, so mods built before keep working. A `string?` one is now marked `[NotNull]`: code reads
  it as a `string` without a warning, and the record's constructor, `init` and `with { DisplayName = ... }` still take
  null. What they take is the name the record is made with (the catalog's), the start of the chain.
- A check for null or "" no longer finds anything: test `DisplayNameSource != DisplayNameSource.Derived` to know whether
  anything names the thing. A mod built before 0.2.0-dev.31.35 that falls back to its own names when the old member is
  null or "" now gets Kiln's name instead (a derived one when nothing names the thing).
- `ItemInfo.Label` stays, as the same name as `ItemInfo.DisplayName`.
- Kiln's own lookups by name (`Items.Lookup`, `Items.Search`, the creature and template lookups) still match the
  catalog's names and the debug names only, never a derived one.
- `ToString()` of `CreatureTemplate` and `TemplateInfo` still shows the catalog's name only.

**Behaviour change in 0.2.0-dev.33.7.** `EntityInfo.DisplayName` of a placed prop now names the item that placed it —
the game's word for it, as `PlacedProp` does — not its template's: `Spawn.Inspect` captures the entity's `UsedItem`
component into the new `EntityInfo.ItemId` (0 when absent, when `kiln.world` is unavailable, or when the component
carries 0 or the game's `uint.MaxValue` sentinel). Only a placed prop's name changes, fail-closed on the template's
record: the family must be known, the template must save (`NeverSaved == false`) and have no `LifeTime`
(`Expires == false`), and living entities keep the template chain's name — wild or tamed animals, `Npc` and
`Npc_Townsfolk`, `Creature`/`Npc`-kind templates and `PLACEMENT_HELPER_*` spawners outside concrete non-living prop
families, transient or expiring templates (projectiles, bait, timed effects — naming an arrow after the bow that fired
it would be wrong), and any record Kiln cannot read. `ItemId` is still reported for every carrier that has one (the bow
an arrow was fired from). A mod that read a placed prop's name through `Spawn.Inspect` and expected the template's name
now gets the item's name. `TrackedEntity` and `CreatureInfo` still name through the template: their records come from
the native snapshot, which carries no item. Beds and feeders name the same way through `AnimalTargetInfo.DisplayName`
(a bed or feeder is a placed prop by definition).

**Tamed animals in 0.2.0-dev.33.19** (kiln#354). `Animals.List()` and `Animals.Find()` now name an animal by
its own item. `AnimalInfo.Item` holds its `UsedItem` if the shipped catalog identifies a farm animal, pet or baby
(`Animal_Farming_`, `Animal_Pet_` or `Animal_Baby_`, excluding `Animal_Pet_Feeder_` and `Animal_Pet_Housing_`).
Otherwise it holds `ItemId.None`. The item distinguishes two animals of the same kind, such as "Common Goat"
and "Frizzy Goat". The fallback `KindName` now separates words ("Sand Digger"). Compare `Kind` in code.
Placement-helper text never appears in `AnimalInfo.DisplayName`. `Spawn.Inspect` still follows its own rules above.

| Type | Sources, in order |
|---|---|
| `ItemInfo` | the game's text of the item's name tag, Kiln's catalog, the mod's name, derived from `Name` (`Label` is the same) |
| `InventorySlot`, `PlayerItem` | as `ItemInfo.DisplayName`, of the item the game shows in the slot or hand (since 0.2.0-dev.32.1: [The item the game shows](#the-item-the-game-shows)); "Empty" for an empty slot, "Nothing" for no item: never empty |
| `StationStack` | as `ItemInfo.DisplayName` ("Nothing" for no item: never empty) |
| `CreatureHandle` (dev.33) | the block's `Name` (Mod), the game creature's name if using a game body and the catalog is ready, then the block key in words (`grey-wolf` gives "Grey Wolf"). Kiln resolves the name on each read. |
| `CreatureTemplate`, `TemplateInfo` | Kiln's catalog, derived from `Name` |
| `CreatureInfo`, `TrackedEntity` | the template's `DisplayName`, derived from the template name, the entity id |
| `EntityInfo` (since 0.2.0-dev.33.7) | the name of the item that placed it (`ItemId`) — only where the template's record says a saved, non-expiring placed prop (transient or expiring templates such as projectiles and bait, wild or tamed animals, NPCs/villagers and unreadable records keep the chain below) — then the template's `DisplayName`, derived from the template name, the entity id |
| `AnimalTargetInfo` (since 0.2.0-dev.32.37) | for a placed bed or feeder (since 0.2.0-dev.33.7): the name of the item that placed it (ungated — a bed or feeder is a placed prop by definition); then the template's `DisplayName`, derived from the template name |
| `AnimalInfo` (since 0.2.0-dev.32.37) | since 0.2.0-dev.33.19, the animal item's name, then the readable `KindName`, then "Animal" and the entity id |
| `EntityBuff`, `PlayerBuff` (and `DisplayNameIn`) | the game's text of the buff's name tag, Kiln's shipped English name (since 0.2.0-dev.32.37), "Buff 1a2b3c4d" (a mod's buff clone has no Mod step here: its `GameDataEntry` has) |
| `SkillNode` (and `DisplayNameIn`), `UnlockedSkillNode`, `ClientSkillNode`, `GameNodeInfo` | the game's text of the node's name tag, the mod's own text of it (a node a mod adds, or one a `GameTree.Edit` renamed; from the moment a world loads the changed tree), derived from `GameNodeInfo.Name`, "Skill 81d8b64f" |
| `KnowledgeNpc`, `JournalQuest`, `Spire`, `FlameShrine`, `Boss`, `Survivor` (and `DisplayNameIn`) | the game's text of `NameTag`, derived from the debug name or id |
| `QuestEntry` (and `DisplayNameIn`) | vanilla: as `JournalQuest`; a Kiln quest: its definition's name (Mod) |
| `SurvivorInfo` | derived from `DebugName` (its roster read has no name tag: `KnowledgeNpc` and `Survivor` have the game's name) |
| `ContentEntry` | items and loot: the item's name; recipes: the first result's name, else the recipe's name text; drops: derived |
| `GameDataEntry` (and `DisplayNameIn`, since 0.2.0-dev.33.23) | buffs and perks use a stock override when present, then game text or a clone's mod name (in a language: its `texts` of that language, then its `displayName`). Skill nodes use game text or a mod's own text, items use the item's name, and templates, arsenals and sequences use derived names |
| `VoxelMaterial` | `Label` (an item's name), derived from `Name` ("Terrain Stone", "Cell 12") |
| `StationInfo`, `ClientStationInfo` | the station item's name or the workshop's text, derived from `StationInfo.Template`, "Workshop 1a2b3c4d" |
| `StationRecipe` | the first output's name or the recipe's text, derived from `Name` |
| `BaseInfo`, `BaseAltar` (since 0.2.0-dev.33.17) | the name a player gave the altar with Rename (`BaseInfo`: its first altar, `Name`), derived from the id ("Flame Altar base 0b0c0d0e", "Flame Altar 0b0c0d0e"; "Flame Altar #1234" by entity for an altar the game has given no id yet) |
| `GemInfo` | a game gem's item name, a mod gem's name, derived from `Name` |
| `SelectedEntity` | a player's name, Kiln's catalog, derived from `TemplateName` |
| `PlacedProp`, `SchematicProp` | the name of the item it gives back, its template's `DisplayName`, derived from the template name |
| `PetSnapshot`, `PetViewEntry` (since 0.2.0-dev.32) | The pet definition's `Name` wins. Otherwise a creature block uses the block's `Name`, its game body's catalog name, then the block key in words. A direct game creature uses the catalog name, then the template name in words. If the creature has no name, Kiln uses the definition id in words (`my-mod:hound` gives “Hound”). `Label` matches. The owner's game gets the server's name and source on `kiln:pets`. |
| `TamingItemChoice`, `TamingCostView`, `CostReceipt` (since 0.2.0-dev.32) | as `ItemInfo.DisplayName` ("Nothing" for no item); `TamingItemChoice.Label` leads with it ("Cat Food Bait x4") |
| `PaidChangeResult` (since 0.2.0-dev.32.35) | the changed item's type (`Item`) as `ItemInfo.DisplayName` ("Nothing" for no item) |
| `SpellCombatPreview` (`StaffDisplayName`, `SpellDisplayName`), `PreviewEffect` (since 0.2.0-dev.32.1) | the staff, the spell and the gem as `ItemInfo.DisplayName`; a perk as its `GameDataEntry` (the game's text, a clone's mod name); the inputs that are not game things (the caster's attributes, talents and effects, the neutral target) are words, always `Derived` |
| `SpellAppliedEffect` (since 0.2.0-dev.32.25, KILNX034) | as `EntityBuff`: the game's text of the buff's name tag, "Buff 1a2b3c4d" |
| `TamingAttemptView` (since 0.2.0-dev.32 final) | the target's name on the server when the attempt began (`CreatureInfo.DisplayName`: Kiln's catalog, else derived from the template name), sent on `kiln:taming` v2; from a server that sends v1, derived from the target's entity id |
| Registry entries (since 0.2.0-dev.32 final): every `Kiln.Registry` entry type, `RegistryEntry` and `IRegistryEntry` | by the registry's rule, which [its page](registries/README.md) states under Ids ("Names"); the table below. An id the registry's service does not know: derived from the id |
| `RegistryViewEntry`, `RegistryViewSnapshot` (since 0.2.0-dev.32 final) | a stable view's entry: its registry entry's name; the `template` view's (also an entry's `Template`): the template's; the `perk` view's: the perk's; another advanced view's: derived from its id |
| `RegistryView` (since 0.2.0-dev.32 final) | the view's Kiln name as words ("Terrain Materials"), always `Derived` |

When a host registers a pet or taming block before the creature catalog loads, an unnamed game-backed block
can start with the block key in words. Kiln checks again once when content is ready. A custom body keeps its
own block name or key. A pet definition's explicit name always takes precedence.

Not given one, because they are already names for players or a mod's own text: `Player.Name` (the character's name),
the definition types a mod fills in (`ItemDefinition`, `AbilityDefinition`, `RecipeDefinition`, `GemDefinition`,
`GameDataClone`: their `DisplayName` is what the mod gives; dev.32's `PetDefinition.Name`, `TamingDefinition`, `PetBlock`
and `TamingBlock` too), `CreatureVariant.Name`, `TalentTree` and `TalentNode`
(`UiText` names), the authoring blocks (`ItemBlock.Name`...). Types that only refer to a thing by id (`ItemId`,
`KnowledgeInfo`, `GameplayRecipe`; dev.32's `ItemSelection`, `TamingProgress` and the native taming events, which name a
creature by its entity; dev.32.35's `ItemUid`, its `ItemUid*Event`s, `ParkedItemUid` and `ItemUidClaimResult`, which name an
item by its `ItemInstanceRef` or `ItemId`) are named through the thing: `Items.Get(id).DisplayName`, `Spawn.Inspect(entity)?.DisplayName`,
or `Items.DisplayName(id)` (a method of 0.2.0-dev.29.15 that still answers null for an id Kiln knows no name of).

## Registry entries and views

Since 0.2.0-dev.32 final every registry entry and view entry has a `DisplayName` and `DisplayNameSource`, worked out from its
Kiln id (`game:enemy_wildbeast_wolf` is "Wolf"). The id stays the entry's identity: edits, selectors and searches take it,
and a UI shows it only where someone asks for it (a raw-id view, a tooltip). The service that knows the thing answers for
its registries; a registry whose service has no name for an id, and a mod's entry the game's lists do not have yet, get a
name made from the id: its part after the colon, without a clash suffix (`my-mod:stout_logs` is "Stout Logs").

| Registries (and views) | Named by | From |
|---|---|---|
| items, loot, stations, the `itemInfo` view | Kiln.Items | the item's name (`ItemInfo.DisplayName`), by the world's item list, else the catalog Kiln ships (a game client in another's world); a station without an item: its workshop's text. An item a registry add made (since 0.2.0-dev.32.37): found by its Kiln id, named by the name its add gave it, else its like item's text where readable, else made from its id, never from its internal debug name ([names of added entries](registries/README.md#names-and-descriptions-of-added-entries)) |
| creatures, impacts, storage, spawns, movement (since 0.2.0-dev.32.1), arsenals, drops, the `template` view | Kiln.Spawn | the template's name (`TemplateInfo.DisplayName`: Kiln's catalog, else derived from the template's debug name); an arsenal or drop table: the template it is named after |
| recipes, perks, buffs, materials, terrainMaterials, the `perk` view | Kiln.Content | a recipe's first result's name, else its text; a perk's or buff's game text, else a clone's mod name; a material's `VoxelMaterial.DisplayName`. kiln.content's recipe and perk lists are the game thread's: read there once when a name is first asked for, so the very first read of a recipe or perk off the game's thread is made from its id |
| skills | Kiln.Api | the game's text of the node's name, else a mod's own text (an added or renamed node), else "Skill 4475e8dd" |
| mapMarkerLooks (since 0.2.0-dev.32.2) | Kiln.Markers | the game's text of the marker kind's name (most kinds have none), else a name made from its icon's name in the game's data (the icon catalog's alias: `well_plant` is "Well Plant"), else "Marker 1095684e"; a game client's only (a server has no marker kinds) |
| balance, world, difficulty, limits, lootRules; since 0.2.0-dev.32.2 fog, mapZoom, intro | Kiln.Registry | the registry's name as words ("Loot Rules", "Map Zoom"): one entry, no game thing |
| difficultyUi (since 0.2.0-dev.32.2) | Kiln.Registry | "Difficulty Sliders": one entry, the world settings menu's sliders (its name as words would read "Difficulty Ui") |
| abilities, randomLoot, a declared registry, another advanced view | - | derived from the id (the game has no names for players for them) |

When stock translations are available, item, perk and buff lookups and names based on those entries consult
the live resolver on each read so joining a server or unloading a mod takes effect immediately after the client step.
For other names Kiln keeps the game's text for good and any other name for 10 s (then asked again,
so a list the service has not read yet, or a game client's texts that load later, are caught up). A service whose lookup fails gives the name made from the id for that read, and
nothing is kept of it. Nothing runs per tick: kiln.content's lists are read by a service-tick handler that removes itself.

## Other languages

`DisplayNameIn(language)` (`"de-de"`, `"pt-br"`; null or "" for the game's text language) is on the types whose name is a
game text. It answers that language's text where the game's texts are here (a game client has the 15 languages the game
ships) and the derived name otherwise. Items have `Items.DisplayNameIn(item, language)`, and any loca tag
`Content.TextIn(tag, language)`.

Since 0.2.0-dev.33.19, `AnimalInfo.DisplayNameIn(language)` looks up the animal's item again. A host can use
the game's text tables. Missing text falls back to the English item name, then to the snapshot's `DisplayName`.
An animal without an item keeps its snapshot name in every language.

## What a server can name

A dedicated server's game data has no texts: the game ships them with its client only
([world-status](../../re/world-status.md), section 12). So on a server:
- **Items**: Kiln's shipped English names (4,390 items, Patch #2's included), the mods' names, and derived names for the rest
  (items of a newer game build).
- **Creatures and templates**: Kiln's shipped English names, else derived.
- **Placed props, beds and feeders** (since 0.2.0-dev.33.7) use the English name of the item that placed them
  (`PlacedProp`, `EntityInfo.ItemId`, `AnimalTargetInfo.DisplayName`).
- **Tamed animals** (since 0.2.0-dev.33.19) use the English name of the animal item, then the readable kind,
  then the entity id. A dedicated server cannot look up a joined player's language from the client's game data.
- **Buffs** (since 0.2.0-dev.32.37): Kiln's shipped English names of the game's buffs (`BuffId.DisplayName`, `GameBuffs`,
  `EntityBuff`; source `Catalog`: 217 of the game's 278, the ones with a name; "Burning", not "Buff 25e2886a"), read from the
  client's data by `tools/kfc/kfc.py buff-names` (`managed/Kiln.Api/Data/game-buff-names.tsv`, its header names the build).
  Names are only text, so the table answers on any game build; a server with a Kiln catalog has the game's own text first.
- **Skill nodes, perks, quests, NPCs, spires, shrines, bosses, recipe and workshop texts**: English when the
  server has a Kiln catalog of the owner's game (`kiln catalog build --side client`, then copy `client.json` to the
  server's `kiln/catalog/`; [texts.md](texts.md)), else derived. The ids and name tags themselves are in the server's
  data: Kiln reads `BuffTypeCollectionResource` and `SkillTreeResource` there too.
- **No other language** than English. A server mod that wants a player's language asks that player's client.

A game client (also one that hosts a world) has all of it in the game's text language.

## In the admin protocol

KAP answers that name a game thing carry `displayName` (camelCase) next to their existing name fields:
[admin-protocol.md](../launcher/admin-protocol.md), section 8.

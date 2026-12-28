# kiln.gamedata: spells, abilities, creatures and their attacks as data

Change the game's own ability and creature data at run time, the way kiln.content changes items: templates
(creatures, projectiles, explosions), enemy arsenals (attacks and behaviour rules), action sequences (cast timing,
costs, cast locks), buffs, perks, skill-tree nodes and the config values items pass to Impact programs (mana cost,
damage, durations). Every change is a layer of the mod that made it: it comes off when the mod unloads, is applied
again at the next world load, and reaches Kiln clients through the content sync. Template **clones** add new
templates (an "Elite Vukah"), sequences, perks and buffs with their own GUID (perks and buffs with their own names
per language). Evidence and layouts: `docs/re/gamedata.md`; research:
`docs/re/abilities.md`, `docs/re/creatures.md`.

| Layer | Where |
|---|---|
| Symbols | none for tweaks (the game's reflection + the `assets.resources` feature / kiln.assets); clones: `sigdb/symbols/{server,client}.d/gamedata.json` (feature `gamedata.template_clones`; `gamedata.buff_lookup`, optional: the game's getBuffType for the buff self-check and the BuffRegistry offset check) |
| C table | `native/core/abi/services/kiln_gamedata.h` (`kiln.gamedata` v1, published by kiln-content.dll) |
| Native | `native/services/content/gamedata*.cpp` (in `kiln/services/kiln-content.dll`, sharing kiln.content's store) |
| Managed | `managed/services/Kiln.Content/GameData.cs` (`Content.Templates`, `Arsenals`, `Sequences`, `Buffs`, `Perks`, `Skills`, `ItemData`, `item.Config(...)`, `Content.RegisterSection`) |
| Capabilities | `kiln.gamedata` (the table), `gamedata.template_clones`, `gamedata.buff_lookup` (sigdb); since 0.2.0-dev.29 `gamedata.buff_budget`, `gamedata.buff_registration` (with the table) and `gamedata.expanded_buff_room` (the 4,096 room is reserved; a session row); since 0.2.0-dev.33.28 `gamedata.creature_budget` (with the table); since 0.2.0-dev.33.29 `gamedata.template_room` ([Template room](#template-room)) and `gamedata.sequence_room` ([Room for creatures](#room-for-creatures)); since 0.2.0-dev.33.38 `gamedata.buff_slot_budget` and `gamedata.expanded_buff_slots` ([Player buff slots](#player-buff-slots-since-020-dev3338)); since 0.2.0-dev.33.39 `gamedata.buff_clone_save` (character capture exposes explicitly-saved buff clones); since 1.0 `gamedata.template_flags` (mirrors `farCulling` and `omitTransformReplication` into live `TemplateInfo`) |
| Test | `mods/tests/gamedata-test/` (PASS / FAIL lines) + `Observer/` (logs value changes) + `Clones/` (mod `gamedata-clones`: perk and buff clones; disable it for the placeholders) + `Caps/` (mod `gamedata-caps`: 4,097 buff clones, the budget and result-bearing definitions); host: `native/services/content/tests/buffroom_test.cpp` |
| Samples | `mods/samples/SpellTweaks/` (Fireball I and the double jump), `mods/samples/CreatureTweaks/` (every Vukah, an Elite Vukah clone), `mods/samples/NewItems/` (`content/frostbite.json`: a perk and a buff clone with texts, on Glacier) |

## Room for creatures

Since 0.2.0-dev.33.28. The game has a fixed number of places for two things a new creature needs: a **template** (its
definition) and, for a body of its own, several **action sequences** (what it does when it is hurt, stunned or dies).
`kiln.content` counts both in the running game and says who added what. Nothing is a number written into Kiln: the
sizes and the counts are read from the world's template table and the action sequence map. Since 0.2.0-dev.33.29 the
template table itself is larger when mods need it ([Template room](#template-room)); the line and the warning then
count its places and say "the larger table leaves free" instead of "the game leaves free".

**The line.** Once a world's templates are in, `kiln.log` has one line; again only when the numbers change. With the game's
own table and map, on a game build where Kiln cannot make the map bigger (where it can, see "Action sequences grow"):

```
creature room: mods use 312 of the 546 templates and 1,204 of the 1,926 action sequences the game leaves free (templates / action sequences: a creature mod 190 / 1,020, More Spells 80 / 96, 4 others 42 / 88); 234 templates and 722 action sequences left; action sequences run out first
```

It counts everything added, however: clones, pack templates, `creature` blocks, resource files of a mod, and what EML and
ShroudForge mods add. What a loader added without saying which mod is "other loaders"; what the server's content sync gave
a joined client is "the server's mods"; generated player-animation sequences are "player animations". A template counts
once, also on a hosted game with its server and client worlds and after another world was loaded.

**The game's own** is what is left when everything added is taken away. Kiln can only say that when it knows every
addition: at a start without loaders' changes, or when their change journals are complete. When another loader may have
added something without a record, the line gives the table's size, the places left and what known mods use instead, blames
nobody for the rest, and the budget is `UnknownExternal`.

**The warning.** With less than a tenth of the free room left:

```
creature room: almost full: 126 action sequences left of the 1,926 the game leaves free; most used by a creature mod 1,800. An action sequence that does not fit is refused
```

Kiln Doctor and the support report (a server's too) show it (`creature-room-low`). When a table is full the warning lists
what each mod uses, up to 12 by name; so does the refusal of a definition that comes after the world's first count.

**Action sequences grow** (since 0.2.0-dev.33.29; the growing itself has not been tried in a running game yet: 15 sequences of a
mod's data pack, which fit in the game's own map, play in hosted worlds, on a dedicated server and for a joined client). The game makes each world's action
sequence map for its own sequences with half of it free (2,170 on Patch #2: 8,192 slots, 1,926 for mods). When mods need
more, Kiln grows it the way it grows the perk list ([perk room](#perk-and-buff-clones)): at its step of that world it has
the game build a map at least twice as big with the game's own memory, copies every entry, checks that the game finds
each one and swaps it in; the old arrays are freed a step later by the game's own destroy. Mods that fit get the game's
own map, unchanged. A sequence defined at another moment (a mod's `OnLoad`, the content sync) is `waiting` and registers
at the world's next step; player animations too. `kiln.log`: "the server world's action sequence list grew from 8192 to
16384 slots: room for 8192 action sequences, 4096 now (2170 of the game's own) …".

Where the map grows, sequences never run out: the line reads "…; mods use 2,400 action sequences (…); Kiln makes the list
bigger when they need more", there is no warning for them, and the budget's capacity is what the map can grow to
(8,388,608), with `Expanded` once it has grown. **Where it does not** (a game build whose map Kiln has not verified,
`{"expandedRoom": false}` in `kiln/config/content.json`, or a map something else has rewritten) the game's room stays:
the line and the warning above count it, a sequence past it is refused with the reason, and the capability row
`gamedata.sequence_room` says why. **Joining:** a player whose Kiln cannot grow the map (an older Kiln, a game build
Kiln has not verified, the switch off) and meets more sequences than the game's room does not get all of them: their
`kiln.log` names each one that did not fit, and where the server adds buffs the join is refused with that reason. A
joining player's weapon moves that only the server has, arriving while the list still has to grow, can stay the base
weapon's until the server sends its content again.

**Every mod's share**: `/kiln.templates` in the chat (admins).

**For mods**: `Content.Templates.GetCreatureBudget()` and `Content.Sequences.GetCreatureBudget()` give a
`CapacityQueryResult` like the other budgets (capacity, used by the game, by mods' Kiln data, by loaders; capability
`gamedata.creature_budget`). It is `NotReady` until a world's table was counted. C:
`KilnGamedataApi.creature_budget(KILN_GD_TEMPLATES or KILN_GD_SEQUENCES, &info)`.

When the template table cannot be read, or does not hold the game's templates, Kiln says nothing about either table; when
only the action sequence map cannot be read, the line is about templates alone.

## Template room

Since 0.2.0-dev.33.29. A world's template table has 13,000 places and the game uses 12,454 of them on Patch #2, which
left 546 for every mod together. When mods need more, `kiln.content` gives the world a table with **16,384** places
before its first template: about 3,930 for mods, for 2.6 MiB of memory a world (a hosted game has two worlds). **Tried
on a dedicated server over five starts, not in a running game yet.**

- **Only when needed.** A start whose templates fit in the game's table with 64 places to spare (32 before 1.0) keeps that
  table: nothing is written and no line is logged.
- **Counted before the first template.** The table can only be swapped while it is empty. Kiln counts the templates
  `kiln.assets` serves (the game's and mods') and the definitions it has not built yet. A definition that arrives later
  (from code while a world runs, or a server's on a joining client) is not in that count. When mods need more than the
  game's table holds, Kiln keeps the number in `kiln/data/content/template-room.json` for the next start. With the same
  mods it only rises; after a mod was added or removed it counts once more and is then replaced by what that start
  needed. A missing or damaged file is no number. Where the count was short, that world keeps the game's table, the
  templates past it are refused, and the next world gets the larger one: load it again, or start the server again.
- **In `kiln.log`:**
  `gamedata: the world's template table holds 16384 (13000 without Kiln): 12454 the game's, 3930 for mods (mods need 612)`,
  with ", as at the last start" when the number comes from that record.
- **Switch.** `kiln/config/content.json` with `{"expandedRoom": false}` keeps the game's table (a client and a server each
  have their own file). The templates that do not fit are then left out and counted by mod
  (`gamedata: 66 mod templates are held back, ...`, with the reason); the game's own loop never gets more than the table
  holds.
- **Saves do not know the difference.** A save names a template by its GUID, never by its place, so entities of a clone
  past place 13,000 are kept by the same rule as the game's own ([spawn.md](spawn.md#what-a-restart-keeps): most kinds
  only inside a base), and still load when the table is the game's size again, as long as their template fits in it.
- **When Kiln does not trust what it finds** (a game build whose table it has not verified, or a table something else has
  changed), the game's table stays and the capability row `gamedata.template_room` says why. `kiln.log` says it only when
  mods have more templates than fit.
- **Saves** name a template by its GUID, never by its place in this table, so a world saved with the larger table loads
  without Kiln; what has a template that is gone is left out, as with any removed mod. The same goes for a template that no
  longer fits: turn the switch off, or go back to an older Kiln, with more templates than the game's table holds, and the
  creatures and props of those past it are not in the world, and so not in its next save either. Make a copy of the save
  first.
- **Joining.** The network carries GUIDs, not places. A player whose own table is too small (an older Kiln, or the switch
  off) does not get the templates that do not fit.

## Player buff slots (since 0.2.0-dev.33.38)

The game keeps 16 simultaneous slots for a player's `Buff` slot group (`BuffContainer`). On a dedicated server or a
hosted world, Kiln expands a player's `Buff` slot group to **128** simultaneous effects: the game's own **16-row
replicated window** (indices `0..15`) plus a **112-row server-side bank** (indices `16..127`) in Kiln-owned memory.
`Debuff` stays 16, `Food` stays 4, `Rested` and `TerrainDebuff` stay 1, and creatures and NPCs keep the game's 16
`Buff` slots. The dedicated server lab exercised this with bots. Hosted games and player clients still need verification.

- **Window and bank.** Every active buff keeps its own effect entity whether its row sits in the window or in the bank,
  so its modifiers, lifetime, expiry, manual removal and death cleanup work the same way. Visible, saved and
  client-dependent effects stay in the 16-row replicated window whenever room allows, leaving one soft vacancy where
  possible so a player's own game still accepts consumables. When all 16 replicated rows hold protected effects,
  `BuffSlotBudgetResult.WindowSaturated` is true and a client can refuse a consumable even while the server bank still
  has room.
- **Saves.** A character can keep up to 4 Food, 16 Buff, 16 Debuff, 1 Rested and 1 TerrainDebuff effects. Saving
  leaves active effects alone. Since 0.2.0-dev.33.39, a clone should carry over with its remaining time when its
  own definition or a later edit sets `isSaved` to `true`. Inheriting the flag alone leaves the clone out. This
  requires `gamedata.buff_clone_save` and a ready capture table. Otherwise the game uses its original table.
  Game effects follow their live `buffs.saved` flag, including edits in either direction. Gear may grant effects again.
  The clone path has passed native tests and instruction replay. It has not yet been seen in a real game.
  - `SavedCount` counts eligible `Buff` effects **before** the 16-effect limit. `SavedOver` counts the excess.
    Kiln takes eligible effects in the window first, then banked effects. Since 0.2.0-dev.33.42, real effects
    in the bank take priority over placeholders at the limit. The 128 live slots still allow only 16 in a save.
- **Switch.** `kiln/config/content.json` with `{"expandedRoom": false}` keeps the game's 16 `Buff` slots (the same
  switch as template room and sequence room). On an unverified build or with the switch off, `gamedata.expanded_buff_slots`
  is off and `Content.Buffs.GetSlotBudget` still answers with authoritative stock-16 counts and the reason.
- **Reading the budget from code (Mod API 0.2.81)** (`Content.Buffs` only, tick thread, capability `gamedata.buff_slot_budget` — depends
  only on `kiln.playerstate` reflection, so it works at stock 16 even when expansion is off):

```csharp
if (!Capabilities.Is("gamedata.buff_slot_budget")) return;
var budget = Content.Buffs.GetSlotBudget(player);
if (budget.Ok)
    Log.Info($"buffs {budget.Used}/{budget.Capacity} (window {budget.WindowUsed}/{budget.WindowCapacity}, bank {budget.BankUsed}/{budget.BankCapacity}, saved {budget.SavedCount}/{budget.SavedCapacity})");
```

  `BuffSlotBudgetResult` reports `Status` (`BuffSlotBudgetStatus.Ready`, `NotReady`, `TargetNotFound`,
  `RemoteIncomplete` on a joined client, `Unavailable`), `Authoritative`, `Complete`, `Expanded`, `ExpansionReason`
  (`BuffSlotRoomReason`), `ExpansionDetail`, `Capacity`, `Used`, `Free`, `WindowCapacity`, `WindowUsed`, `WindowFree`,
  `WindowSaturated`, `BankCapacity`, `BankUsed`, `BankFree`, `SavedCount`, `SavedCapacity`, `SavedOver`, and `Holders`
  (`IReadOnlyList<BuffSlotHolder>` in index order `0..15` then `16..127`, with `InBank`, `PartialRow`, `PendingCleanse`,
  `HiddenInUi`, `DurationHiddenInUi`, `Saved`, `ClientDependent`, `Remaining` and `Level`).
- **Diagnostics.** When all 128 slots are full, `kiln.log` warns with the player, the refused item (when known),
  the requested buff and the active holders (split into numbered `[buff-slots #N]` continuation lines when long). With
  the room switched off by the switch above, a full stock 16 warns the same way; on an unverified build, or with the room
  off for another reason (a game hook not installed, effect definitions that cannot be read, memory not reserved), the
  game refuses at 16 without it.
  Repeated refusals log at most once per minute for each item, or for each buff if no item is known. A
  saturated window warns when all 16 replicated rows are protected, and crossing 16 saved Buff effects logs one warning
  per player per session.
- **Admin command:** `/kiln.buffs [player|entityId]` prints the budget summary, saturation/save notes and current
  holders for a player (or entity), or a summary for every online player when run from the console with no argument.

## Data packs
Since dev.32 the registries [`buffs`](../modding/registries/buffs.md) (duration, stacking, magnitude, tick.interval),
[`abilities`](../modding/registries/abilities.md) (timing.release, hit, cost, buff, length) and
[`impacts`](../modding/registries/impacts.md) (a projectile's or an area's template: lifetime, pushBack), and `items.launch.*` (an
item's `equipment.placedEntityLocalSpawnVelocity`), give the most edited of these values Kiln names that survive game updates; the
sections below keep working unchanged, and a registry edit of the same value is the later layer (it wins, reported).

The sections sit in the same `content/*.json` files as kiln.content's `items` / `recipes` (same discovery, load
order, conflicts, reload and revert rules: docs/kiln/services/content.md):

```json
{ "format": 1,
  "items": {
    "Ammo_T1_Spell_Fire_Ball_lvl10": { "impactValues.ManaCost": 30 },
    "Ability_DoubleJump": { "impactValues.StaminaCost": 5 } },
  "templates": {
    "Explosion_Player_Spell_Fireball_1": {
      "ColliderResourceComponent.colliders[0].dataArray[0].shape.radius": { "mul": 1.5 },
      "ImpactConfiguration.configValues.PushBackStrength": "Big" },
    "Enemy_Vukah_*": { "@where": { "Faction.faction": "Vukah" },
                       "Enemy01BehaviorState.combatCommitmentSetup.view.range": { "mul": 1.5 } },
    "add": [ { "guid": "6b1e0c52-93a4-4f7e-b2d8-1c5a7e9f3d40", "name": "Kiln_Elite_Vukah", "base": "Enemy_Vukah_Melee",
               "fields": { "Level.dataStorage[0]": 20, "ScaleComponent.uniformScale": 1.4,
                           "Enemy01BehaviorState.combatCommitmentSetup.view.range": 36 } } ] },
  "sequences": {
    "Attack_Player_Staff_FixedAnim_Fireball_fast": { "events[SpawnEntityEvent#0].time": 0.45,
                                                     "events[PayUsageCost#0].time": 0.45 } },
  "arsenals": { "template:Enemy_Vukah_Melee": { "attacks[0].description.maxRange": 3.5,
                                                "attacks[*].description.selectionChance": { "mul": 0.5 } } },
  "buffs":  { "0xcdbe9c80": { "defaultLifeTime": 10 } },
  "perks":  { "Perk_Damage_Ice": { "damageModifier.distribution.magicalIceDamage": { "mul": 2 } } },
  "skills": { "item:Ability_DoubleJump": { "costs": 1 } } }
```

### Sections
| Section | Entries (selector keys) | Root struct | Count (1285601) |
|---|---|---|---|
| `templates` | template name (`Enemy_Vukah_Melee`), GUID, `0x` id (FNV-1a of the GUID), glob | `keen::ecs::TemplateResource`; paths start with a component type name | 12,269 |
| `arsenals` | arsenal GUID, `template:<template name>` (the template's `EnemyArsenalReference.arsenal`) | `keen::enemy::EnemyArsenalResource` (`guid`, `attacks[]`, `behaviors[]`) | 201 |
| `sequences` | sub-sequence name (`Attack_Player_Staff_FixedAnim_Fireball_fast`), sequence GUID (every part in a pack), `<guid>#k` (one part, starting at zero), glob | `keen::actor::ActorSubSequenceResource` (`events`, `length`, `loop`, `mask`, ...) | 2,162 sub-sequences of 2,157 sequences |
| `buffs` | `0x` buff type id (`buff_<id>` as name) | `keen::BuffType` (`defaultLifeTime`, `slot`, `applyType`, `impact`, `impactValues`, `uiValues`, ...) | 274 |
| `perks` | debug name (`Perk_Damage_Ice`), GUID | `keen::Perk` (`impactValues`, `damageModifier`, `perkArmorSetup`, `uiValues`, ...) | 365 |
| `skills` | `0x` node id (`skill_<id>`), `item:<ability item>` (the node that unlocks it) | `keen::SkillTreeNode` (`costs`, `maxLevel`, `configValues`, `uiPosition`, ...) | 243 |
| `items` (kiln.content's section) | as in kiln.content | `keen::ItemInfo`: the paths kiln.content's flat schema lacks: configs, lists | 4,213 |

When adapting a [server export](../sync.md) for a pack, use `<guid>#0` for the first part of a sequence.
The plain GUID in a raw export names just that part. In a pack it selects every part, even with the export's `@parts` metadata.

Other services add sections of their own (`creatures`: kiln.creatures' variants and spawn rules); see "Pack sections
of other services".

A skill node's cost is also a registry field since 0.2.0-dev.32 (`skills.cost`, Kiln ids `game:skill_<id>`:
[registries/skills.md](../modding/registries/skills.md)): the registry writes the same `costs` member as this section, as a
layer above it (a registry edit wins over the section's and is reported with it; a relative edit composes on it). So are its
amount (`skills.amount`: `configValues.0x0a0c87e7`, its value) and a scaled amount's growth (`skills.amountPerLevel`:
`configValues.0x0a0c87e7.scaleFactor`). A template's `InventoryCraftingStock.canReceiveAreaDeposit` is `storage.areaDeposit`
([registries/storage.md](../modding/registries/storage.md)), the same way, and a loot chest's or loot container's `RandomLootSlotCount` is
`storage.loot.slots.min` / `.max` (since 0.2.0-dev.32.28; a creature's is `creatures.loot.*`). A chest's or container's `RandomLoot.disableRandomLoot` has no registry field: the game reads it when a creature is killed, not when a container is opened.
An enemy's sight is `combatCommitmentSetup.view.range` (the example's 1.5 makes a Vukah's 18 m by day 27 m), not `aggroSetup.viewRange`,
which only sizes the search for candidates; see [creatures.md](creatures.md), "Sight and aggro".

### Paths
- **The game's reflection**, read at run time: dotted field names (`combatCommitmentSetup.view.range`), `[i]` for static arrays
  and BlobArrays, struct base fields included. Every leaf with its value: `entry.Fields()`, `GetJson(path)`, the dump.
- **Templates** start with a component's type name: `Enemy01BehaviorState.…`, `LifeTime.lifeTime`,
  `ColliderResourceComponent.colliders[0].dataArray[0].shape.radius`; `Name#1` for the second component of a type. The
  template's own fields (`family`, `farCulling`, ...) work too.
- **Variant lists** (sequence events, collider shapes, arsenal constraints and actions): `[i]`, `[Type#k]` (the k-th
  element of type `Type`, counted in the list's current order), `[Type]` = `#0`; `[<guid>]` picks the element whose
  `guid` field is that GUID (arsenal attacks); `[*]` = every element (fans out; an empty list has none, which is no
  error); `[Type#*]` = every element of type `Type` (since 0.2.0-dev.32.37; none of that type is no error either).
- **Config values** (`keen::impact::Configurations`: `impactValues`, `configValues`, `ImpactConfiguration.configValues`,
  sequence events' `impactValues`): `.<alias>` or `.0x<config id>`, then optionally a field of the config
  (`.scaleFactor`, `.function`); without one, its value. Aliases:
  - C++-read: `ManaCost` (`0xaf236ece`), `StaminaCost` (`0x727d7f78`), `SpecialAbilityCost` (`0x2de5f1f5`),
    `FuelAmount`, `FuelCharges`, `UsedItem`;
  - every config-bound variable name of the 571 Impact programs (`Damage`, `BuffType`, `Duration`, `NoiseRange`,
    `PushBackStrength`, `SpawnTemplate`, `hitReactionType`, ...): 289 ids, 459 names. A name used for several ids
    (`Speed`) is ambiguous where none of them is present: use the `0x` id. `Content.ConfigVocabulary()` /
    `configs()` list them; programs kiln.assets serves later (tools/impact) are picked up when their count changes.
  - a config a program declares by string (tools/impact `config "mymod.Radius"`): its id is FNV-1a-32 of the string,
    and names with dots go in brackets: `"impactValues[impactsample.HealPerTick]": 4`.
  - **The registry's raw map** (since 0.2.0-dev.32, the raw tier): `buffs.configs` names a buff's configs by the same `0x` ids
    as a registry field ([registries README](../modding/registries/README.md), "Raw configs"), with Conflicts and rollback; it edits
    the configs a buff carries and adds none (this section adds them).
  - **Adding a config**: a config the struct does not have yet (the Fireball explosion has no `PushBackStrength`, so
    its program uses its default Small) is added: the list is re-pointed at a longer copy with an element built from
    an existing config of that id elsewhere in the game data (for an id no game data sets: one of the same program
    variable type, given the new id). Its value type is that config's (`PushBackForce` enum names, numbers, template
    names, ...). Several mods (or code) adding configs to one list: every one's adds reach the game, after the game's own
    configs, in data-pack load order (code after the packs); a mod that unloads takes only its own adds off. The same config
    added by two is one config with the later one's value (a conflict, as for any field); the list itself is no conflict. A
    value set on a config another owner added adds it for the setter too: the config stays while any owner that sets something
    of it is loaded, and a reset of the last thing an owner sets of it takes that owner's add off. The registry (an item's
    `staminaCost`) adds a copy of its own after them.
    **Conflicts** (since 1.0) list a configs list only where an add has no effect there: the game reads the last copy of a
    config, so a mod's add of a config the registry also adds (its own copy, after the mod's) is set aside, and a list put back
    above the adds (the content sync's "match the server") sets every add under it aside. Adds of different configs, the
    registry's among them, all reach the game and are no conflict (before 1.0 a mod's add under any registry add to the same
    list was listed).
    **Limit (1.0): content transactions.** A transaction's rollback ([content.md](content.md), "Content transactions") puts the
    owner's list and its values back, but not Kiln's note of which configs that owner adds to the list. At the owner's next
    add to the same list, a config it added inside the rolled-back transaction comes back (with the config's default value,
    the one it was built from, unless another owner sets one), and a config it took off inside it goes again. Until that next
    add, a reset of a config it took off inside the transaction (by the config's path or by a path above it) takes the owner's
    value off but leaves the config in the list, with its default value. Only Kiln.Blocks' routed weapons use transactions
    today.
- **Read-only**: identity fields (`guid`, `configId`, `configGuid`, `objectId`, `buffTypeId`, `resourceId`, `itemId`,
  `programId`); BlobStrings (names). References (`TemplateReference`, `ObjectReference<…>`) are writable: Kiln checks
  the target (a loaded resource of that type), by GUID or by name (`"SpawnTemplate": "Explosion_Player_Spell_IceBolt_1"`),
  including resources kiln.assets serves (new Impact programs, clones). Program references (`impact` of a buff, perk,
  skill node: `ImpactProgramReference`) take a loaded ImpactProgram's GUID; sequence references take a sequence's
  GUID or sub-sequence name (`"sequences[0].sequence": "My_Cast"` on an item rebinds its trigger). A VFX reference (`VfxComponentResource.vfx`, a sequence's `VfxNotifierEvent`) takes a GUID and is not
  checked on a server, which has no VFX; a client without kiln.vfx keeps only the VFX its game has, and a mod's becomes `"none"`. An item tag
  (`ItemInfo.tags[i].tag`, an `ItemTagReference`) is no resource: it takes a GUID that the item registry's tag list
  (`ItemRegistryResource.itemTags`) holds (since 0.2.0-dev.30.7; before, every tag was refused). A logic entity type (`LogicGraphNodeComponent.type`, `ObjectReference<keen::LogicEntityTypeDefinition>`) is
  an editor-only type cooked into `keen::LogicSystemResource.entityTypes`: it takes a GUID whose FNV-1a-32 hash is
  listed in `LogicSystemResource.entityTypes` (or `"none"` to clear), and sibling `LogicGraphNodeComponent.typeId`
  (`typeId.id`) follows (the content sync does not send it: the type brings it). A shape's `voxelObject` and a terrain shape's `terrainVoxelObject` take the GUID of a loaded or served
  `keen::VoxelModelResource` of their own kind, as the game's data pairs them: `voxelObject` a shape's model
  (`isTerrain` clear), `terrainVoxelObject` a terrain model (`isTerrain` set). A drop table (`DefaultInventory.defaultInventory`,
  `TransformToLoot.defaultInventory`; since 0.2.0-dev.32.25, kiln#198) is set on a template **clone** only, such as a crop's
  growth stage: it takes a [drops](../modding/registries/drops.md#a-table-of-the-mods-own) registry id (`game:<table>`, or
  `<mod>:<name>` of a table a mod adds with `Drops.AddLike`) or a table's GUID, checked against the tables the game's archive
  has and the ones Kiln serves (tables load when first used, so a table need not be loaded). A game template keeps its own
  table: setting one there is refused (`{"reset": true}` back to the game's value stays allowed); edit the table itself through
  the drops registry instead. This reference is a server-only edit: joined clients receive neither the definition's table
  reference nor its effective override, so their clone keeps the base template's game table (cleared added tables from
  `Drops.AddLike` with `Entries.Clear()` / `GameStart` `list: clear` / `fields.entries` give cloned plant/harvest stages a clean loot pool with no copied vanilla stacks). A reference whose type Kiln has no check for stays read-only.
  - **A target Kiln cannot confirm is written** (since 0.2.0-dev.33.33; before, it was refused), and kiln.log warns once
    for a rule and GUID, naming the mod, the file and the rule (a definition: its name; code: the mod): a GUID nothing
    has, or another type's (`is a keen::Perk, not a keen::RenderModel`), an item tag or logic entity
    type the game does not list, a voxel model of the other kind, a drop table nothing has. A type only the game's
    editor has (a loca tag, a workshop, an entity tag) gets an information line: nothing has such a resource, so nothing can be checked. **A wrong UI image stops the game when it draws it**, and the warning says so. A dedicated server
    has no pictures, sounds or models and says nothing about those; clients do. Still refused: a name Kiln does not
    find, a buff that is not loaded, a skill node the world's tree lacks, and an animation graph nothing has (a creature
    without its graph stands still, so it keeps the one it had).
  - **On joined clients** a reference of the server's that this game cannot confirm (the mod that brings the picture or model is
    not installed here) is not written: the game keeps its own there, with one warning
    ([sync.md](../sync.md#content-sync)).
  - **The id beside a reference** follows it: the game keeps one beside many references and mostly reads only that (a
    drop table row's `itemRef` / `item`, `workshop` / `workshopId`, `sequence` / `sequenceId`, `perkReferences[i]` /
    `perkIds[i]`, `materialOverride` / `materialFeedbackId`, ...). It gets FNV-1a of the GUID; `"none"` writes 0 and
    leaves an id that came from somewhere else; `{"reset": true}` takes both back. Since 0.2.0-dev.33.33 (before, only
    `sequenceId`, `programId`, `perkIds` and a logic graph's `typeId` followed), so name the reference alone. A rule that
    names the id too keeps its own value, and a later rule of the same mod that names the reference takes the id again. Two
    mods on one reference or its id: the later load order wins, with a conflict line.
- **Lists of rows**: `uiValues`, and a buff's `whileApplied` and `onCreate`, take a JSON list in place of the game's: `"whileApplied": [ { "slot": "Chest", "vfx": "<guid>",
  "offset.orientationOffset.w": 1 } ]`. A field a row does not name is zero, so a rotation has to say its `w`.
  Rows have none of the ids above, and a reference in a row that Kiln cannot confirm is still refused.

### Values
As in kiln.content: numbers, `true` / `false`, enum names (`"Big"`), flag lists (`["Magic", "AoE"]`, also
`["+Run", "-FleeHome"]` relative to the original), times in seconds, `"0x…"`, GUIDs / names for references, and ops on
the game's original value: `{"mul": 1.5}`, `{"add": 2}`, `{"min": 1, "max": 9}`, `raiseOnly` / `lowerOnly`,
`{"set": v}`, `{"reset": true}` (this owner's layer off). An object for a struct sets its fields
(`"damageModifier.distribution": {"magicalIceDamage": 1}`). `@where` takes conditions on the **original** values of
any path (`"Faction.faction": "Vukah"`, `"LifeTime.lifeTime": ">2"`, a list = any of) and `name` (a glob).

### What follows a change
- **Tooltips**: a config with a loca tag next to a `uiValues` list (items, perks, buffs, skill nodes) has a tooltip
  value with `locaId` = FNV-1a(locaTag): it follows, scaled by the config's `valueFormat` (Normal ×1, Percentage ×100,
  Duration ms ×1000, Float ×100). Fireball I: ManaCost 30 → `uiValues[0].value` 30; the cast time stays 2500.
  The row is found by its `locaId`, never by its place: a list of rows in another order than the game's keeps each value. In a rule, a
  list of rows applies before the rule's configs, so the tooltip follows on the list the entry keeps. The content sync sends the config and
  a list as a whole, never a followed row or a value set in a list the entry no longer has; the receiver's config brings the row.
- **Event order**: the game walks a sub-sequence's events in order and stops at the first one at or after the current
  time window (server 0x34620), so events must stay sorted by time. After a time change Kiln points the events list
  at a sorted copy (an internal layer), recomputed whenever layers change. `[Type#k]` counts in that current order.
- **Template replication flags (since 1.0, `gamedata.template_flags`)**: the game copies `TemplateResource.farCulling`
  and `TemplateResource.omitTransformReplication` into each world's `TemplateInfo` once during `RegisterTemplateInfo`.
  Whenever a Kiln template clone's `fields`, a `CreatureBlock.Tweak`, a data-pack `templates` rule or a runtime
  `Content.Templates` edit changes either flag (or reverts it on reload/unload), Kiln mirrors the changed byte(s) into
  each live world's `TemplateInfo` (server immediately, and a hosted client world on its next Pre tick). Templates whose
  flags were not changed keep the game's exact bytes untouched. For per-template distances beyond 200 m, see
  [`creatures.visibilityRange`](../modding/registries/creatures.md) and
  [world.md](world.md#per-template-visibility-range-since-020-dev3337).

## When a change takes effect, and for whom
| Data | Read by the game | Takes effect | Vanilla client | Kiln client |
|---|---|---|---|---|
| template-only components (`Enemy01BehaviorState`, `EnemyArsenalReference`, `Aggro`, `EnemyScaling`, `ColliderResourceComponent`, `ImpactConfiguration`, ...) | shared: every entity of the template reads the template data through its template slot | **at once**, existing and new entities (lab: a spawned Vukah's GetTemplateComponent is the data Kiln changed) | server-only data: plays along | same values (sync) |
| template replication flags (`farCulling`, `omitTransformReplication`) | mirrored by Kiln (`gamedata.template_flags`, since 1.0) into live world `TemplateInfo` when changed; copied into each entity track at creation and archetype migration | **next spawn** (and archetype migration; for existing creatures at once, use `creatures.visibilityRange`) | server-decided relevance: plays along | same (hosted client world mirrors too) |
| dynamic components' template values (`Level`, `ScaleComponent`, `LifeTime`, `Faction`, `Movement`, ...) | copied into each entity at spawn | **next spawn** (lab: a Fireball projectile spawned after the change had LifeTime 8 s) | replicated state (level, scale, faction) | same |
| config values on items, templates, sequence events, buffs, perks, skills | copied into each Impact instance when it starts | next cast / projectile / buff | server decides; tooltips vanilla | tooltips follow (sync) |
| costs (`ManaCost`, `StaminaCost`, ... on the item or the ability's cost item) | at every payment | next payment | pays the server's cost; tooltip / prediction vanilla [client checklist] | right |
| sequence event times, lengths | while the sequence plays | next playback | server acts at the new time, the client plays VFX/animation at the vanilla time | in step (sync) |
| arsenal attacks and rules | by the AI while choosing | next decision | server-only | same |
| skill node costs | at unlock | next unlock | the client's skill-tree UI checks its own costs [client checklist] | right |

Entities of templates only Kiln has (clones) reach a joining Kiln client after its content answer. Entities of the game's own
templates are not held back, so one can reach a client before a changed value does. A value the server wrote into the template
and also set on the living entity is not sent at all: the client takes it from its own template. For an NPC's look, set it on
the NPC ([appearance.md](appearance.md)), not on the template too.

### Global edits vs one creature
A `templates` / `arsenals` change is **global**: template data is one shared, read-only copy per template, so every
entity of that template, now and later, sees it. Per-creature changes are kiln.creatures': its per-entity setters
(level, faction, scale, resistances, ...) and its private AI-settings copies (one entity's template slot pointed at a
copy). An entity with a private copy keeps reading its copy; kiln.creatures re-copies the template's current bytes on
`ContentReadyEvent` (and keeps its overrides on top), so global edits reach it after the next application. A variant
that needs its own permanent numbers and its own name is a **clone**.

### Field edits and data rules on one resource
A mod can change a field of a resource in code (`ReflectedResource.Set`, `resource["field"] = value`, `Overrides`) while data
rules change the same resource. The game asks for a resource once per world and keeps the pointer, so the rules (a pack's change, a
clone's own fields, a list a rule made longer) are written into the block it was served. Since 1.0 a field edit is written into that
block too, so it reaches what the table above says a data rule reaches, at the same moment. kiln.content keeps one record per edited
resource (`kiln.internal.resource_rules`, [README](README.md#kiln-internal-tables)), and the block holds, in this order:

1. the resource's bytes without rules;
2. the edits made before the world started;
3. the rules' current values, a list a rule made longer included;
4. the edits made while the world runs.

A field you set before the world starts is the value that data rules work on; a field you set while the world runs replaces their
result until that world ends.

- A rule that is added, changed or removed while the world runs works on the edits made before the world and stays under the ones
  made while it runs. A resource with no field edit costs nothing, and an edit costs one write of its field, not a new resource.
- Giving an edit back brings the rules' value back, or the game's where no rule changes the field. A data pack counts its `mul` or
  `add` once, when the packs are applied: when an edit made before the world goes from under one, the packs are applied again at the
  next step.
- At the world's end the rules go and the edits stay in the block, and each edit counts as made before the next world, so the next
  world applies each rule once (a second hosted world, a reload, no restart in between). A dedicated server runs one world: there the
  game's own bytes are put back.
- **An override another mod puts while the world runs** (`Assets.Override`, a Gate write) is the exception: the game holds the bytes
  it was served before, so neither the override nor a field edit made on top of it reaches what already asked for the resource in this
  world. Such an edit is served as a copy of the override with the edit in, composed in the same order, and is written into the
  override's own block when the world ends. An override that was there when the world started is the block the game reads.
- When another override comes over a resource that has field edits, or the game has the resource at another place in the middle of a
  world, a new edit is refused and one warning is logged; an edit that is given back still goes out of the block under that override.
  Edits can be made again when the override goes. The next world reads what is served when it starts: the edits are in it when those
  are the bytes they were set on (the game's own at a new place, the same override put again). Else that world runs without them, and
  a warning says so, until the mod that set them is loaded again.
- A registry entry's base value is the game's own, not the edited one; the value now is the edited one.
- A creature with a private copy of its settings ([above](#global-edits-vs-one-creature)) sees a field edit when a data rule's change
  would reach it: when kiln.creatures copies the template again.
- An edit of an element of a list that a rule replaced is refused, and the message names the list: the game reads the rule's list,
  so the edit would change nothing. A rule that replaces the list after an edit made while the world runs was taken logs a
  warning, once. An edit made before the world lies under the rule, which made its list over it: nothing is logged.
- `Original(path)` and the "(was X)" of `Set`'s message are as before: what the resource served when the first edit was made,
  the rules' values of that moment included (before the world starts, the value without them).
- The Gate's asset `override` that names another asset copies what that asset serves at the write, as before: its data rules'
  values (a clone's own fields, a pack's change) and its field edits are in the copy. Every list it refers to is brought into the
  copy, so a list a rule made longer reads right there; one whose list can't be read is refused with the list's name
  (`gate:refused:`).
- Since 1.0 a field edit and its give-backs (`ReflectedResource.Set` and the indexer, `ReflectedResource.Restore`,
  `ReflectedResource.RestoreAll`, and `Overrides.RestoreAll` for fields) take kiln.content's store lock, which a pack section's
  handlers ([below](#pack-sections-of-other-services)) run under. A section's handler must not wait for a thread that is changing
  fields (a lock that thread holds while it calls `Set`, say): the two would wait for each other for ever. A field change made
  inside an `Overrides.Claim`'s apply or restore while a section on another thread waits for `Overrides` is refused instead
  ([typed-fields](../modding/typed-fields.md)).

## Clones (`"add"`)
Since 0.2.0-dev.32 every clone a mod makes (this section's `"add"` lists, `define()`, `Content.<Section>.Define`, Kiln.Blocks'
statuses, perks, abilities and spells) is also an entry of the registry its base is an entry of (`creatures`, `impacts`, `buffs`,
`perks`, `abilities`): `<mod>:<its name without "<mod>.">`, listed in registry.json's `added` (source `front-end:...`), and other mods'
registry edits reach it; the clone itself is made exactly as before. A registry entry add of those registries (`AddLike`) is a clone
made here too, under the entry's stable GUID ([registries](../modding/registries/README.md#entry-add-and-remove-gamestart-only)).
```json
"templates": { "add": [ { "guid": "6b1e0c52-93a4-4f7e-b2d8-1c5a7e9f3d40", "name": "Kiln_Elite_Vukah",
                          "base": "Enemy_Vukah_Melee", "fields": { "Level.dataStorage[0]": 20 } } ] }
```
- A clone starts from the game's original, not from what other mods' data rules changed (a [field edit in code](#field-edits-and-data-rules-on-one-resource) that its base holds when the clone is made comes along); a mod that wants another mod's values states them. A clone of a clone takes the definitions before it, oldest first, then its own.
- A new template with a fixed GUID (saves and clients find it again; never change a released GUID), a name, a base
  template and field values (any templates path, configs included; adds allowed). Kiln copies the base template's
  resource, serves it through kiln.assets as a new resource, and registers it in the running world with the game's
  own template registration (the same call the game makes for every template at world start), then sets the fields.
  kiln.spawn, kiln.creatures and the game spawn it by name like any template (`Spawn.Entity("Kiln_Elite_Vukah", pos)`).
- **Forward references**: a clone's `fields` that reference another clone defined later in the same `"add"` batch (for
  example `Upgrade.levels[2].upgradeEntity` on a plant template before its harvest stage in `templates.add`) or defined in a
  subsequent `Define` call automatically retry and apply once the target clone registers (`kiln#198`).
- **The fields are a layer of an internal owner ("gamedata definitions")**: the clone's originals are the base's values, so
  later rules (`"Kiln_Elite_Vukah": {...}`, globs) and mods' code layers work on clones and win over the definition.
- **Lifecycle**: registered at world load (before the save is read) or at once when defined later; it stays
  registered until the process ends (a template cannot be removed); a pack definition that goes away is listed as
  `orphaned`. Redefining a GUID updates its fields; its base and name cannot change. Room: the game's template table
  holds 13,000 and the game data of Enshrouded Patch #2 has 12,454 templates; since 0.2.0-dev.33.29 a world gets 16,384
  places when mods need them ([Template room](#template-room)). Kiln reads the room from the running game and refuses
  clones beyond it. The table is only one limit. How many places are left, and who uses them:
  [room for creatures](#room-for-creatures).
- **World load with creature packs (since 0.2.0-dev.33).** The game stores each template's component data in a shared 340,000-entry
  span arena. On client build 27234833, [issue #272](https://github.com/Kiln-Team/kiln/issues/272) reported 331,176
  entries used without packs, 339,683 with 72 added templates, and a `No allocator set in BaseDynamicArray` world-load
  failure with 85. On verified client and server builds (`gamedata.template_span_overflow`), Kiln spills overflow spans
  into Kiln-owned memory slabs without moving earlier templates' spans. A storage that overflows needs about 5.19 MiB
  for its first slab and normally 1 MiB per additional slab. Kiln releases the slabs after it confirms the game has
  cleared that storage. The template table's own limit still applies, and a load can still fail
  if Kiln cannot allocate a slab or verify the current buffer. Native tests cover the reported load size. In-game
  confirmation is pending. When `gamedata.template_span_overflow` is unavailable or held on client 27234833, Kiln falls
  back to warning in the main menu and `kiln.log` when the active kiln-eml or hosted ShroudForge change journal records
  at least 72 distinct new root templates (naming the largest contributors first). With a verified
  `gamedata.template_span_layout`, Kiln also checks remaining space before registering runtime clones. Without that
  layout Kiln cannot check span capacity.
- **Clients**: a clone is a new template, so clients need its definition. The content sync sends every definition as the
  section's `"add"` list and a Kiln client registers it in its own world before the values. A mod with clones declares
  `"clients": "kiln"` in its manifest; servers then refuse vanilla clients unless `modSync` is `off`.
  Where one is let in, entities of the clone are kept from it: it would crash on them (docs/kiln/network.md "Clients without Kiln").
  A Kiln client gets them after its content ack, so the definition is in place first.
- **Sequences**: `"sequences": {"add": [{"guid", "name", "base": <sub-sequence name or sequence GUID, or (since
  0.2.0-dev.32.37) "item:<name>": the sequence that item casts, its `sequences[0].sequence`>, "fields":
  {...}}]}` copies the base ActorSequenceResource (all its sub-sequences; fields apply to sub-sequence 0, the others
  are `<name>#k`), serves it through kiln.assets and inserts it into the world's ActionSequenceRegistry (key
  FNV-1a(GUID), the id items and NetworkActor use). An item uses it through `sequences[i].sequence` (its
  `sequenceId` follows): a new spell = an ammo item clone (kiln.content) + a cast sequence clone (here) + a
  projectile template clone. `"add"` lists are registered before the pack's other sections, so rules of the same
  pack may name the clone. That key is a 32-bit hash, so two GUIDs can share it: a new sequence whose key another
  sequence has, the game's or a mod's, is refused and the log names both (since 0.2.0-dev.33.29; until then it could
  replace the other one). Give it another GUID. Defining your own sequence again still replaces it.
  Since 0.2.0-dev.33.42 a clone can also get events its base has not: [`addEvents`](#events-added-to-a-sequence-clone).
- **A template's base by item**: `"base": "item:<name>"` is the template that item places (`equipment.placedEntity`),
  found when the items are there, a mod's new item included.
- **Components the base lacks**: `"addComponents": ["ComfortProvider"]` gives the clone those components of the game's
  types, zeroed, for its `fields` to fill in. The component list is kept sorted by type name, as the game's are.
- **A flyer that starts on the ground**: `"startsOnGround": true` (since 0.2.0-dev.33.28, experimental) on a clone that gets `Flying` makes every
  new creature of it start on the ground, however high it appears. Without it the game chooses once, by the ground under
  the body: a little above the ground it already starts in the air, and stays a flyer. Blocks write it for a
  [ground creature with `flightRoles`](../modding/npc-blocks.md#flying-creatures).
- **Components the base has and the clone doesn't**: `"removeComponents": ["SubEntities", "HookShotAnchorSubEntity"]` leaves them out of the
  clone's list (the base's gear, on a creature with a body of its own). A valid component the base doesn't have is skipped; unknown names,
  `CurrentTransform` and, on an actor, what a puppet needs to live (`Actor`, `ActorInput`, `NetworkActor`, `Velocity`, `LastTransform`,
  `Faction` and the four animation graph components) are refused.
- **Components deep-copied from another template**: `"copyComponents": {"Destructible": "Prop_Door_Large_Iron_02", "LogicGraphNodeComponent": "Prop_Door_Large_Iron_02"}`
  deep-copies each named component whole — with all its nested structs, lists, strings, optionals, variants and
  references — from the donor template (named by template name, GUID, `0x` id, or `item:<name>`, reading the donor's
  original bytes before other mods' runtime overrides). Added when absent, or replaces the clone's existing component of
  that type; `CurrentTransform`, actor essentials, missing components and self-copy are refused. Clone structural edits
  run in order: `removeComponents`, `addComponents`, `copyComponents`, `growArrays`, then `fields`.
- **Extending or seeding lists (`growArrays`)**: `"growArrays": {"ColliderResourceComponent.colliders[0].dataArray": 3}`
  makes each listed `BlobArray` (named as a field path, processed in JSON key order) at least that long (1..64) before
  `fields` apply:
  - On a **non-empty** list with an integer count, the list moves behind the clone's data and each new element is a copy
    of the last (a variant gets an independent payload copy; all self-relative offsets are shifted). A list already long
    enough stays unchanged.
  - On an **empty** non-variant list (structs, scalars, enums, flags, refs, nested blobs — such as `colliders`,
    `joltObjects` or `shapeIndexList` on an `addComponents` `ColliderResourceComponent`), an integer count seeds
    zero-initialized elements (refusing types with non-blob/editor members).
  - On a **`BlobVariant` list** (empty or non-empty), `{"count": N, "type": "<TypeName>"}` (short name like
    `"BoxColliderData"` or qualified `"keen::ecs::BoxColliderData"`, verified to derive from the variant's base type)
    seeds (or appends, preserving earlier elements) zero-initialized instances of that concrete type. Note that zeroed
    quaternions (`orientation.w`) start at `0` and should be set to `1` in `fields`.
  - A prop block with several `Colliders` uses `growArrays` for both `dataArray` and `joltObjects[0].shapeIndexList`
    (indices `0, 1, 2`): `dataArray` alone does not add those boxes to the physics object, and the placed compound shape
    and cursor bounding box need distinct cache hashes.
  ```json
  "templates": {
    "add": [{
      "guid": "6b1e0c52-93a4-4f7e-b2d8-1c5a7e9f3d41",
      "name": "MyMod_Authored_Door",
      "base": "Prop_Plain_Base",
      "addComponents": ["ColliderResourceComponent", "LogicGraphNodeComponent"],
      "copyComponents": { "Destructible": "Prop_Door_Large_Iron_02" },
      "growArrays": {
        "ColliderResourceComponent.colliders": 1,
        "ColliderResourceComponent.colliders[0].dataArray": { "count": 1, "type": "BoxColliderData" },
        "ColliderResourceComponent.colliders[0].joltObjects": 1,
        "ColliderResourceComponent.colliders[0].joltObjects[0].shapeIndexList": 1
      },
      "fields": {
        "LogicGraphNodeComponent.type": "3c69cf61-bf54-434c-8484-a59e96cf945e",
        "ColliderResourceComponent.colliders[0].dataArray[0].orientation.w": 1,
        "ColliderResourceComponent.colliders[0].dataArray[0].shape.halfSize.x": 0.5,
        "ColliderResourceComponent.colliders[0].dataArray[0].shape.halfSize.y": 1.0,
        "ColliderResourceComponent.colliders[0].dataArray[0].shape.halfSize.z": 0.1,
        "ColliderResourceComponent.colliders[0].joltObjects[0].shapeIndexList[0]": 0
      }
    }]
  }
  ```
- **A reference from an item**: a reference field takes `"item:<name>.<path>"`, what that item has in that field:
  `"ModelResource.model": "item:Prop_Production_T1_Drying_Rack.iconModel"`. A dedicated server has no models or
  sounds, so it carries a model's or a sound's GUID for its clients unchecked.
- Perks and buffs: see "Perk and buff clones" below.

### Events added to a sequence clone

Since 0.2.0-dev.33.42. `fields` changes the events a clone has; `addEvents` gives it more. Each added event is a **whole copy of an
event of this or another sequence**, with every list, string and reference in it, put into the clone's list by its time.
Say the greatsword's uppercut scales how far its animation carries the body (a `RootMotionScaleModifierEvent`) and the
daggers' heavy attack does not: this is the daggers' attack with the greatsword's event.

```json
"sequences": {
  "add": [{
    "guid": "3f6d1a2b-7c4e-4f19-9b0a-6d2e8c5a1f47",
    "name": "MyMod_Daggers_Heavy",
    "base": "Attack_Player_Melee_Heavy_Daggers_1_HitFlee",
    "addEvents": [
      { "from": "Attack_Player_Melee_Heavy_2H_GreatSword_Uppercut", "event": "RootMotionScaleModifierEvent",
        "time": 0.2, "fields": { "scaleMod.z": 1.5, "duration": 0.4 } }
    ]
  }]
}
```

The same from code, with what the clone holds afterwards:

```csharp
using Kiln;

if (Capabilities.Is("kiln.content")) Content.OnReady(_ =>
{
    if (!Content.GameDataAvailable || !Capabilities.Is("gamedata.template_clones")) return;
    var made = Content.Sequences.Define(new GameDataClone
    {
        Guid = Guid.Parse("3f6d1a2b-7c4e-4f19-9b0a-6d2e8c5a1f47"),
        Name = "MyMod_Daggers_Heavy",
        Base = "Attack_Player_Melee_Heavy_Daggers_1_HitFlee",
        AddEvents =
        {
            new GameDataEventCopy
            {
                Event = "RootMotionScaleModifierEvent",
                From = "Attack_Player_Melee_Heavy_2H_GreatSword_Uppercut",
                Time = TimeSpan.FromSeconds(0.2),
                Fields = { ["scaleMod.z"] = 1.5, ["duration"] = 0.4 },
            },
        },
    });
    if (Content.Sequences.Get(made.Name) is not { } clone) { Log.Warn($"not built yet: {made.Error}"); return; }
    foreach (var e in clone.GetJson("events")!["value"]!.AsArray())
        Log.Info($"{(string?)e!["$type"]} at {e["time"]}");
});
```

| Key | What it says |
|---|---|
| `event` (required) | The event's type and, after `#`, which of that type in the source, counted from 0: `"SpawnImpact#1"`. No `#`: the first. |
| `from` | Where it is copied from: a sub-sequence's name, a sequence's GUID, `"<guid>#k"`, `"item:<name>"` or another clone. Left out: the clone's `base`, the same sub-sequence as the one added to. |
| `time` | Seconds from the sub-sequence's start. Left out: the time it has where it is copied from. |
| `subSequence` | Which of the clone's sub-sequences gets it, counted from 0 (the default). |
| `extend` | `true`: when the event would end after the sub-sequence does, the sub-sequence gets longer: to the event's end, and at least 0.1 s past its start. |
| `fields` | Values inside the copied event, written like a rule's, with paths inside the event. The time goes in `time`. |

- **The source.** Events are copied from the game's original sequence, not from what rules changed on it. From another
  clone an event comes with the values that clone's definition gives it, but without what the definition adds to a list
  inside the event. An event cannot be made from nothing: some sequence has to have it.
- **Finding the names.** A weapon's attacks are the `sequences` of its item:
  `Content.ItemData.Get("<item name>")!.GetJson("sequences")` lists them. The heavy attack on the ground is the one with
  `triggeredBy` `Heavy` and the requirement `IsGrounded` ([every slot](../modding/item-blocks.md#slots)); its `sequence`
  is a GUID, and `base` and `from` take it as it is. What a sequence has, with every value inside its events, is in
  `Content.Sequences.Get("<name or GUID>")!.GetJson("events")`.
- **The copy brings the source's values**; `fields` gives it your own, by the names that JSON shows. A
  `RootMotionScaleModifierEvent` has `scaleMod`, how far the animation moves the body for the event's `duration`: `z` ahead,
  `x` sideways, `y` up, each a multiple with 1 as animated.
- **Order.** The list stays in time order; an added event goes behind the ones of the same time. Nothing in the game's
  data names an event by its place in the list: a loop and a scope are spans of time, and a follow-up or an attack's
  collider names its event by the event's `eventGuid`. A copy whose `eventGuid` another event of its type in the
  sub-sequence already has gets one of its own, so the same event can be copied as often as you like.
- **Counting events.** The clone's own `fields` (`events[SpawnImpact#1]…`, `events[*]…`) count and reach the base's
  events, as if nothing had been added; an added event takes its values from its own `fields`. Everything else (rules,
  reads, a clone of this clone) counts all events in time order.
- **Length.** The sub-sequence's `length` stays unless you ask: `extend`, or `"length"` in `fields`. An event past the
  end is refused. One exactly at the end is taken with a warning: the game stops at the end and may never run it.
- **How many.** As many as you like, in one clone. The list holds what the format holds; Kiln reads a sequence of up to
  16 MB.
- **More than one mod.** A clone has one definition. A mod that wants more events on another mod's clone makes a clone
  of that clone: it has the added events and their values, and can add its own. `from` can name another mod's clone too;
  Kiln waits until it is there.
- **Item blocks.** A [move](../modding/item-blocks.md) without follow-ups whose `like` names such a clone clones it, so
  the move has the added events.
- **Changing it later.** New `fields` of an added event apply at once. A different list (`event`, `from`, `time`,
  `subSequence`, `extend`) is in the game from the next start, and the definition says so in its warnings. The same goes
  for a player who leaves one server and joins another whose list for this clone is a different one, without starting the
  game again in between: their `kiln.log` says so.
- **When it does not work**, the definition's state and error say why, in words: "the base … has no SpawnImpact#3 (it
  has 1 of that kind, counted from 0)", "its time 2 s is past the end of sub-sequence 0 (1 s)", "there is no sequence …".
  `kiln.log` has the same reason, once: "gamedata: clone MyMod_Daggers_Heavy is not made: …". Look there first when you
  define in `OnLoad`: no world is there yet, so `Define` can't tell you.
- **Multiplayer.** The server sends the definition to joining players, who build the same clone. A joined player needs
  Kiln 0.2.0-dev.33.42 or newer: an older Kiln builds the clone without the added events, so their game does not match the
  server's. Set your mod's minimum Kiln version to 0.2.0-dev.33.42. Without Kiln there are no clones at all (see **Clients**
  above).

## Perk and buff clones
```json
{ "format": 1,
  "buffs": { "add": [ { "guid": "c7a1e5d2-49b6-4f80-a3d1-2e6b9f0c4a58", "name": "Kiln_Sample_Frostbite", "base": "0x5f425faf",
                        "displayName": "Frostbite", "description": "Bitter cold gnaws at you.",
                        "texts": { "de": { "name": "Frostbiss", "description": "Beißende Kälte nagt an dir." } },
                        "fields": { "defaultLifeTime": 8 } } ] },
  "perks": { "add": [ { "guid": "3b8f0d6e-15c2-4a97-8e4b-d1f6a2c97e03", "name": "Kiln_Sample_FrostbiteEdge",
                        "base": "Perk_OnDamage_Dealt_Debuff_Poisoned_T2", "displayName": "Frostbite Edge",
                        "description": "Hits inflict Frostbite.",
                        "fields": { "impactValues.BuffType": "Kiln_Sample_Frostbite",
                                    "impact": "c40bd1c7-48dd-44a5-8d6b-8222e62acb84" } } ] } }
```
- The same `"add"` rules as templates: a fixed GUID (never change a released one), a `name`, a `base` of the same
  section (perks: debug name, GUID, `0x` id; buffs: `buff_<id>` / `0x<id>`, a GUID, or a clone's name), `fields` as
  layers of the "gamedata definitions" owner (any path of the section; mods' rules and code sit on top; rules of the
  same pack may name the clone). The id is FNV-1a of the GUID, as the game pairs its own: `PerkId` (`perkIds[i]`, the
  PerkRegistry's key) and `buffTypeId` (a `BuffTypeReference`'s GUID hashes to it). A new perk whose id another perk has
  is refused and the log names both, as for sequences (since 0.2.0-dev.33.29; until then it could replace another mod's).
- **Saving buff clones** (since 0.2.0-dev.33.39). Set `"isSaved": true` in the clone's own `fields` object or
  code definition's `Fields`. A later `buffs.saved` edit can also opt the clone in or out. Inheriting the flag from
  a game effect or another clone is not enough. See [player buff slots](#player-buff-slots-since-020-dev3338).
- **Texts** (perks and buffs only): `displayName` / `description` (every language) and `texts` per language key
  (`"en"`, `"de"`, `"pt-BR"`, `"*"`; a string = the name). The clone gets new loca tags (GUIDs derived from its own);
  kiln.content's loca hooks answer them on clients, by the game's current language (fallback: the primary language,
  then `en`, then `*`). Without texts the clone shows its base's name. Icons stay the base's (`icon` is a UiTexture).
- **Perks**: Kiln copies the base `keen::Perk` resource (debug name = the clone's name), serves it through kiln.assets
  as a new resource and inserts it into each world's PerkRegistry id map (the map the game's PerkRegistryFind reads):
  kiln.log "perk Kiln_Sample_FrostbiteEdge (…, id 0x4b76be40, clone of Perk_OnDamage_Dealt_Debuff_Poisoned_T2)
  registered in the server world's perk registry (366 perks)".
- **Perk room** (since 0.2.0-dev.33): no fixed room. The game makes each world's perk list for its own perks with half
  of it free at most (372 perks on Patch #2: room for 512, so 140 for every mod together) and never grows it. Kiln grows
  it when a perk clone needs more: at Kiln's step of that world (`Pre`, when none of the world's programs runs) it has the
  game build a list at least twice as big with the game's own memory, copies every entry in, checks that the game finds
  each one, and swaps it in (kiln.log "the server world's perk list grew from 1024 to 2048 slots: room for 1024 perks,
  512 now (372 of the game's own) …"). A perk defined at another moment (a mod's `OnLoad`, the content sync) waits for
  that step: state `waiting` with the reason "… it grows at the world's next step", then `registered` at the very next
  step (a joining client's perks do not wait for the next 25th). The table the growth replaced stays allocated through
  that step and is freed at the world's next one, by the game's own destroy (kiln.log "the server world's replaced perk
  table (12416 bytes) is freed by the game's own destroy"); on a game build where Kiln cannot verify that destroy it stays
  allocated (12,416 bytes the first time) and the status says why (`freeWhy`). The server and
  every Kiln client grow their own lists, so a client that holds more perks (its own mods, the server's placeholders)
  no longer runs out first. A player whose Kiln cannot grow its list (a Kiln before 0.2.0-dev.33.3, a game build Kiln
  cannot verify) still has the game's room only and is refused at the join with the reason; so on the server a perk
  registered past the game's own room carries a warning in its definition (`Warnings`: "past the game's own perk room
  (512 perks): a player whose Kiln cannot make the perk list bigger … is refused at the join"), and kiln.log says it
  once per world ("the server world now holds more perks than the game's own room (512) …"). On a game build whose list Kiln cannot verify (capability row `gamedata.perk_room`
  unavailable) a perk past the game's room is refused, state `error`: "the game's perk list is full (512 of 512: 372 of
  the game's own, the rest added by mods and kept for mods that are gone); Kiln cannot make the game's perk list bigger
  on this game build …" (in plain words, as a joining player reads it; kiln.log's boot line, the status's `detail` and
  the capability row name the sigdb parts that did not check out). The status (`clones.perkRoom`: `canGrow`, `why`,
  `detail`, `canFree`, `freeWhy`, and per world its slots, room, used, the game's own slots, how often it grew and the
  bytes of the replaced tables still allocated and already freed) shows the room; there is no budget call for perks (the list grows; `Content.Buffs.GetBudget()` is
  for Kiln's fixed buff room).
- **A refused perk, from a mod**: `Content.Perks.Define(...)` throws `ArgumentException` with the reason when the
  definition is refused at once (a world runs); a definition made before the world (`OnLoad`, a block, a data pack)
  registers at world load, and its outcome is `Content.GameDataDefinitions()`: the definition with the GUID (a block
  handle's `Guid`) has `State` (`registered`, `waiting`, `error`) and `Error` (why); kiln.log has a warning per refused
  perk.
- **A perk clone runs its base's program.** Read that program before choosing a base: `python3 tools/impact/impact.py dis <its impact GUID>`.
  The only on-hit program in the game (`4abf7534-…`, the seven `Perk_OnDamage_Dealt_Debuff_Poisoned_T*`) checks the weapon category
  and lets **daggers** through, so a clone of it on a sword never fires; it does read `BuffType` and `ChanceValue` from the clone.
  NewItems' Frostbite Edge therefore runs its own program (`mods/samples/NewItems/impact/frostbite_edge.kimp`, served from `assets/`, no weapon
  check), set by `"impact"`. mods/tests/perkhit-test proves all of it through the game's hit path.
- **A perk runs only once its enhancement is unlocked.** `equipment_impacts` (`0x145570`) starts a perk's program for an item in an equipment
  slot for slot indices below `PerkContainerNew.unlockedPerks`. A new item has 0, `Items.Give` with an Epic `Gear` too: the tooltip lists the
  enhancements, but nothing runs until the game's upgrade (`UnlockPerkEvent`) unlocks them. Frostbite Edge is in slot 2: three upgrades.
  It starts and stops with the item in hand: a hotbar switch ends the perk's entity, switching back starts a new one (lab).
- **Buffs**: buffs are records of the one buff collection, which the game reads through each world's BuffRegistry with
  no runtime map to add to. With the first buff clone Kiln serves the collection from its own copy: the game's records
  at the same indices, then the clones, and a rebuilt map; each world's BuffRegistry is pointed at it. The game's
  records stay where every layer writes (buff tweaks, config adds, tooltips work as before); Kiln's copy follows them
  after each change. kiln.log "the server world's BuffRegistry (… +0x20) reads Kiln's buff collection: 276 buffs
  (2 clones)", and the game's own lookup as a self-check for the first clone of a world, the last of each batch and
  every clone it does not find: "the game's getBuffType(0x26317bd2) in the server world = … (the clone's record, 1 of 2);
  a game buff 0xcdbe9c80 = … (Kiln's copy)".
- **A buff clone's lists are its own** (since 0.2.0-dev.33.33), as an item clone's are: its configs (`impactValues`), its
  tooltip rows (`uiValues`), `onCreate`, `whileApplied` and the VFX resource lists are copied with its record. A value set on
  a clone, in its definition's `fields`, a data pack or code, changes that clone alone, and a rule on the base changes the base
  alone: the clone starts from the game's own values ("Clones" above). Until then the clone's record pointed at its base's lists,
  so a value set on a config, a tooltip row or a VFX row the base already had was written into the game's buff and showed on every
  clone of it, and a rule on such a value of the base showed on its clones. A mod that wants both changed sets the value on both.
  What a list names (a program, a VFX, another buff) is a reference and stays the same thing for both. A buff's program runs on
  the server: a player with an older Kiln has the right effects and still sees one clone's numbers in the tooltips of the base and
  all its clones. The copies take near memory: about 320 bytes a clone on average, 2,912 for the game's largest buffs. A clone with no
  room for one of them is registered all the same: that list stays its base's, as before, and kiln.log and the definition's
  `Warnings` say which ("these lists are still its base's …").
- **Room** (since 0.2.0-dev.29): 4,096 buff clones per process, all mods together. It is Kiln's own quota, not the
  game's: the game finds a buff by its 32-bit id, and a buff on an entity, on the wire (`BuffNetworkData`) or in a save
  carries that id, never a record number, so the room changes nothing the game sends or saves. The records are
  reserved in one block next to the game's collection when the first world loads (804,816 bytes for 4,096 clones
  on a build with 278 game buffs, plus a header of about 100 KB once a clone exists). Kiln sets aside address space
  at startup, including smaller holes (down to 1 MiB) near missed reservations and below the first large free region. It commits
  pages as it uses them. The registries keep reading the game's own collection until there is a clone.
  When the address space next to the collection cannot give that
  block (kiln.log "no memory near the buff collection for 4096 clones … trying the 1024-clone room"), the room is
  1,024 for the process. Capability `gamedata.expanded_buff_room` says which: pending until the first world, then
  available with 4,096 or unavailable with the reason. Sizes are computed in 64 bits and checked before memory is asked
  for. A clone is refused, with its reason, when the room is full ("Kiln's buff collection is full (4096 clones)"),
  when its GUID's id is 0, a game buff's or another clone's (FNV-1a of two GUIDs can be equal: the second is refused
  and the message names the first), and when near memory has no room for a header. The room is fixed until a restart.
- **If neither block fits**, the game keeps its original buffs. For each definition queued in `OnLoad`,
  `Content.Buffs.Definitions()` shows state `error` and explains the missing room after world load.
  Once that failure is known, both registration timings return `CapacityExceeded` with the reason and zero slots.
  Kiln leaves any previously accepted file for the next start and does not queue new ones for a capacity failure.
  Look for `no near memory` in kiln.log or the dedicated server console (interactive or redirected) for the address window.
  The same refusal reason is in `clones.buffCopy.why` in the game data status.
- **Headers** (since 0.2.0-dev.29): the map the game reads is rebuilt and published as a new header when clones are
  added, and an old header is never freed (a game thread may still be reading it). So clones are published in
  batches: a world's load publishes one header for every clone defined before it, one data pack's `"add"` list one
  header for the whole list (also when the pack is applied while the world runs, and for the content sync's
  definitions on a client, and the placeholders of a world's load). kiln.log "buff batch: 2096 clone(s) in the server world, one new header (4370 records); Kiln
  keeps 2 header(s), … bytes, and 804080 bytes of records". A clone defined from code while a world runs is
  published at once, with a header of its own (about 100 KB at 4,096 clones): define many clones in a data pack or
  before the world loads. `status` JSON `clones.buffCopy` counts `headers`, `headerBytes`, `recordBytes` and
  `attaches`.
- **Budget and answers** (since 0.2.0-dev.29; `Content.Buffs` only, any other registry throws `ArgumentException`):
  - `Content.Buffs.GetBudget()` (any thread): a `CapacityQueryResult` for the room, process-wide: `Capacity` 4,096
    (1,024 on the fallback, `Expanded` false), `GameUsed` 0 (the game's own buffs take no clone room), `KilnUsed` the
    clones of loaded mods and of Kiln, `Reserved` the records nothing active uses (a mod that is gone, placeholders,
    orphans, a record whose registration failed after it was taken). `Ok` is false with `Reason` `NotReady` until the
    first world reserved the room. A change posts `CapacityChangedEvent` (`Quota` `gamedata.buff_budget`) at the next
    step; it is measured every 25 steps while something listens, and after each `Define` below.
  - `Content.Buffs.Define(clone, new DefinitionRegistrationOptions(timing))` (and the `JsonObject` overload; tick
    thread): a `DefinitionRegistrationResult`. `RequireRegistered`: registered now (the record in Kiln's copy, the
    world's BuffRegistry reading it, and the game's own getBuffType asked to find it where `gamedata.buff_lookup`
    resolves; otherwise a warning says it was not checked), or refused with a `Code` and a `Reason` (a post-allocation failure retains its occupied record): `NoWorld`, `NotReady` (game data or the world's BuffRegistry not loaded yet), `CapacityExceeded`,
    `IdCollision` (the GUID's id is 0, a game buff's or another clone's), `NameTaken`, `UnknownBase`, `OwnerInactive`.
    `AllowNextStart`: the same when it can register now; when only the moment is wrong it writes
    `kiln/data/gamedata/pending/<mod>/<guid>.json` and answers `AcceptedNextStart` (no room taken; the definition is not
    registered in this process); the next start waits for the reliable loaded-mod list, admits only loaded owners,
    the world's load registers it ("... at this start: Registered") and the file goes. A known refusal (full, a taken
    id or name) is never stored. A failure after the record was taken answers `Retained` with `SlotsConsumed` 1. The
    same definition again answers the same, `SlotsConsumed` 1 once, and posts nothing; a change posts
    `DefinitionRegistrationChangedEvent` at the next step. A malformed definition (also one with `"placeholder"`)
    throws `ArgumentException` before anything changes.
  - `Content.Buffs.GetRegistration(id)` (any thread): what became of a definition since, by its `RegistrationId`
    (UUIDv5 of the mod, "buff", the GUID and the SHA-256 of the definition's text with sorted keys): `Registered`,
    `Superseded` (a later definition of the GUID), `Retained` / `OwnerInactive` (the mod unloaded: its record stays,
    reserved, until a loaded mod defines the GUID again), `NotFound` for an id this process does not know (receipts
    live as long as the process; the ones stored for the next start come back with their file).
  - Stored definitions are handed to the loaded mod's owner. Inactive-mod and refused files stay on disk; delete unused files from the pending folder to reclaim its 4,096-file / 256 MiB allowance. Writes are flushed before acknowledgement. Startup settlement is available through its receipt; it does not currently post a managed definition event.
- **Referencing them**:
  - an item's perk slot: code `Content.ItemData.Get(item).Set("perkReferences[2]", "Kiln_Sample_FrostbiteEdge")`
    (`perkIds[2]` follows: FNV-1a of the GUID); new items: kitbash `"perks": [null, null, "<perk clone GUID>"]`
    (kiln.content). A data-pack rule on a **game** item's perk slot needs the references opt-in (`"@refs": true`), as
    every reference of a game item. New items are registered before the pack's clones: set their slots in `OnReady`
    (NewItems does);
  - buffs from configs: `impactValues.BuffType` of perks and items, `configValues.<id>` of skill nodes,
    `ImpactConfiguration.configValues.BuffType` of templates, `ApplyBuffEvent.buffTypeOverride` of sequence events,
    `onTimeout.followUp` of buffs. A reference takes a clone's name or GUID, or a game buff's GUID (also its `buff_<id>`
    name when some game data references it: Kiln learns the GUIDs of the game's buffs from their references). Where an
    alias names several config ids (`BuffType` on a skill node that has none of them), use the `0x` id
    (`configValues.0x5adb2644`);
  - abilities: `Abilities.ApplyBuff(target, Content.Buffs.Get("Kiln_Sample_Frostbite")!.Guid)` (kiln.abilities' run of
    the game's applyBuff), or a `BuffType` config of `Abilities.RunImpact`.
- **Lifecycle** as for templates: registered at world load (before the save is read), stays registered until the
  process ends, a pack definition that goes away is `orphaned`. Up to 0.2.0-dev.33.38, character saves skipped buff
  clones because capture looked IDs up in the game's original table. With 33.39 a saved effect should return in
  its current slot group if there is room. Turning off `isSaved` affects the next save. It does not erase an
  earlier record on load.
  - A game without the ID should skip that record and keep reading. An older Kiln that knows the ID can restore
    the effect, but 33.38 leaves clones out on the next save.
  - A missing buff's placeholder keeps its ID and base icon in the registry. Kiln hides the effect and its timer,
    clears the tag and save flags and sets it to end on death. `Kiln.Abilities` requests removal on join, even for
    a permanent effect. This cleanup needs 33.39 and has not yet been seen in a real game.
  - Since 0.2.0-dev.33.42, a refused buff previously eligible for saving should survive join while its placeholder
    is in the capture table. If the mod stops defining the buff, the usual removal on join applies. This has
    not yet been seen in a real game.
- **Placeholders** (like kiln.content's missing items): every perk and buff clone the server world registered is
  recorded in the world's WorldData (Kiln's bundle `kiln.gamedata`, key `missing-gamedata`, written with every world
  save). At world load (before mods' `OnReady` and the save), a recorded clone that no loaded mod defines gets a
  placeholder: same GUID and id, the recorded base made inert (no program, no configs, no tooltip values, no VFX, no
  follow-up), named `[Missing: <mod>:<name>]`; all of a world's placeholders are defined as one batch (one buff header
  for them; since 0.2.0-dev.29), and each holds a record of the buff room, counted as reserved until its mod takes it back. kiln.log "missing gamedata: 2 perk / buff clone(s) of mods that are not
  loaded are kept as placeholders (saved references stay): buffs gamedata-clones:Kiln_Test_Frostbite (0x9887fff3), …".
  When the mod comes back its definition takes the GUID over ("… is back (pack gamedata-clones): it takes its GUID …
  back from the placeholder"; at the next start no placeholder is made).
  **Refused perks and buffs** (since 0.2.0-dev.33.42, not yet seen in a real game). If the world refuses a
  definition, for example because its base is unknown, Kiln tries the last base that worked in this world.
  The log names up to 12 refusals and their reasons in one warning per start. Only a registered placeholder
  counts. A missing base or a full registry can leave an effect without one.
  A previously saved buff should run down unseen and keep its slot group and death rule. Older world records
  lack the effective settings from later edits, so Kiln uses the recorded definition and base where possible.
  `Content.GameDataDefinitions()` lists the placeholder. `Content.Buffs.Define(clone, options)` still reports
  the refusal. Repairing the definition with the same base and name lets it reclaim the GUID in the session.
  A change of base or name needs a restart. When another mod owns the name, the placeholder uses its GUID as
  its name. A per-copy perk override stored by name still refers to whoever owns that name.
  **The rule** (0.2.0-dev.33): a placeholder stays as long as the world's record has the clone. What can still name a
  clone is a loaded mod's item type and a per-copy perk override (`Items.SetPerk`, kept by name in the copy's data), and a
  copy that an offline player carries is in that player's character, which the server does not hold and cannot list; so
  the server cannot prove a clone is no longer used, and dropping it would turn those references into unknown ids (the
  game saves no perk id itself: a saved item holds only how many perks it has and how many are unlocked, and a perk
  the registry lacks does nothing on the server). Freeing placeholders (on demand, or when nothing names them) is not
  done: `docs/re/gamedata.md` "Perk room" has the evidence and the design. What a placeholder costs:
  a perk placeholder takes no room from mods where Kiln can grow the perk list (capability row `gamedata.perk_room`; on a
  build where it cannot, it holds a slot of the game's own room), a buff placeholder holds a record of the buff room.
  kiln.log at world load says how many are kept and why: "67 perk / buff clone(s) of mods that are not loaded are kept
  as placeholders (67 perk(s), 0 buff(s)): items, characters and the world may still name them …".
- **Placed things** (since 0.2.0-dev.33.23): the same record also has every template of a mod that was in the game at the
  world's last save (`Placed`, with the save's revision `PlacedAt`), except those the game never saves (projectiles, effects,
  what expires by itself). Placed entities name their template by GUID, and the game drops an entity whose template it does
  not have as it loads the world. When the world is loaded and a recorded template is missing (its mod is gone or failed, its
  definition was refused, an update changed its GUID), Kiln copies the world before its next save. A record without
  `PlacedAt` comes from an older Kiln: that world is copied once, whatever is missing
  ([client.md](../client.md#a-world-that-misses-a-mod-is-copied-first-020-dev3323)). For a mod author: keep the GUID of a block
  from version to version. A changed GUID is a missing block to every world that has the old one.
  Each recorded template also notes what a stand-in for it would be made from: the game template its chain of bases starts
  from (`Root`), its components (`Components`) and the slots of a new inventory of it (`Slots`). A Kiln without them reads the
  record as before. Since 1.0 `CanStandIn` says whether a stand-in could be made of it: the crash guard
  ([lifecycle.md](../modding/lifecycle.md)) does not skip a mod with a recorded thing that has none.
- **Stand-ins for placed things** (since 1.0). kiln.saves raises `LOADING` from the game's load step, before the game makes
  its first placed thing; Kiln.Content then reads the save's own records from its files (the world's store is not opened) and,
  for every recorded template that nothing defines, defines a clone of `Root` under the recorded GUID and name with exactly
  `Components` (`"placeholder": {"mod", "components"}`: kiln.gamedata adds and removes the difference) and `Slots` slots.
  - **On a dedicated server** the save is known in its first steps, before the registries are ready, and the placed things
    are read some 250 steps in. There the stand-ins are made in the first step after the mods' `OnReady` handlers. What a
    loaded mod had in the world and has not defined by then gets 100 more steps before it gets a stand-in.
  - **Families:** Container, Prop, Sign, Switch, Teleporter. Not Factory, Plant or Water, nothing with a component that goes
    on by itself (`FactoryStation`, `Growth`, `Upgrade`, `Fuel`, `FuelSetup`, `InteractionLootRefill`, a spawner, a trap or a
    water dispenser among them), no pets or villagers.
  - **Room:** containers first; the last 64 places of the world's template table are left to mods that are loaded.
  - **No stand-in** (and the copy and message of 0.2.0-dev.33.23) when the record does not say what it was built of, the game
    has no such base or component, the game takes no definition, or the load step does not reach Kiln in time.
  - A definition with state `error` counts as missing. A mod that defines the template while the game runs keeps the
    stand-in until the next start (the define answers ok, state `placeholder`, with a warning).
  - **A mod that defines its templates only after the game has read the world** (a `WorldLoadedEvent` handler, a timer): the
    save's record notes it (`Late`), and while that mod is loaded such a template gets no stand-in, which would keep the mod's
    own out for the whole run. Its placed things are lost at each load and the world is copied, as before 1.0: define
    templates in `OnLoad`. A record from before 1.0 does not have the note, so the first start on 1.0 makes the stand-in once.
  - A component the base does not have starts as zeros; `ScaleComponent` gets a scale of 1 and `VfxComponent` a plain rotation.
  - The stand-in's record stays in the save's record, so the next start makes it again. Clients get it through the content
    sync like any definition.
  - The record notes that a save held it as a stand-in (`StoodIn`). A load that finds only such things, and nothing lost,
    asks for no new world copy: one made every start would in time prune a copy that holds a later loss. A copy that failed
    is asked for again.
- **Clients**: the content sync sends the definitions as the sections' `"add"` lists (texts included) and Kiln clients
  register them in their own world before the values; item references kiln.gamedata changed (perk slots) travel in
  an `"itemdata"` section (kiln.gamedata's item paths: the slot's id goes with it). A clone of this game's own mod is
  kept (state `local`). Declare `"clients": "kiln"` (servers then refuse vanilla clients unless `modSync` is `off`): a vanilla client
  knows neither the ids nor the texts.

### `itemdata` (pack section)
`"itemdata": { "<item>": { "<path>": value } }`: items through kiln.gamedata's paths (references, configs, lists),
the paths `Content.ItemData` takes; for a game item's references `"@refs": true` in the rule. The content sync uses it
for item references changed through kiln.gamedata; mods normally use `items`.

## C#
```csharp
using Kiln;

Content.OnReady(_ =>
{
    // items: config values (tooltips follow)
    Content.Items.Get("Ammo_T1_Spell_Fire_Ball_lvl10")!.Config("ManaCost").Set(30);
    // templates
    var expl = Content.Templates.Get("Explosion_Player_Spell_Fireball_1")!;
    expl.Set("ColliderResourceComponent.colliders[0].dataArray[0].shape.radius", 3.9);
    expl.Config("PushBackStrength").Set("Big");                 // added: the template had none
    // sequences
    var cast = Content.Sequences.Get("Attack_Player_Staff_FixedAnim_Fireball_fast")!;
    cast.Event("SpawnEntityEvent").Time = TimeSpan.FromSeconds(0.45);
    // arsenals, skills, buffs, perks
    Content.Arsenals.Get("template:Enemy_Vukah_Melee")!.SetJson("attacks[*].description.maxRange", "{\"mul\": 1.2}");
    Content.Skills.Get("item:Ability_DoubleJump")!.Set("costs", 1);
    foreach (var f in expl.Fields("ImpactConfiguration")) Log.Info($"{f.Path} = {f.Value}");
});
```
- Registries `Content.Templates`, `Arsenals`, `Sequences`, `Buffs`, `Perks`, `Skills`, `ItemData` (`GameDataRegistry`:
  `Count`, `this[i]`, `Get(key | id | Guid)`, `IsClone(Guid)`, `Dump(key?, path?)`, `Define(JsonObject | GameDataClone)`
  (templates, sequences, perks, buffs: the `"add"` entry from code; tick thread), `Definitions()`);
  `Content.GameData(section)`, `Content.GameDataDefinitions()` (`GameDataDefinition`: `Section`, `Guid`, `Id`, `Name`,
  `Base`, `State`, `Owner`, `Mod`, `IsPlaceholder`, `Error`, `Warnings`, `DefinitionJson`).
  ```csharp
  var frost = Content.Buffs.Define(new GameDataClone { Guid = myGuid, Name = "MyMod_Frost", Base = "0x5f425faf",
      DisplayName = "Frost", Texts = { ["de"] = new("Frost", "Kälte") },
      Fields = { ["defaultLifeTime"] = JsonValue.Create(6) } });
  ```
  On `GameDataClone`, template clones can also specify `RemoveComponents`, `AddComponents`, `CopyComponents`
  (`Dictionary<string, string>`), `GrowArrays` (`Dictionary<string, GameDataArrayGrow>`, taking an `int` or
  `new GameDataArrayGrow(count, "BoxColliderData")`) and, since 0.2.0-dev.33.28, `StartsOnGround` (`"startsOnGround"`, experimental: `KILNX038`).
- `GameDataEntry`: `Id`, `Name`, `Guid`, `Modified`, `IsClone`, `Address`; `Get(path)` / `Original(path)` →
  `ContentValue`; `GetNumber`; `GetJson(path)` (any node: `{path, type, value, original, writable, address}`, an array
  for `[*]`, `{"absent": true}` for a config not there yet; a config named by its alias or id reads as its value, with
  `config: true` and `configType`, the config's own type: since 0.2.0-dev.32); `Set(path, double | long | int | bool | TimeSpan | string |
  Guid)`; `SetJson(path, json)` (any pack value; returns the leaves changed); `Reset(path)`; `Fields(prefix?, limit?)`;
  `Config(alias)` (`GameDataConfig`: `Exists`, `Get`, `Original`, `Set`, `Reset`); `Event(type, k)` (`GameDataEvent`:
  `Time`, `Duration`, `Get`, `SetJson`).
- `item.Config(alias)` / `item.Data()` on kiln.content's item entries.
- Typed paths: every call above that takes a path also takes a field from the generated `GameFields`
  (`entry.Set(GameFields.Templates.LifeTime.LifeTime, TimeSpan.FromSeconds(5))`, modding/typed-fields.md). String paths are checked at
  compile time against the local catalog (modding/analyzers.md, KILN194).
- `Content.GameDataStatus()` (JSON), `Content.ConfigVocabulary()` (JSON), `Content.GameDataAvailable`.
- Rules as in kiln.content: tick thread only; changes belong to the calling mod and come off in its `Retiring`; a bad
  path or value throws `ArgumentException` / `KeyNotFoundException`.

### Pack sections of other services
```csharp
Content.RegisterSection("creatures",
    call => Creatures.ApplyJson(call.Json, call.Owner, call.Source),   // -> ContentSectionResult(applied, errors, warnings)
    (owner, source) => Creatures.RevertJson(owner, source));
```
- `apply` gets every pack document's (and `Content.Apply` call's) value of that top-level key: `ContentSectionCall
  (Section, Json, Owner, Source, Generation, Reload)`. Owners: `pack:<mod>` (data packs), `mod:<mod>` (code), `sync`
  (the content sync's layer on a client).
- `revert(owner, source)`: a pack file is no longer applied at a re-application; `revert(owner, null)`: the owner went
  away (mod unload, `Content.Revert`); `revert("", null)`: the world resets.
- Both run on the tick thread, inside kiln.content's application (under its store lock: see
  [field edits](#field-edits-and-data-rules-on-one-resource)), in pack order. Sections that arrive before their
  service registers are kept and applied at registration (managed services load after the world's packs); for
  known sections (`creatures` → Kiln.Creatures, `abilities` → Kiln.Abilities, `structures` → Kiln.Build since
  0.2.0-dev.32.16) Kiln.Content starts that service's
  module itself when a data-only mod uses the section. Handler exceptions become pack errors. C:
  `register_section(owner, name, apply, revert, user)`; `status()` lists `waiting` sections.

## C (native plugins and services)
```c
const KilnGamedataApi* g = api->service((KilnStr){"kiln.gamedata", 13}, 1);   /* in on_ready */
KilnGdEntry e = { sizeof e };
if (g->find(KILN_GD_TEMPLATES, (KilnStr){"Enemy_Vukah_Melee", 17}, &e) == KILN_OK) {
    const char* v = "{\"mul\": 1.5}";
    g->set_json(owner, KILN_GD_TEMPLATES, e.id, (KilnStr){"Enemy01BehaviorState.combatCommitmentSetup.view.range", 53},
                (KilnStr){v, strlen(v)}, NULL, 0, NULL);
}
```
`status`, `count` / `entry_at` / `find`, `get` / `get_json`, `set` / `set_json` / `reset`, `fields`, `dump`, `configs`,
`register_section` / `unregister_section`, `define` / `definitions`. Every function: the header. `define` takes
`KILN_GD_PERKS` and `KILN_GD_BUFFS` too (the same JSON as an `"add"` entry); `definitions` lists `{section, guid, id,
name, base, owner, mod, source, state, placeholder, worlds, version, definition, texts?, error?, warnings?}`; `status`
has `clones`: `{buffCopy: {active, gameBuffs, clones, room, worlds, syncs, wordsFollowed}, perkMaps, texts,
gameBuffLookup}`.

## Content sync
kiln.content's `export_changes` with `KILN_CONTENT_EXPORT_GAMEDATA` (ContentSync passes it) adds the gamedata
sections: every changed leaf as `"<section>": {"<guid or 0x id>": {"@name": ..., "<path>": value}}`, item config
paths under `items`, added configs as their paths, and the clone definitions as each section's `"add"` list (first, so
the client registers clones before their values). The client applies the document through the same pack code
(`"sync"` owner); `matchServer`'s resets (`{"mul": 1}`) work on every path, added configs included. Lab:
`ContentSync.CheckRoundTrip()` "ok: 27 change(s) exported, 28 re-applied unchanged, 27 put back for a vanilla server".

## For Kiln.Admin
| op | Kiln |
|---|---|
| `gamedata_status {}` | `Content.GameDataStatus()` |
| `template_get {entry, path?}` → `{path, type, value, original, writable}` (no path: the whole template) | `Content.Templates.Get(entry)?.GetJson(path ?? "")` |
| `template_set {entry, path, value}` (value: any pack JSON) | `entry.SetJson(path, value)` (Kiln.Admin's layer; reverted with it) |
| `template_reset {entry, path}` | `entry.Reset(path)` |
| `template_fields {entry, prefix?}` | `entry.Fields(prefix)` |
| `arsenal_get / arsenal_set / arsenal_reset {entry, path, value?}` | `Content.Arsenals` (entry: GUID or `template:<name>`) |
| `sequence_get / sequence_set / sequence_reset {entry, path, value?}` | `Content.Sequences` (entry: sub-sequence name or GUID) |
| `gamedata_get / gamedata_set / gamedata_reset {section, entry, path, value?}` (buffs, perks, skills, items) | `Content.GameData(section)` |
| `gamedata_dump {section, entry?}` | `Content.GameData(section).Dump(entry)` |
| `gamedata_configs {}` | `Content.ConfigVocabulary()` |
| `gamedata_definitions {}` | kiln.gamedata `definitions()` (clones and their state) |

## Test (lab, no player)
```sh
export KILN_OUT=<build dir>
dotnet build mods/tests/gamedata-test/GamedataTest.csproj -c Release -o $KILN_OUT/mods/gamedata-test --artifacts-path $KILN_OUT/dotnet
dotnet build mods/tests/gamedata-test/Observer/GamedataObserver.csproj -c Release -o $KILN_OUT/mods/gamedata-observer --artifacts-path $KILN_OUT/dotnet
tools/lab/lab.sh new gamedata 26100 --save <savegame dir>
tools/deploy-server.sh ~/srv/enshrouded/labs/gamedata --policy any --samples
tools/lab/lab.sh start gamedata     # fresh: 30 PASS (registries, the pack, tooltips, config add, event order, template and
                                    #   sequence clones, an item rebound to the cast clone, code layers, conflict, refusals,
                                    #   live data of a spawned Vukah / projectile / clone, sync round trip)
echo "reload gamedata-test" > ~/srv/enshrouded/labs/gamedata/kiln/control/r.cmd    # 4 PASS: code layers off, pack stayed
echo "unload gamedata-test" > …/u.cmd; echo "load gamedata-test" > …/l.cmd          # OBSERVE lines: everything back / again
tools/lab/lab.sh stop gamedata; tools/lab/lab.sh start gamedata                       # 3 PASS: pack at world load, code re-applied
```
Delete `kiln/data/gamedata-test/` for a fresh run. The samples conflict with the test's pack; run them apart
(`touch kiln/mods/gamedata-test/.disabled`).

Perk and buff clones: the mod `gamedata-clones` (`mods/tests/gamedata-test/
Clones/`, a data pack + one code reference) is part of the fresh phase (41 PASS in all): the clones by name, GUID and
id, their loca tags, the perk applying the buff clone, an item's perk slot with its id, a skill node's added BuffType
config, the definitions; live: `Abilities.ApplyBuff` of the buff clone on a spawned Vukah ("buff entity … with
BuffNetworkData buffTypeId 0x9887fff3, lifeTime 7 s (the clone's 7 s; the base's 5 s); the Vukah's BuffContainer
lists 0xc0c267ae, 0x9887fff3") and a game buff changed by code read through Kiln's copy ("0xc0c267ae defaultLifeTime
3 -> 9 s applied with lifeTime 9 s"). Then:
```sh
dotnet build mods/tests/gamedata-test/Clones/GamedataClones.csproj -c Release -o $KILN_OUT/mods/gamedata-clones --artifacts-path $KILN_OUT/dotnet
touch kiln/mods/gamedata-clones/.disabled; lab.sh stop; lab.sh start   # 6 PASS: placeholders from world load, inert, same ids
rm kiln/mods/gamedata-clones/.disabled; echo "load gamedata-clones" > kiln/control/l.cmd   # "... is back": the GUIDs taken over
echo "reload gamedata-test" > kiln/control/r.cmd                     # 41 PASS again (the clones restored in place)
```

## In a client (client 26404966)
- **Hosted** (main world, both samples on the client; they are `side: both`): kiln.log "gamedata ready (server world,
  through kiln.assets)", "pack spelltweaks …: 11 change(s), 0 error(s)", "template Kiln_Elite_Vukah … registered in
  the server world: … 12270 of 13000" and a second registration in the hosted client world. The Fireball I tooltip
  showed **30 Mana Cost** (vanilla 53).
- **Joined the dedicated lab** (samples on the server only): "Alder: content state ae272dc5 applied: 27 change(s)"; the
  Fireball I tooltip showed **30** from the sync alone.
- Not verified (synthetic mouse input does not fire the staff in gameplay; spawned creatures, the vanilla Vukah too, did
  not show inside that base): the mana bar per cast, the 0.45 s release, the 3.9 m explosion, the double jump's 5
  stamina, the Elite Vukah's look. `/elitevukah [ally|clear] [dx dz] [template:<name>]` also works from the console
  folder (`kiln/control/console/<x>.cmd`), for offline worlds without chat.

- With kiln.creatures: CreatureTweaks' `creatures` section applied with the clone as a variant's
  base ("pack creaturetweaks/content/creaturetweaks.json: 14 change(s), 0 error(s)"), the natural-spawn swap
  Vukah → Kiln_Elite_Vukah at chance 0.15, and `/creature spawn creaturetweaks_elite` gave "Kiln_Elite_Vukah (Enemy)
  variant creaturetweaks_elite: level 20/105, health 1031/1031, scale 1.4" with view range 36 from the clone's own
  template data.

## In a client (client 26430625, a hosted LOCAL world, NewItems + ModelSample)
- Both worlds of the hosting client: "the server world's BuffRegistry … reads Kiln's buff collection: 275 buffs (1
  clones)", "the client world's BuffRegistry …", the game's getBuffType of the clone in each world = the clone's
  record; "perk Kiln_Sample_FrostbiteEdge … registered in the client world's perk registry (366 perks)".
- Glacier's tooltip (crafting menu, Item info): level-4 enhancement **"+5% Frostbite Edge — Hits inflict Frostbite."**:
  the perk clone with its own texts (the value is the base perk's chance).
- `/frostbite` (console folder): the buff list showed **"Frostbite"** with its countdown and the base's poison VFX: the
  client resolved the clone id from the replicated buff and drew its own name.
- Not covered: German / French texts (needs a language switch).
- On a client joined to a dedicated server (a mod author's report, 2026-12-26: client 27410447, 0.2.0-dev.33.36): buff clones with
  their own values and icons work on enemies with their effects, timing and icons, and 48 creature template clones
  spawn and behave as edited, with their own stats, health bar and model scale.

## Client checklist (needs a joined player)
1. Fireball I with SpellTweaks on the server only: the mana bar drops 30 per cast; the vanilla client's tooltip says 53
   (does its prediction refuse a cast between 30 and 52 mana?); a Kiln client's tooltip says 30.
2. The cast releases the projectile at 0.45 s: on a Kiln client the VFX and sound come with it; on a vanilla client the
   VFX stay at 0.63 s.
3. The explosion damages and pushes an enemy at up to 3.9 m (the VFX stays vanilla size); push-back Big.
4. The double jump costs 5 stamina.
5. CreatureTweaks: Vukahs notice the player from about 27 m; `/elitevukah` spawns a Vukah 1.4x bigger at level 20 that
   notices from 36 m; a vanilla client is refused (clients: kiln), a Kiln client draws the clone.
6. A skill node cost changed on the server only: what the vanilla skill-tree UI allows.
7. NewItems (both sides): Glacier's third perk reads "Frostbite Edge" / "Hits inflict Frostbite." (German: "Frostbiss-
   Klinge"); `/frostbite` (console folder offline) shows the Frostbite debuff in the buff bar with its own name and 8 s. On a hit it needs three
   unlocked enhancements and has 5% (lab test mod: `/perkhit-arm` unlocks them on the server and sets 100%).
8. A joined Kiln client gets server-only perk / buff clones (`clients: kiln`) through the sync: names in tooltips and
   the buff bar; a vanilla client is refused.

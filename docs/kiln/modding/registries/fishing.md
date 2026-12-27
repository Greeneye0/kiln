# The `fishing` registry

<!-- Generated from schema/registry/fishing.json by tools/registrygen/registrygen.py. Do not edit. -->

Every fishing catch template, fishing spot template, and fishing spawn table in the game: bite waits, bite attempts, minigame fight difficulty, catch count factor, spot radius, spot-to-table assignment, and spawn table fish, shoe and trash entries. All fishing gameplay rolls and handouts run on the server; clients receive only replicated state and inventory results.

Schema version 1.0.0, stable (frozen by the API 1.0.0 contract: additive only). C# entry type `Kiln.Registry.FishingEntry`. What registries are, the stages, the conflict rules and how ids are made: [README](README.md).

Edits per call: 4,096. One `OnRegistry` callback (one phase of one entry point) or one `Registries.Change` takes at most this many edits of this registry; a call with more is refused whole, with the reason in kiln.log and registry.json, and nothing of it applies (the other calls do). The default for a registry whose schema declares none (4,096).

## Ids

- Game entries: `game:<the entry's stable name>`. Mod entries: `(none: edit existing catch templates, spots and spawn tables)`. All ids are lower case. The mod ids `game` and `kiln` are reserved: no mod's entries use them.
- Catch templates and fishing spot templates share the stable id of their template in lower case (for example game:fish_t1_common_01 or game:_fishinglocation_generic_default). Spawn tables are named game:table_<spot template name> from the fishing spot template that uses each table (for example game:table__fishinglocation_generic_default), or game:table_<first 8 hex digits of its GUID> when no spot references it. Clash suffixes (~<8 hex>) are pinned once assigned.
- Names: `DisplayName` (never empty; [display names](../display-names.md)) is a readable display name derived from the template or spawn table id.

## Fields

Applies: `now` = takes effect at the next use; `worldLoad` = takes effect when a world loads; `restart` = takes effect after a game restart. Ops: `number` = a value or the relative operations (mul, add, min, max, raiseOnly, lowerOnly); `set` = a value; `list` = clear, append, remove, replace; `indexed` = a list of fixed length, edited one element at a time (`xpPerLevel[2]`) with a value or a number operation. A field of a list's elements is named with [] in this table and with the element's index in an edit (`entries[3].chance`, or [*] for every element). Mapping: whether this Kiln maps the field onto the game; an unproven or unmapped field is refused per entry, with the reason, until a Kiln update maps it. Joined client: when a joined Kiln client consumes a server edit; see [README](README.md#what-a-joined-client-sees).

Groups of fields:

- `wait`: How long a catch waits before appearing and biting on each cast, in seconds. Applies to catch templates (read on every cast).
- `biteAttempts`: How many nibbles occur before the fish commits to biting. Applies to catch templates (read on every cast).
- `outbreak`: Duration range of each fish struggle outbreak during the minigame, in seconds. Applies to catch templates (read on every cast).

| Field | Type | Applies | Ops | Since | Mapping | Joined client | About |
|---|---|---|---|---|---|---|---|
| `kind` | enum (catch, spot, table) | now | read-only | 1.0.0 | mapped | serverOnly | What kind of fishing entry this is: a catch template (catch), a fishing spot template (spot), or a spawn table (table). |
| `isFish` | bool | now | read-only | 1.0.0 | mapped | serverOnly | True for fish catch templates, false for boot and treasure catch templates, and null on spots and spawn tables. |
| `wait.min` | time s 0..3600 | now | number | 1.0.0 | mapped | serverOnly | Minimum wait until the fish becomes visible on a cast, in seconds. |
| `wait.max` | time s 0..3600 | now | number | 1.0.0 | mapped | serverOnly | Maximum wait until the fish becomes visible on a cast, in seconds. |
| `biteAttempts.min` | int 0..255 | now | number | 1.0.0 | mapped | serverOnly | Minimum bite attempts before a hook. |
| `biteAttempts.max` | int 0..255 | now | number | 1.0.0 | mapped | serverOnly | Maximum bite attempts before a hook. |
| `fights` | int 0..255 | now | number | 1.0.0 | mapped | serverOnly | Number of fight rounds in the fishing minigame for this catch template (read on every cast). |
| `endurance` | float 0..10000 | now | number | 1.0.0 | mapped | serverOnly | Fish endurance in the minigame for this catch template (read on every cast). |
| `power` | float 0..10000 | now | number | 1.0.0 | mapped | serverOnly | Fish pulling power in the minigame for this catch template (read on every cast). |
| `speed` | float 0..10000 | now | number | 1.0.0 | mapped | serverOnly | Fish movement speed in the minigame for this catch template (read on every cast). |
| `outbreak.min` | time s 0..3600 | now | number | 1.0.0 | mapped | serverOnly | Minimum struggle outbreak duration, in seconds. |
| `outbreak.max` | time s 0..3600 | now | number | 1.0.0 | mapped | serverOnly | Maximum struggle outbreak duration, in seconds. |
| `qteWindow` | time s 0..3600 | now | number | 1.0.0 | mapped | serverOnly | Reaction window for the minigame quick-time prompt, in seconds (read on every cast). |
| `advancedMinigame` | bool | now | set | 1.0.0 | mapped | serverOnly | Whether this catch template uses the advanced fishing minigame (read on every cast). |
| `catchCountFactor` | float 0..3.4028234663852886e+38 | now | number | 1.0.0 | mapped | serverOnly | Multiplier on how many items the server hands out when a player catches this catch template (1 = game default, 3 = three per catch, 0 = none). Server-only; Kiln installs its handout hook lazily only when a value differs from 1 or a rule/event is active. Kiln sets no hard upper limit, but values above 100 log one warning per owner because large counts may fill inventories and roll back the handout. |
| `spotRadius` | float m 0..1000 | now | number | 1.0.0 | mapped | serverOnly | Horizontal radius of a fishing spot in metres (read when the float lands; null on catch templates and spawn tables). |
| `spawnTable` | ref fishing, optional | now | set | 1.0.0 | mapped | serverOnly | The fishing spawn table entry used by a fishing spot (read when the float lands; null on catch templates and spawn tables). |
| `fish` | list of entries, at most 512 | restart | list | 1.0.0 | mapped | serverOnly | Fish entries rolled by a spawn table (restart; supports adding, removing and replacing entries). Kiln keeps the written list sorted by item id so bait weight boosts match every entry. |
| `fish[].item` | ref items | restart | set | 1.0.0 | mapped | serverOnly | The fish item rolled by this entry. |
| `fish[].weight` | float 0..100000 | restart | number | 1.0.0 | mapped | serverOnly | Relative roll weight for this fish entry. |
| `fish[].timeOfDay` | enum (allDay, day, night) | restart | set | 1.0.0 | mapped | serverOnly | Time of day when this entry can roll (allDay, day or night). |
| `shoes` | list of entries, at most 512 | restart | list | 1.0.0 | mapped | serverOnly | Boot/shoe entries rolled by a spawn table (restart; supports adding, removing and replacing entries). |
| `shoes[].item` | ref items | restart | set | 1.0.0 | mapped | serverOnly | The boot/shoe item rolled by this entry. |
| `shoes[].chance` | float 0..100 | restart | number | 1.0.0 | mapped | serverOnly | Base roll percentage for this shoe entry. |
| `shoes[].timeOfDay` | enum (allDay, day, night) | restart | set | 1.0.0 | mapped | serverOnly | Time of day when this entry can roll (allDay, day or night). |
| `canSpawnTrash` | bool | restart | set | 1.0.0 | mapped | serverOnly | Whether this spawn table can roll trash/treasure catches (restart; null on catch and spot templates). |
| `trashChance` | float 0..100 | restart | number | 1.0.0 | mapped | serverOnly | Base percentage for rolling a trash/treasure catch on this spawn table (restart; null on catch and spot templates). |

## Traits

Selectors ask for these with `has` / `hasNot`.

| Trait | Means |
|---|---|
| `catch` | a catch template (kind catch: fish, boot or treasure minigame parameters and catchCountFactor) |
| `spot` | a fishing spot template (kind spot: spotRadius and spawnTable) |
| `table` | a fishing spawn table (kind table: fish, shoes, canSpawnTrash and trashChance) |
| `fish` | a fish catch template (kind catch with isFish true; excludes boots and treasure containers) |

## Entries

- Add (stage add, id `<your mod id>:<name>`): no. The catches, spots and spawn tables are the game's own; edit them.
- Remove: no. The game's spots name their spawn tables, and catch items name their catch templates.
- Raw game paths in edits (the Advanced tier): refused.

## Edit it from a data pack

The fishing fields are enabled on client 27410447 and server 27410843. Their effects still need a check in a game.
A mod can also change the catch size with [`Fishing.SetCatchRule`](../../services/fishing.md).

The `fishing` registry holds three kinds of entries. Select by trait, beside the id or pattern every `select` needs
(`{ "id": "*", "has": ["fish"] }`), so your edit reaches only the entries that have those fields:

- `"has": ["catch"]` — the 18 catch templates (16 fish templates plus the boot and treasure containers). Live fields
  (`applies: "now"`): `wait.min`, `wait.max`, `biteAttempts.min`, `biteAttempts.max`, `fights`, `endurance`, `power`, `speed`,
  `outbreak.min`, `outbreak.max`, `qteWindow`, `advancedMinigame`, and `catchCountFactor`.
- `"has": ["fish"]` — only the 16 fish catch templates (`isFish: true`), excluding boots and treasure containers.
- `"has": ["spot"]` — the 30 fishing spot templates (`spotRadius`, `spawnTable`, live).
- `"has": ["table"]` — the 30 fishing spawn tables (`fish`, `shoes`, `canSpawnTrash`, `trashChance`, `applies: "restart"`).
  Table lists support `append`, `remove`, `replace` and `clear` at `GameStart`; Kiln keeps `fish` sorted by item id so bait
  weight boosts continue to match every fish entry.

Fishing rod and bait item tuning lives on the [items](items.md) registry (`fishingRod.shoeWeightFactor`,
`fishingRod.trashWeightFactor`, and `fishingBait.boosts`).

## Edit it from C#

```csharp
using Kiln.Registry;

[RegistryEntryPoints(RegistryEntryPoint.GameStart | RegistryEntryPoint.WorldLoad)]
public sealed class EasierFishing : Mod
{
    public override void OnRegistry(RegistryContext context)
    {
        if (!Kiln.Registry.Registries.Available) return;      // kiln.registry: the host's registry transport
        var registry = Kiln.Registry.Registries.For(context);
        registry.Alter(stage =>
        {
            foreach (var entry in stage.Fishing.Select())
            {
                if (entry.IsFish)                             // the 16 fish; boots and treasure stay as they are
                {
                    entry.CatchCountFactor = 3;               // three fish per catch
                    entry.Wait.Min = entry.Wait.Min / 2;      // a bite comes sooner
                    entry.Wait.Max = entry.Wait.Max / 2;
                    entry.BiteAttempts.Max = 2;
                }
                if (entry.Kind == FishingEntryKind.Spot)
                    entry.SpotRadius = 8;
            }
        });
    }
}
```

For rules per player, or to change one catch as it happens, use [`Fishing`](../../services/fishing.md)
(`Fishing.SetCatchRule` and `FishCaughtEvent`).

## Views

`RegistryViews.Find("fishing")` lists every catch template, fishing spot template and spawn table with its stable Kiln id
and `kind`.

## Worked example

3 fish per catch (excluding boots and treasure), half the bite wait, and a wider fishing spot radius:

```json
{
  "format": 1,
  "registry": {
    "alter": [
      { "registry": "fishing", "select": { "id": "*", "has": ["fish"] }, "field": "catchCountFactor", "op": 3 },
      { "registry": "fishing", "select": { "id": "*", "has": ["catch"] }, "field": "wait.min", "op": { "mul": 0.5 } },
      { "registry": "fishing", "select": { "id": "*", "has": ["catch"] }, "field": "wait.max", "op": { "mul": 0.5 } },
      { "registry": "fishing", "select": { "id": "*", "has": ["spot"] }, "field": "spotRadius", "op": 8 }
    ]
  }
}
```

To add a fish to the default spawn table at `GameStart`:

```json
{
  "format": 1,
  "registry": {
    "alter": [
      {
        "registry": "fishing",
        "select": "game:table__fishinglocation_generic_default",
        "field": "fish",
        "list": {
          "append": [
            { "item": "game:food_t6_raw_fish_fishfilet", "weight": 25, "timeOfDay": "allDay" }
          ]
        }
      }
    ]
  }
}
```

## In multiplayer

Every fishing roll, bite wait, minigame stat and catch handout runs on the authoritative server (`joinedClient: "serverOnly"`).
A data pack with only `fishing` edits needs no client mod (`"clients": "none"`), and 33.x or unmodified game clients work
against a 1.0 server with fishing edits without any wire-format change.

## Known limits

- Spawn table edits (`fish`, `shoes`, `canSpawnTrash`, `trashChance`) apply at `GameStart` (`applies: "restart"`). Live
  catch-template and spot edits apply on the next cast.
- `catchCountFactor` above 100 logs one warning per owner and runs as asked. A catch that does not fit the player's inventory is
  taken back whole by the game's code; not tried in a running game.
- Adding brand-new fishing spot templates or spawn tables is not supported through `entry: "add"` yet.
- Not yet tried in a running game: bite timing, what a changed spawn table rolls, and more fish per catch through
  `catchCountFactor`. The fields stay off until that is done.

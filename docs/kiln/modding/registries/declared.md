<!-- SPDX-License-Identifier: MIT -->
# Declared registries: a registry of your own (since 0.2.0-dev.32)

A mod can declare a registry of its own, and Kiln declares its own data the same way. A declared registry has the tools of
the game's registries: Kiln ids, fields with types, ranges and ops, layers in load order, `exclusive` and `yield`, Conflicts
in `kiln/state/registry.json`, data packs' `"registry"` sections and C# `OnRegistry`. Nothing changes for a mod that
declares none.

## Declaring one

Put a file `registries/<name>.json` in your mod folder (Kiln.Sdk copies the folder with the mod). Its format is a registry
schema (`schema/registry-declared.schema.json`): registrySchema 1, the same field kinds as `schema/registry/*.json`
(`int`, `float`, `bool`, `enum`, `flags`, `ref`, `time`, `struct`, `list`), plus:

| Member | Meaning |
|---|---|
| `registry` | `"<your mod id>:<name>"`; `<name>` is the file's name, lower camel case |
| `declaredBy` | your mod id |
| `backend` | `kiln` (default): Kiln holds the values, no game memory. `binder`: your code gives the entries' values (`Registries.SetDeclaredEntries`, native `kiln.registry.declared` `entries`) and takes the resolved ones back |
| `entries` | the registry's own entries: `"<kiln id>": {"<field>": value, "<struct>": {"<leaf>": value}, "_traits": [...]}` |
| `applies` | the default `applies` of every field without its own |
| a field's `default` | the value of an entry that gives none (an entry another mod adds, a binder's entry without it) |
| `entry` | `{"add": true, "remove": false}` by default: other mods may add entries under their own ids, nobody removes one |
| a field's `joinedClient` | when a joined Kiln client consumes an edit (`now`, `worldLoad`, `restart`, `serverOnly`, `localOnly`); left out it counts as `serverOnly` (kiln lint's KL213 says so in its advice). Kiln's own schemas give it on every field |

`raw` is always refused (a declared registry has no game paths). Kiln names only: no game type names or offsets in docs.
In C#, `Registries.Declare(schemaJson)` in `OnLoad` declares the same way (before the stage). Kiln checks a declaration when
kiln.content starts, as registrygen checks a schema; a refused one is named in kiln.log with every reason.

```json
{
  "registrySchema": 1, "registry": "workshop-sample:workshops", "declaredBy": "workshop-sample", "version": "0.1.0",
  "doc": "The sample's workshops.", "applies": "now",
  "fields": {
    "speed": {"type": "float", "min": 0.1, "max": 100, "ops": "number", "default": 1},
    "slots": {"type": "int", "min": 1, "max": 16, "ops": "number", "default": 2}
  },
  "entries": {"workshop-sample:sawmill": {"speed": 1.5}, "workshop-sample:anvil": {"speed": 0.8, "slots": 1}}
}
```

The sample is `mods/samples/WorkshopRegistry`; `mods/tests/declared-edit-test` edits it.

## Editing one (any mod)

Exactly as a game registry: name it in a data pack's `"registry"` section, or reach it in `OnRegistry` at GameStart with
`stage.Entries("<mod>:<name>")` (`RegistryEntry` by Kiln path, the same typed checks).

```json
{"registry": {"alter": [{"registry": "workshop-sample:workshops", "select": {"id": "workshop-sample:sawmill"}, "field": "speed", "op": {"mul": 2}}]}}
```

Relative edits stack in load order, a later absolute edit wins and is reported, `exclusive` refuses a later edit of the same
field, and registry.json's field rows and conflict lines name every writer. After the stage, a live change of a declared
registry goes through `Registries.ChangeDeclared` (it stays your layer until `RevertDeclared` or your mod's unload);
`Registries.Change` and the later entry points of `OnRegistry` refuse declared registries, and so does kiln.registry.live
(its refusal names kiln.registry.declared `change`). `RevertDeclared` takes back only your own change.

### Naming an integer edit

Use `Registries.SetDeclaredNumber` when another mod needs to check that **your particular edit** took effect.
This is a Registry operation. The contributor can be an ordinary C# mod.
The [Rates example](../../../../mods/samples/Community/Rates/RatesMod.cs) submits the following price during
an independent server tick, after the schema has been declared.

```csharp
var price = new DeclaredNumberField("market:prices", "market:torch", "price",
    "0.3.2", 1, 1000, 100, AllowRelativeChanges: true, RegistryApplies.Now);
var change = Registries.SetDeclaredNumber("starter", price, 120);
```

Import `Kiln` and `Kiln.Registry`. Match the declared type, compatible version, range, default, allowed operations
and application time. Choose a lower camel case key unique to this mod. Inspect `change.Accepted`, `change.Refused`
and `change.Handle`. Keep that handle if you need to revert the edit before reusing the key.
Acceptance records a submitted change. Another writer can still supersede it. A [data-backed library
query](../community-libraries.md) can require the named change at the current applied revision.
Do not submit from a query or an observation callback.

## Reading one

`Registries.Declared("<mod>:<name>")` gives a snapshot of the resolved values (`Get<T>(id, field)`), `WatchDeclared` calls
your handler on your mod's tick at the stage's end and whenever the values change. Kiln.Sdk generates a typed form from your
`registries/*.json`: a class `<TypeName>Registry` (its `Current` holds the resolved values; an entry by id has one property per field, `cost.fuel` is `CostFuel`; namespace `<RootNamespace>.Registries`; warning KILN040 names a
file it has no typed form for). Native: `kiln.registry.declared` `resolved_json`, `read`, `subscribe`; kiln.registry's `read`
and `select` take a declared registry's name too.

## Kiln's own declared registries

| Registry | What | Edit |
|---|---|---|
| `kiln:rarityRolls` | the rarity roll blocks' rules (`<mod>:<rule>`): which creations roll and the five weights | `sources`, `weights.*` |
| `kiln:lootTables` | the loot table blocks (`<mod>:<table>`): rolls, pick, each stack's counts, chance and weight | `rolls`, `pick`, `entries[i].*` |
| `kiln:stationMenus` | mods' own workshops' crafting-menu layouts (`<mod>:<key>`): a recipe's tab and set, a tab's icon | `placement[i].tab/set`, `tabs[i].icon` |
| `kiln:playerRules` | the named rule sets (`server:<file>`, `<mod>:<preset>`). Kiln's Creative preset is `server:creative`: Kiln writes it as `rules/creative.json` at start, so a data pack edits it there; `kiln:creative` names no preset | the one-value rules except `skillCost`; the struct rules (`glideBoost`, `glideSteer`, `water`) stay the preset's |
| `kiln:modValues` | the mod values mods define (`<owner>:<id>`) | read-only: a definition is its mod's contract with saved values |
| `kiln:gemSockets` | gem sockets on gear besides weapons (one entry, `kiln:sockets`): per kind (`rings`, `armour`, `shields`, `otherGear`) whether it may hold a gem and the chance a new item rolls an empty socket; the defaults allow nothing and roll nothing (since 0.2.0-dev.32, G11b) | `<kind>.allowed`, `<kind>.rollChance` |
| `kiln:movementProfiles` | default scripted flight limits (`kiln:hover`, `kiln:momentum`) sampled once per new flight lease transition | `accelerationMultiplier`, plus `deceleration` and `turnRate` for momentum |
| `kiln:itemCosts` | what each registered pet definition's revive charges (`<mod>:<pet>.revive`): its item (`game:<name>`, a mod's `<mod>:<name>`) and count; a definition whose revive is off has none, a cost whose item is not readable yet comes once it is | read-only: a definition is its mod's choice |
| `kiln:toolFamilies` | every building tool family kiln.tools accepted (`kiln:tool_<tool item id, 8 hex digits>`): its tool and pool items' 32-bit ids, how many materials the pool holds, what its two actions do | read-only: a family is its mod's definition |
| `kiln:clearance` | where a server world runs, the measured path clearance each registered pet definition's pets walk with (measured on the row's game build, which need not be the running one; Kiln.Pets' choice: the server's file, then the defining mod's, then Kiln's shipped profiles; a creature's profile before a body's; the body still as measured): a creature profile by `<creature id>[.s<scale x 100>]`, a body profile by `kiln:body_<16 hex digits of the SHA-256 of its scale and measured body>`, with the scale, the game build, both spaces, whether it is a body profile and its source (`server`, `mod`, `kiln`); a pet with no measured profile has none | read-only: a profile is a calibration's result |

Their schemas are `schema/registry/kiln/*.json`. Kiln's services are their binders: a block's or a layout's own values are the
base, every mod's edits compose on top, and the service takes the result (kiln.log names what it changed: "rarity rolls:
kiln:rarityRolls gives ...", "blocks: kiln:lootTables gives ...", "registry: kiln:stationMenus moves layout ...").
Kiln.Blocks updates `kiln:toolFamilies` when kiln.tools accepts a family or the mod's blocks reset. If the declared
registry is unavailable, the next blocks data pass retries the latest snapshot without defining or removing tools again.
Read the numeric tool, pool and build fields with `Get<long>` to keep all 32 bits.

Kiln.Pets updates `kiln:itemCosts` and `kiln:clearance` on the next pets tick after registration, replacement or removal.
It checks again every 10 s for changed files, item names, bodies or build information. A pending item waits for a readable
items registry id. Game items use the running build's registry id table where available, preserving ids across renames.
The snapshots keep the complete definition and creature ids, including `~` before `.revive` or the scale.
Read these keys as strings from `Ids`. Clearance leaves when the server world stops. If definitions share a clearance key,
the server's profile wins, followed by a mod's, then Kiln's. For equal priority, the first definition by ordinal id supplies
the row. Each pet still uses the calibration selected for its own definition.

## Limits

Hard caps (refused): 65,536 entries per declared registry, 64 files per mod folder, 1 MiB per declaration, 16 MiB per
entries document, 32 levels of nesting, and 64 MiB of live IR across all mods. Kiln holds at most 1,048,576 values of
one declared registry (every entry's fields with their defaults, a list's elements one each): a declaration's or a
binder's entries past that are refused, and entries other mods add past it are left out (kiln.log and registry.json's
declared rows say how many). Single list values, single list operations and `fixedLength` stay capped at 4,096 in the IR.

Tested soft bounds (warned, not refused): doc/unit/since texts above 4,096 UTF-8 bytes, more than 512 fields per
declared registry, `maxItems` above 4,096 (composed lists grow via appends up to `maxItems`), more than 256 declared
registries per process (warns once per mod; `state/registry.json` lists at most 2,000 declared rows), and more than 256
live changes held by one owner (warns once per owner, bounded by the 64 MiB total live IR cap). See
[Known to work, and above it](../limits.md#known-to-work-and-above-it).

A declaration whose ref names a registry nobody declares is left out of the stage, and kiln.log says so. A changed
declaration takes effect at the next start. A binder's entries given
after the stage recompose the registry with the stage's edits and the live changes; an edit refused at the stage because
the binder's entry was not there yet applies once the entry comes, and registry.json then shows it applied (its field
row and writer; the stage's refusal of it goes).

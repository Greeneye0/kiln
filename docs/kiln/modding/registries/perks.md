# The `perks` registry

<!-- Generated from schema/registry/perks.json by tools/registrygen/registrygen.py. Do not edit. -->

The game's perks: what a perk on an item grants. Its value (the number its tooltip shows), the armour and the damage bonus of the simple perks.

Schema version 1.0.0, stable (frozen by the API 1.0.0 contract: additive only). C# entry type `Kiln.Registry.PerkEntry`. What registries are, the stages, the conflict rules and how ids are made: [README](README.md).

Edits per call: 4,096. One `OnRegistry` callback (one phase of one entry point) or one `Registries.Change` takes at most this many edits of this registry; a call with more is refused whole, with the reason in kiln.log and registry.json, and nothing of it applies (the other calls do). The default for a registry whose schema declares none (4,096).

## Ids

- Game entries: `game:<stable name>`. Mod entries: `<mod id>:<name>`. All ids are lower case. The mod ids `game` and `kiln` are reserved: no mod's entries use them.
- The stable name starts as the perk's debug name in lower case (Perk_Damage_Ice is game:perk_damage_ice), the same ids items.perks holds. A perk without a debug name is game:perk_<first 8 hex digits of its GUID>. When two perks would get the same name, the one that held it first keeps it and the other is game:<name>~<first 8 hex digits of its GUID>.
- Names: `DisplayName` (never empty; [display names](../display-names.md)) is the game's text of the perk's name, else the name the mod that added a perk clone gives it, else one made from its debug name. Kiln reads kiln.gamedata's perk list on the game's thread when a name is first asked for: until then, and for an id the list does not have, the name is made from the id.

## Fields

Applies: `now` = takes effect at the next use; `worldLoad` = takes effect when a world loads; `restart` = takes effect after a game restart. Ops: `number` = a value or the relative operations (mul, add, min, max, raiseOnly, lowerOnly); `set` = a value; `list` = clear, append, remove, replace; `indexed` = a list of fixed length, edited one element at a time (`xpPerLevel[2]`) with a value or a number operation. A field of a list's elements is named with [] in this table and with the element's index in an edit (`entries[3].chance`, or [*] for every element). Mapping: whether this Kiln maps the field onto the game; an unproven or unmapped field is refused per entry, with the reason, until a Kiln update maps it. Joined client: when a joined Kiln client consumes a server edit; see [README](README.md#what-a-joined-client-sees).

Groups of fields:

- `armor`: The armour the perk adds, as a share of the item's armour per kind. Read whenever the wearer's armour is computed.
- `damage`: The damage bonus the perk adds to its weapon's hits, as a share per kind of damage. Read at each hit's start, for every unlocked perk of the weapon used: the next hit takes it. The hit damage writer adds cut, pierce, blunt, fire, ice, shroud, lightning and poison, and the client's perk tooltip sums healing alongside them. The four whole-number kinds (wood, stone, metal, explosion) are not read from a perk on this build: Kiln accepts edits of them and logs a notice once per field in kiln.log.

| Field | Type | Applies | Ops | Since | Mapping | Joined client | About |
|---|---|---|---|---|---|---|---|
| `value` | float -100000..100000 | now | number | 0.1.0 | mapped | now | The amount the perk grants, the number its tooltip shows (a share as a fraction where the tooltip shows a percentage; below 0 for a perk that lowers something, such as a cost). A perk's effect reads it when it starts: equipping the item, unlocking the perk. A perk whose game value is a whole number takes whole numbers only (a fraction is refused, never rounded). The simple armour and damage perks have none. |
| `armor.enabled` | bool | now | set | 0.1.0 | mapped | now | The perk adds armour (only the simple armour perks do in the game). |
| `armor.physical` | float 0..10 | now | number | 0.1.0 | mapped | now | The share of physical armour the perk adds. |
| `armor.magical` | float 0..10 | now | number | 0.1.0 | mapped | now | The share of magical armour the perk adds. |
| `armor.cut` | float 0..10 | now | number | 0.1.0 | mapped | now | The share of cut armour the perk adds. |
| `armor.pierce` | float 0..10 | now | number | 0.1.0 | mapped | now | The share of pierce armour the perk adds. |
| `armor.blunt` | float 0..10 | now | number | 0.1.0 | mapped | now | The share of blunt armour the perk adds. |
| `armor.fire` | float 0..10 | now | number | 0.1.0 | mapped | now | The share of fire armour the perk adds. |
| `armor.ice` | float 0..10 | now | number | 0.1.0 | mapped | now | The share of ice armour the perk adds. |
| `armor.shroud` | float 0..10 | now | number | 0.1.0 | mapped | now | The share of shroud armour the perk adds. |
| `armor.lightning` | float 0..10 | now | number | 0.1.0 | mapped | now | The share of lightning armour the perk adds. |
| `damage.enabled` | bool | now | set | 0.1.0 | mapped | now | The perk adds damage (only the simple damage perks do in the game). |
| `damage.cut` | float 0..10 | now | number | 0.1.0 | mapped | now | The share of cutting damage the perk adds. |
| `damage.pierce` | float 0..10 | now | number | 0.1.0 | mapped | now | The share of piercing damage the perk adds. |
| `damage.blunt` | float 0..10 | now | number | 0.1.0 | mapped | now | The share of blunt damage the perk adds. |
| `damage.fire` | float 0..10 | now | number | 0.1.0 | mapped | now | The share of fire damage the perk adds. |
| `damage.ice` | float 0..10 | now | number | 0.1.0 | mapped | now | The share of ice damage the perk adds. |
| `damage.shroud` | float 0..10 | now | number | 0.1.0 | mapped | now | The share of shroud damage the perk adds. |
| `damage.lightning` | float 0..10 | now | number | 0.1.0 | mapped | now | The share of lightning damage the perk adds. |
| `damage.poison` | float 0..10 | now | number | 0.1.0 | mapped | now | The share of poison damage the perk adds. |
| `damage.healing` | float 0..10 | worldLoad | number | 0.1.0 | mapped | now | The share of healing the perk adds (read by the client's perk tooltip; the hit damage writer adds the other eight float kinds). |
| `damage.wood` | int 0..1000000 | worldLoad | number | 0.1.0 | mapped (this game version does not read it; edits are taken and logged once) | unknown | The share of wood damage the perk carries. No game code reads this kind from a perk on this build; Kiln takes edits and logs once in kiln.log. |
| `damage.stone` | int 0..1000000 | worldLoad | number | 0.1.0 | mapped (this game version does not read it; edits are taken and logged once) | unknown | The share of stone damage the perk carries. No game code reads this kind from a perk on this build; Kiln takes edits and logs once in kiln.log. |
| `damage.metal` | int 0..1000000 | worldLoad | number | 0.1.0 | mapped (this game version does not read it; edits are taken and logged once) | unknown | The share of metal damage the perk carries. No game code reads this kind from a perk on this build; Kiln takes edits and logs once in kiln.log. |
| `damage.explosion` | int 0..1000000 | worldLoad | number | 0.1.0 | mapped (this game version does not read it; edits are taken and logged once) | unknown | The share of explosion damage the perk carries. No game code reads this kind from a perk on this build; Kiln takes edits and logs once in kiln.log. |

## Entries

- Add (stage add, id `<your mod id>:<name>`): yes. GameStart only. A copy of a game perk under the mod's id (kiln.gamedata's perk clones); items name it in their perks. The clones of perks a mod makes through kiln.gamedata or a perk block are entries of their mod too.
- Add requires GameStart and an explicit present Kiln `like` id; clone chains end at a game entry. Kiln retains the stable identity and pins the structural base install-wide. Use a new id for an incompatible base.
- Shown texts (since 0.2.0-dev.32.37): an add takes `name` and `description`, a text in every language or per language (`{"en": ..., "de": ...}`); without them the entry shows its like entry's. An alter or final edit with `select` and no field changes them on entries a mod added. [Names and descriptions](README.md#names-and-descriptions-of-added-entries).
- Remove: no.
- Raw game paths in edits (the Advanced tier): allowed.

## Edit it from a data pack

The ids are the ones `items.perks` holds (`game:perk_damage_ice`). A perk's `value` is the number its tooltip shows (a share as
a fraction where the tooltip shows a percentage; below 0 for a perk that lowers something, such as a cost). The simple armour
perks also have `armor.*`: the share of the item's armour they add per kind.

- `"field": "value", "op": {"mul": 2}`; `"field": "armor.fire", "op": 0.25`; `"armor.enabled"` is `true` or `false`.
- A perk whose game value is a whole number takes whole numbers only: a fraction is refused (`not_exact: ...`), never rounded.
- `damage.*` (the simple damage perks' bonus, since round 3) applies **now**: each hit's start adds cut, pierce, blunt, fire,
  ice, shroud, lightning and poison for every unlocked perk of the weapon used, and the client's perk tooltip also reads
  `damage.healing`. The game does not read `wood`, `stone`, `metal` or `explosion` from a perk on this build: Kiln accepts edits
  of those four and logs once per field in `kiln.log`.
- A perk's effect reads `value` when it starts: equipping the item, unlocking the perk. An effect already running keeps its value
  until it starts again.

## Edit it from C#

```csharp
registry.Alter(stage =>
{
    stage.Perks["game:perk_damage_ice"].Value = stage.Perks["game:perk_damage_ice"].Value * 2;
    stage.Perks["game:perk_max_adder_health_t7"].Value = 150;     // a whole-number value: a fraction would be refused
});
```

`stage.Perks` is a `RegistryEntries<PerkEntry>`; `Value` is a double and `Armor` a group (`Enabled`, `Physical`, `Magical`, `Cut`,
`Pierce`, `Blunt`, `Fire`, `Ice`, `Shroud`, `Lightning`). To give an item a perk, edit the item's `perks` list ([items](items.md)).

## Views

`RegistryViews.Find("perks")` is the stable view; `items.perks` holds `Ref`s into it ([views.md](views.md)).

## Worked example

One perk grants 10 more, and every item's ice perk doubles:

```json
{
  "format": 1,
  "registry": {
    "alter": [
      { "registry": "perks", "select": { "id": "game:perk_max_adder_health_t7" }, "field": "value", "op": { "add": 10 } },
      { "registry": "perks", "select": { "id": "game:perk_damage_ice" }, "field": "value", "op": { "mul": 2 } }
    ]
  }
}
```

The first is [`mods/samples/RegistryEdits`](../../../../mods/samples/RegistryEdits/content/creatures.json)'s; the second is the
README's. The values apply at the next use and the tooltip follows.

## In multiplayer

`value` and `armor.*` are synced (Joined client `now`): a joined Kiln client gets the server's layer, so its tooltip and armour
match; a vanilla client keeps its own numbers while the server's decide. `damage.*` (including `damage.healing`) reaches a Kiln
client through the content sync (`now`), as `armor.*`; the four whole-number kinds (`wood`, `stone`, `metal`, `explosion`) are
`unknown` (not read by this build; edits are taken and logged once). A pack of perk edits is
`clients: kiln` for matching tooltips ([choosing clients](README.md#registry-only-packs-choosing-clients)).

## Known limits

- `damage.wood`, `.stone`, `.metal` and `.explosion` are not read from a perk on this build (docs/re/creatures.md 16): Kiln
  accepts edits of them and logs once per field in `kiln.log`. `damage.healing` is read by the client's perk tooltip, not the
  server's hit damage writer.
- A perk's value is read when its effect starts: effects running at the edit keep the old value.
- A perk is not added or removed here: the items' `perks` lists decide where it appears. A new perk is a gamedata clone
  (`PerkBlock`, `Content.Perks.Define`); since 0.2.0-dev.33.3 the game's perk list grows for them, so there is no fixed
  room ([gamedata](../../services/gamedata.md), "Perk room").
- Not yet seen in a real game: a perk edit in play, and a joined client's tooltip after a server edit.

## Edit it from a data pack

A creature's id is its template's: `game:enemy_vukah_melee`. **An edit is global to the creature's kind**, never one creature
in the world (kiln.creatures keeps its per-creature setters for that). Select by id, glob or trait (`"has": ["enemy"]`;
`wildlife`, `animal` and `villager` too); creatures without a value of a field are named below.

- Number fields take values and relative operations (`"op": {"mul": 1.5}`); `faction`, `loot.disabled` are `set`
  (`"op": "scavenger"`, `"op": true`).
- A field a creature does not have (most have no size of their own; only enemies have sight and an arsenal) reads `null` there:
  an absolute value is refused for that creature alone, and a relative operation refuses the edit. Select the creatures that have
  the field (`"has": ["enemy"]`) or name them.
- `loot.slots.min` and `loot.slots.max` are the creature's own random item count, which the container an elite or a boss
  leaves takes too. That container holds 8 slots, and a minimum above a container's slot count gives **no random items at
  all**, never a clamped few: keep `loot.slots.min` at 8 or under, and give a relative change a ceiling
  (`"op": {"mul": 2, "max": 8}`). `kiln lint` points at a minimum it can see is above 8 (KL409, an info). `loot.slotsCap` is
  read-only and reads the creature's *own* inventory's slot count, which a creature template almost never has (`null` for
  nearly every creature): the container a kill leaves is made at the kill. The world's chests and loot containers are the
  [storage](storage.md) registry's `loot.*`.
- `kind`, `arsenal`, `tameable` and `favoriteBait` are read-only. The wild animals' taming: `tamingSteps`
  ([taming guide](../taming.md)).
- `visibilityRange` (since mod API 0.2.80 (0.2.0-dev.33.37), metres, server only): from how far away the server sends creatures of this template to
  players, with or without Kiln. It counts before `CreatureBlock.VisibilityRange`; `0` is the game's own rule (100 m,
  200 m with `farCulling`, everywhere with `alwaysRelevant`). It reaches living and new creatures at once. Kiln has no
  upper limit, warns above 400 m and when there are many such creatures, and does as asked. It keeps no creature alive:
  the game still unloads far areas ([limits](../limits.md#hard-caps), [world](../../services/world.md#per-template-visibility-range-since-020-dev3337)).

## Edit it from C#

```csharp
registry.Alter(stage =>
{
    var vukah = stage.Creatures["game:enemy_vukah_melee"];
    vukah.Sight.Range = vukah.Sight.Range * 1.5;
    vukah.Resist.Fire = 2.0;                               // takes double fire damage; 0 would make it immune
    foreach (var wolf in stage.Creatures.Select("game:enemy_wildbeast_wolf_*"))
        if (wolf.Kind == RegistryCreatureKind.Enemy) wolf.Level = 12;
    var dog = stage.Creatures["game:animal_wildlife_dog_05_white_ag2"];
    if (dog.Tameable) dog.TamingSteps = 3;
});
```

`stage.Creatures` is a `RegistryEntries<CreatureEntry>`. A typed property reads 0 (or false) for a creature that has no value of
that field: tell such creatures by `Kind` or id, never by a 0, which for `Resist.*` would mean immune
([RegistryEdits sample](../../../../mods/samples/RegistryEdits/RegistryEditsMod.cs)).

## Views

`RegistryViews.Find("creatures")` is the stable view (705 creatures on server 27054986, 689 on 26430253). Its `arsenal` field is a `Ref`
to the `arsenals` view, `favoriteBait` a `Ref` to the game's templates. The advanced view `template` lists every template
(12,269) and reports `CoveredBy` where this registry maps the member ([views.md](views.md)).

Since 0.2.0-dev.32 an entry's `Template` is its template in that view, every component readable by kind
(`stage.Creatures["game:enemy_vukah_melee"].Template.Get<int>("components[level].dataStorage[0]")`; [views.md](views.md#kinds-of-value-a-templates-components)). A component path this registry maps one to one names the
field (`CoveredBy`, or `Covers` for one index), and `stage.View("template")[id].Set(path, value)` edits it as this registry's field
(at WorldLoad, HotReload or in `Registries.Change`; never inside GameStart, where views are not open yet).

## Worked example

Every Vukah enemy sees half again as far, early-game wolves spawn at level 12 (when their spawner sets no level of its own), and
the white wild dog takes 3 pettings to tame:

```json
{
  "format": 1,
  "registry": {
    "alter": [
      { "registry": "creatures", "select": { "id": "game:enemy_vukah_*", "has": ["enemy"] }, "field": "sight.range", "op": { "mul": 1.5 } },
      { "registry": "creatures", "select": { "id": "game:enemy_wildbeast_wolf_earlygame" }, "field": "level", "op": 12 },
      { "registry": "creatures", "select": { "id": "game:animal_wildlife_dog_05_white_ag2" }, "field": "tamingSteps", "op": 3 }
    ]
  }
}
```

This is [`mods/samples/RegistryEdits`](../../../../mods/samples/RegistryEdits/content/creatures.json)'s pack. `level`,
`levelMax`, `faction`, `scale`, `xp`, `damage.multiplier`, `resist.*`, `speed.*` and `loot.*` reach creatures that **spawn after**
the edit; `health.*`, `damage.perPlayer`, `sight.*`, `tamingSteps` and `visibilityRange` are read at once by every creature of the entry.
`sight.*` (since round 3 also `coneAngle`, `nightFactor`, `waterFactor`, `knownTargetFactor` and `engageRangeMoving`) are the
AI's sight check: how far and how wide an enemy sees, by night and in water, and when it engages at once.

## In multiplayer

The server owns creatures: every field is `serverOnly`, so no client holds a copy and a vanilla client plays against the changed
creatures unchanged. A pack with only creature edits is `clients: none`
([choosing clients](README.md#registry-only-packs-choosing-clients)).

## Known limits

- An edit cannot reach one creature, and cannot remove a kind. **Entry add** (0.2.0-dev.32, GameStart only): `{"registry":
  "creatures", "entry": "add", "id": "<mod>:<name>", "like": "game:<creature>", "fields": {"level": 12}}` (C# `Creatures.AddLike`)
  is a kiln.gamedata template clone of the like creature (its components, behaviour, loot and values; spawn it by its GUID); the
  fields given are its own. A template clone a mod makes through kiln.gamedata or a block (an NPC body, a creature block) is an entry
  of its mod too.
- A creature already in the world keeps the values it spawned with (see the field's note).
- `levelMax` lower than before may load a saved creature at a lower level (a warning in `registry.json`).
- Seen on a joined client (a mod author's report, 2026-12-26: client 27410447, 0.2.0-dev.33.36): template clones made with
  kiln.gamedata spawn and behave as edited (stats, health bar, model scale).
- Not yet seen in a real game: creature, faction and speed edits of this registry in play on a joined server, the taming steps a real
  animal takes after `tamingSteps`, and how a creature past 200 m (`visibilityRange`) looks on a player's screen.

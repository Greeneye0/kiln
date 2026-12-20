## Edit it from a data pack

The registry has one entry, `game:balance`, and every field applies at the next **game start** (`restart`): the game reads the
table once. Edits use the same shape as every registry ([items](items.md#edit-it-from-a-data-pack)):

- A number field: `"field": "levelCap", "op": 60`, or `{"mul": 1.5}`, `{"add": 5}`.
- A list of fixed length is edited one element at a time: `"field": "xpPerLevel[2]"` (exactly 5 elements),
  `"altarsPerFlameLevel[4]"` (one value per flame level, 0 to `flameLevelMax`). `[*]` takes every element.
- `buildzoneSizesPerAltarLevel` is a list of entries: edit one with `"buildzoneSizesPerAltarLevel[3].x"`. It is edited in place:
  an edit that changes its length is refused at start.
- `flameLevelMax` and `gear.*` are read-only (Kiln's gear formulas follow them).
- `salvage.start` and `salvage.end` (since round 3): what a salvage (an item's Trash) gives back per unlocked upgrade, as a multiple
  of the upgrade's cost, at level 0 and at level 100. `unlockCost.item` (the rune an upgrade costs and a salvage gives) is read-only.
- `gemSalvage` and `fishing.<difficulty>.*` (since 0.2.0-dev.32.1): what recycling a gem gives back (a share of its upgrades'
  cost), and the fishing fight for each fishing difficulty (`veryEasy`, `easy`, `normal`, `hard`, `veryHard`):
  `"field": "fishing.normal.rodStrength", "op": {"mul": 1.5}`. The game reads both at use (each recycle, each bite), but they go
  through the start's write like the table's other fields.
- **Which fishing set counts:** since game build 1313305 each player picks their fishing difficulty in their own game's options, and
  a bite uses the set of the player who fishes. A mod cannot pick it for them: change all five sets to change the fight for
  everybody. On older game builds the world setting `fishingDifficulty` picked one set for the whole world.
- An older data pack's `gearRules` (durability, rarity durability, socket chance, unlock cost) is a **front-end** of this registry
  since 0.2.0-dev.32: Kiln writes its values through this registry's mapping when that gives the game the same bytes
  ([older paths as front-ends](README.md#older-paths-as-front-ends-020-dev32);
  [gear rules guide](../gear-rules.md)).

### Root and well skill-point rewards

`skillPoints.shroudRoot` and `skillPoints.elixirWell` apply to every reward of that family in the game's knowledge
resource; `skillPointsPerLevel` controls levels. These are restart fields, applied to the served copy before the join check.
For **2 / 4 / 3**, use the data-only `mods/samples/SkillPointRewards` pack:

```json
{"format":1,"registry":{"alter":[
  {"registry":"balance","select":"game:balance","field":"skillPoints.shroudRoot","op":2},
  {"registry":"balance","select":"game:balance","field":"skillPoints.elixirWell","op":4},
  {"registry":"balance","select":"game:balance","field":"skillPointsPerLevel","op":3}
]}}
```

Kind comes from the game's knowledge query names and flag ids, **not the current amount**: `additional_skillpoint_NN` and
`plant_N` are roots, whole `well_NN` flags are wells. The unnamed legacy root entries remain roots. A `well_15.N` plant alias
is not a whole-well reward. Changing the amounts in another loader does not change this classification.

**Precedence:** family controls compose in normal mod order. Every per-entry `knowledge.skillPoints` edit is above the
family controls for that entry, regardless of which pack comes first. Relative per-entry edits read the family result.
A family operation is atomic: if any matching reward cannot hold its result, that family edit is refused, not half-applied.
The family value is a representative reward value; use the knowledge view for authoritative per-entry values when they differ.
Both server and clients need the same pack and a restart.

## Edit it from C#

```csharp
[RegistryEntryPoints(RegistryEntryPoint.GameStart)]
public sealed class Levels : Mod
{
    public override void OnRegistry(RegistryContext context)
    {
        if (!Kiln.Registry.Registries.Available) return;                      // kiln.registry: the host's registry transport
        var registry = Kiln.Registry.Registries.For(context);
        registry.Alter(stage =>
        {
            var balance = stage.Balance;                    // the one entry, no id needed
            balance.LevelCap = 60;
            balance.XpPerLevel[2] = 3000;                  // a fixed list: set an element
            balance.SocketChance.Epic = 0.75;
            balance.Durability.Growth = balance.Durability.Growth * 2;
        });
    }
}
```

`stage.Balance` is a `BalanceEntry` (`LevelCap`, `SkillPointsPerLevel`, `XpPerLevel`, `XpCurve`, `AltarsPerFlameLevel`,
`BuildzoneSizesPerAltarLevel`, `Durability`, `RarityDurability`, `SocketChance`, `UnlockCost`, `FogResistance`, `Gear`). Restart
fields are written at **GameStart** (and, in a mod that declares `ModLoad`, `WorldLoad` or `HotReload`, such an edit is refused
there with `RestartRequired`).

## Views

`RegistryViews.Find("balance")` is the stable view with the one entry `game:balance`; it reads the values the stage composed.

## Worked example

Level cap 60, more experience for level 3, and epic weapons socketed three times in four:

```json
{
  "format": 1,
  "registry": {
    "alter": [
      { "registry": "balance", "select": { "id": "game:balance" }, "field": "levelCap", "op": 60 },
      { "registry": "balance", "select": { "id": "game:balance" }, "field": "xpPerLevel[2]", "op": { "add": 100 } },
      { "registry": "balance", "select": { "id": "game:balance" }, "field": "socketChance.epic", "op": 0.75 }
    ]
  }
}
```

The first two are what `mods/tests/registry-stage-test` runs in a lab. The values apply at the next start; the mod is
`"side": "both"`, `"clients": "mod"`.

## In multiplayer

Every field here is `restart` for a joined client: ContentSync does not carry it. **Both sides need the same boot values at
process start**: the server and every client run the mod (`side: both`, `clients: mod`), and the join compares the resolved
values (`kiln.registry.boot`: [join compatibility](../../network.md#registry-boot-values-and-order)). A rejoin alone does not
change a value. `gear.*` is server-only (read-only).

## Known limits

- Saved characters keep their level, spent points and experience: lowering `levelCap` or `skillPointsPerLevel`, or changing the
  experience curve, is applied with a warning ([edits that change existing saves](README.md#edits-that-change-existing-saves));
  a shorter `buildzoneSizesPerAltarLevel` is refused.
- The game's code allows at most 16 altars whatever `altarsPerFlameLevel` says; [limits](limits.md) (`maxAltars`) raises that.
- Not yet seen in a real game: the level cap and experience values in a client's UI after a join, and the base limits past 16.
- Not yet seen in a real game: gem recycling and a fishing fight after an edit of `gemSalvage` or `fishing.*` (traced in the game's
  code only).
- Every field applies at the next start, though the game reads most of them at each use (the level cap every step, the
  experience curve at each level, the skill points at each unlock, the altars at each placement, the Shroud timer every
  step, the upgrade costs, durability and socket chances when an item is made or upgraded: docs/re/content.md section 15
  traces each). Kiln has no live back-end for the balance table yet; when it has one, these fields can apply at once.

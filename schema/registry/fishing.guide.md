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

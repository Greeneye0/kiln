## Edit it from a data pack

One entry, `game:limits`: numbers the game keeps **in its code** (not in its data) which Kiln answers through hooks of its own,
installed only for a value that is not the game's. These limits apply at the next start (`restart`), for the whole process.

- `"field": "maxAltars", "op": 20`: the most Flame Altars at any Flame level. The game's own is 16, and its altar check answers the
  smaller of `balance.altarsPerFlameLevel` at the world's flame level and this, so raise both to allow more (`balance.altarsPerFlameLevel[n]`).
  Past 16 the game's bases still count 16: altars past the 16th give build zones without the base features.
  On supported Kiln clients, the base menus list up to 32 altars per base and safely skip surplus entries.
  The guard arms before loading a world because saved and joined bases can exceed the client’s placement limits.
  Kiln logs the first time a full menu list skips an altar. The guard reads the list's layout, its allocator word
  included (`limits/ui.allocator`, since 0.2.0-dev.32.16), from each game version's own code; when one of them is not
  found it stays off and says why. Check
  `Capabilities.Is("limits.altar_ui_guard")` for the installed guard and
  `Capabilities.Why("limits.altar_ui_guard")` for its state. A dedicated server has no base menus.
- `"field": "giftingRange", "op": 500`: how far apart two players may be to give each other an item, in metres (the game's own is 50).

- `"field": "uiTextureBytes", "op": { "min": 268435456 }` requests at least 256 MiB for the client's UI picture heap at startup.
  The game reserves 128 MiB by default. With several minimum requests the largest wins. Only request more memory when
  your images need it. A large allocation can fail on computers with less video memory.
- `"field": "sceneViews", "op": { "min": 1 }` asks for room for a second view of the world on the player's screen. The game sizes its
  renderer once, before it reads any mod's code, so ask in a **content file**: an edit in `OnRegistry` comes too late, is refused and the log
  says why. Without a request nothing changes: the game starts byte for byte as it always does.
  With one, the start makes 16 more task queues, larger volumetric fog tiles and at least four scenes. That costs a few MB, also while no
  view is open. Mods that ask for one share it: the largest request counts. One view at a time is what this was tried with. Ask for more and the
  log warns: each one costs frames, and more than 8 never fit.
  `Render.ViewRoom` says what came of it ([render](../../render.md#room-for-a-second-view-since-10)).

## Edit it from C#

```csharp
[RegistryEntryPoints(RegistryEntryPoint.GameStart)]
public sealed class MoreAltars : Mod
{
    public override void OnRegistry(RegistryContext context)
    {
        if (!Kiln.Registry.Registries.Available) return;                      // kiln.registry: the host's registry transport
        Kiln.Registry.Registries.For(context).Alter(stage =>
        {
            stage.Limits.MaxAltars = 20;
            stage.Limits.GiftingRange = 500;
            for (var level = 0; level < stage.Balance.AltarsPerFlameLevel.Count; level++)
                stage.Balance.AltarsPerFlameLevel[level] = Math.Max(stage.Balance.AltarsPerFlameLevel[level], 20);
        });
    }
}
```

`stage.Limits` is a `LimitsEntry` (`MaxAltars`, `GiftingRange`, `UiTextureBytes`, `SceneViews`).

## Views

`RegistryViews.Find("limits")` is the stable view. Its one entry has no game resource: its values are Kiln's hooks of the game's
code, and its mapping reads them from the game's code, never from data ([views.md](views.md)).

## Worked example

Twenty altars at every flame level, and gifts across 500 m (XHL's Unlimited Gifting Range and More Flame Altars, as numbers):

```json
{
  "format": 1,
  "registry": {
    "alter": [
      { "registry": "limits", "select": { "id": "game:limits" }, "field": "maxAltars", "op": 20 },
      { "registry": "limits", "select": { "id": "game:limits" }, "field": "giftingRange", "op": 500 },
      { "registry": "balance", "select": { "id": "game:balance" }, "field": "altarsPerFlameLevel[*]", "op": { "min": 20 } }
    ]
  }
}
```

The first two are `mods/tests/registry-world-test`'s edits. A mod's own hook of the same game check (More Flame Altars'
`AltarLimitHook`) is never refused: both hooks stay in one chain, the first that answers decides, and Kiln reports a conflict in
`registry.json` and the launcher's Conflicts view naming which one answers. Use one of the two.

## In multiplayer

`uiTextureBytes` and `sceneViews` are local to each client. They have no server value and the join ignores them.

`maxAltars` and `giftingRange` are `restart`: **every player needs the mod** (`side: both`, `clients: mod`) and the join compares the resolved boot
values. The host checks a gift; a player's game uses `giftingRange` to offer it. The hook answers on whatever thread the game
asks.

## Known limits

- Lowering `maxAltars` below what saved bases hold is applied with a warning: what the game does with the extra altars is not
  traced ([edits that change existing saves](README.md#edits-that-change-existing-saves)).
- Past 16 altars the game's bases still count 16 (see above).
- Not yet seen in a real game: altars above 16 on a client, and gifting beyond 50 m.

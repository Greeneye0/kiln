## Edit it from a data pack

The single entry `game:fog` controls how volumetric fog looks on the player's own screen. Its display name is Fog.
It leaves the Shroud's location, danger and timer unchanged.

- Each of the five materials has a `density` scale and an `extinction` value that controls how much light the fog absorbs
  per metre. Use `decorative` for ordinary fog, `dangerous` and `deadly` for the Shroud, `cloud` for clouds and `trees` for
  fog around trees.
- `weather.rain`, `weather.snow` and `weather.blizzard` control the extra extinction from each kind of weather.
- `barrier.dangerous` and `barrier.deadly` control the extinction of the fog walls at the Shroud's borders.
- `height.density` and `height.extinction` control height fog. Both require live fog because the game recalculates them
  from the weather every frame.

Use a number to set a value or a relative operation to change it. For example, `{"mul": 0.5}` on `decorative.density`
halves ordinary fog density. Use finite numbers that fit a 32-bit float. Kiln checks the composed values before
publishing a live change. If an operation over a frame's weather sample overflows, Kiln leaves that height field
at the game's value for that update.

### When edits take effect

The table's `restart` timing and mapping status describe startup. Live fog has a separate client check and needs Kiln
0.2.0-dev.33.22 or later.

- **Data packs and GameStart** write the 15 ordinary fields before the game copies them. Changing those startup
  edits requires a restart, including after a data pack reload. GameStart edits of the two height fields are also
  accepted and written to the resource, with a one-time notice in `kiln.log` that weather overwrites the startup
  resource value every frame (use WorldLoad or live edits for visible height fog changes).
- **WorldLoad, HotReload and `Registries.Change`** can edit all 17 fields on qualified clients. A change made before
  a world is available can return `PendingWorld`. A live commit that returns `PendingResource` has queued the
  composition for the next primary fog update. Neither result confirms a visible change. The Gate also reports
  pending while it waits for the renderer. A relative height edit uses a fresh weather sample every frame.
- **On revert or world exit**, the next primary fog update restores only values Kiln still owns. Changes made at
  mod load return in the next world. World-specific changes expire.

Kiln checks `render.fog_live` for the 15 ordinary fields and `render.fog_height` for the height pair. If a check
fails, ordinary edits in that group return `RestartRequired` and height edits in that group are refused. A first
edit can also fail while Kiln connects to the renderer. If the reason says that game threads could not be checked,
the next fog change retries. A permanent installation failure disables live editing until restart.

## Edit it from C#

```csharp
[RegistryEntryPoints(RegistryEntryPoint.GameStart)]
public sealed class ClearerAir : Mod
{
    public override void OnRegistry(RegistryContext context)
    {
        if (!Kiln.Registry.Registries.Available) return;
        Kiln.Registry.Registries.For(context).Alter(stage =>
        {
            var fog = stage.Fog;
            fog.Decorative.Density = fog.Decorative.Density * 0.5;  // the value below this mod
            fog.Weather.Rain = 0;
            fog.Barrier.Deadly = 0.8;
        });
    }
}
```

`RegistryStage.Fog` exposes the single `FogEntry`. Each material, such as `FogDecorative` or `FogDeadly`, contains two
`double` values. The example runs at startup. To use live fog at world load, change the entry point to
`RegistryEntryPoint.WorldLoad`.

## Views

`RegistryViews.Find("fog")` shows the values composed on this client. A height read uses the fog resource's base
material. The renderer can show a different value because it blends in the current weather each frame.

## Worked example

This pack halves ordinary fog density, removes extra fog from rain and sets the deadly Shroud barrier's extinction to 0.8.

```json
{
  "format": 1,
  "registry": {
    "alter": [
      { "registry": "fog", "select": "game:fog", "field": "decorative.density", "op": { "mul": 0.5 } },
      { "registry": "fog", "select": "game:fog", "field": "weather.rain", "op": 0 },
      { "registry": "fog", "select": "game:fog", "field": "barrier.deadly", "op": 0.8 }
    ]
  }
}
```

Use `"side": "client"` for a pack containing only these edits.

## In multiplayer

Each player's game composes its own fog. Kiln excludes these values from network messages and join comparisons
(`joinedClient: localOnly`). For mods with `"side": "both"`, a dedicated server skips fog edits and applies shared edits.
It records the skip in `kiln.log` and `registry.json`.

## Known limits

- Only client build 27410447 currently qualifies for live fog. Offline checks cover the startup writer, the client's
  fog update instructions and simulated renderer memory. The visible effect still needs confirmation in a running game.
- If another writer changes an ordinary field, Kiln leaves it alone until the game refreshes the resource or replaces
  the fog object. A height field that differs from its fresh source is skipped for that update.
- Live edits target the primary renderer. Separate preview objects do not consume them.
- The registry excludes noise, camera fade, height fog elevations and cloud scattering.

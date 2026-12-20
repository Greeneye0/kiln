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
halves ordinary fog density. Kiln rejects the entire change if any result falls outside the finite 32-bit float range.

### When edits take effect

- **GameStart** edits require a restart. Kiln writes the fog data before the game first copies it. Kiln refuses both
  height fields here and explains why.
- **WorldLoad** edits and **live changes** through `Registries.Change` or hot reload use the renderer's next fog update,
  usually the next frame. A queued edit returns `PendingResource`. This confirms only that Kiln queued the change.
  A relative height edit uses the game's fresh value on every frame, so the effect does not compound.
- **On world exit**, Kiln restores the values it still owns. Changes made at mod load return in the next world.
  World-specific changes expire.

Live fog requires a qualified client build. Kiln checks `render.fog_live` for the 15 ordinary fields and
`render.fog_height` for the height pair. When live editing is unavailable, ordinary fields return `RestartRequired`
and height fields refuse the edit. Both responses explain why.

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
- If another writer changes a value after Kiln writes it, Kiln preserves that change and stops writing the value.
- The registry excludes noise, camera fade, height fog elevations and cloud scattering.

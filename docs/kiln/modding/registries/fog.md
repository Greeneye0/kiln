# The `fog` registry

<!-- Generated from schema/registry/fog.json by tools/registrygen/registrygen.py. Do not edit. -->

Client-authored fog settings control density and extinction on this client. They are never sent to a server or compared when a player joins. The Shroud's location, danger and timer stay unchanged. At GameStart, camera fade and noise go to the renderer when the world opens. Other startup edits require a restart. On qualified clients, WorldLoad and live edits return PendingResource while they wait for the next fog update. Height fields require live fog because the game recalculates them every frame. Not checked in a real game yet. Since 0.2.0-dev.32.2.

Schema version 1.0.0, stable (frozen by the API 1.0.0 contract: additive only). C# entry type `Kiln.Registry.FogEntry`. What registries are, the stages, the conflict rules and how ids are made: [README](README.md).

Edits per call: 4,096. One `OnRegistry` callback (one phase of one entry point) or one `Registries.Change` takes at most this many edits of this registry; a call with more is refused whole, with the reason in kiln.log and registry.json, and nothing of it applies (the other calls do). The default for a registry whose schema declares none (4,096).

## Ids

- Game entries: `game:fog`. Mod entries: `(none: one entry)`. All ids are lower case. The mod ids `game` and `kiln` are reserved: no mod's entries use them.
- One entry, game:fog: the world's fog settings on this player's game.
- Names: `DisplayName` (never empty; [display names](../display-names.md)) is the registry's name as words ("Fog"): its one entry is no game thing with a name of its own.

## Fields

Applies: `now` = takes effect at the next use; `worldLoad` = takes effect when a world loads; `restart` = takes effect after a game restart. Ops: `number` = a value or the relative operations (mul, add, min, max, raiseOnly, lowerOnly); `set` = a value; `list` = clear, append, remove, replace; `indexed` = a list of fixed length, edited one element at a time (`xpPerLevel[2]`) with a value or a number operation. A field of a list's elements is named with [] in this table and with the element's index in an edit (`entries[3].chance`, or [*] for every element). Mapping: whether this Kiln maps the field onto the game; an unproven or unmapped field is refused per entry, with the reason, until a Kiln update maps it. Joined client: when a joined Kiln client consumes a server edit; see [README](README.md#what-a-joined-client-sees).

Groups of fields:

- `decorative`: The fog material of decorative fog. Since 0.2.0-dev.32.2.
- `dangerous`: The fog material of dangerous Shroud fog. Since 0.2.0-dev.32.2.
- `deadly`: The fog material of deadly Shroud fog. Since 0.2.0-dev.32.2.
- `cloud`: The fog material of clouds. Since 0.2.0-dev.32.2.
- `trees`: The fog material of the fog around trees. Since 0.2.0-dev.32.2.
- `weather`: How much the weather thickens the fog: the extinction each kind of weather adds. Since 0.2.0-dev.32.2.
- `barrier`: The walls of fog at the Shroud's borders: how thick each kind looks (its extinction). Since 0.2.0-dev.32.2.
- `height`: Controls height fog. The game recalculates both values from the weather each frame: GameStart edits write the startup resource and log once in kiln.log that weather overwrites them; WorldLoad and live edits use each frame's fresh values on clients qualified for live fog. Since 0.2.0-dev.32.2.
- `cameraFade`: Camera fade-out of the volumetric fog ray march: density factor = saturate(distance * slope + offset) ^ power. Scaling both slope and offset by the same share thins the Shroud fog evenly (0 = clear, 1 = game default). Requires live fog on qualified clients; the game's own values stay readable and are restored when the edit ends. Since 1.0.
- `noise`: Volumetric fog noise scale, tiling and animation speed. Requires live fog on qualified clients; values restore when the edit ends. Since 1.0.
- `noise.detail`: World-space detail noise scale and morph speed. Since 1.0.
- `noise.cloud`: Cloud detail noise tiling and wind scale. Since 1.0.
- `noise.barrier`: Shroud barrier detail noise scale and morph speed. Since 1.0.

| Field | Type | Applies | Ops | Since | Mapping | Joined client | About |
|---|---|---|---|---|---|---|---|
| `decorative.density` | float -3.4028234663852886e+38..3.4028234663852886e+38 | restart | number | 0.1.0 | mapped | localOnly | How much of it there is: a scale of its density (0.3 on this build). Since 0.2.0-dev.32.2. Read by game clients only. |
| `decorative.extinction` | float -3.4028234663852886e+38..3.4028234663852886e+38 | restart | number | 0.1.0 | mapped | localOnly | How much light it takes away per metre: how thick it looks (0.1 on this build). Since 0.2.0-dev.32.2. Read by game clients only. |
| `decorative.noiseBlend` | float -3.4028234663852886e+38..3.4028234663852886e+38 | now | number | 1.0.0 | mapped | localOnly | How strongly the detail noise modulates decorative fog (0.5 on this build). Requires live fog on qualified clients. Since 1.0. Read by game clients only. |
| `dangerous.density` | float -3.4028234663852886e+38..3.4028234663852886e+38 | restart | number | 0.1.0 | mapped | localOnly | How much of it there is: a scale of its density (1 on this build). Since 0.2.0-dev.32.2. Read by game clients only. |
| `dangerous.extinction` | float -3.4028234663852886e+38..3.4028234663852886e+38 | restart | number | 0.1.0 | mapped | localOnly | How much light it takes away per metre: how thick it looks (0.35 on this build). Since 0.2.0-dev.32.2. Read by game clients only. |
| `dangerous.noiseBlend` | float -3.4028234663852886e+38..3.4028234663852886e+38 | now | number | 1.0.0 | mapped | localOnly | How strongly the detail noise modulates dangerous Shroud fog (0 on this build). Requires live fog on qualified clients. Since 1.0. Read by game clients only. |
| `deadly.density` | float -3.4028234663852886e+38..3.4028234663852886e+38 | restart | number | 0.1.0 | mapped | localOnly | How much of it there is: a scale of its density (0.4 on this build). Since 0.2.0-dev.32.2. Read by game clients only. |
| `deadly.extinction` | float -3.4028234663852886e+38..3.4028234663852886e+38 | restart | number | 0.1.0 | mapped | localOnly | How much light it takes away per metre: how thick it looks (0.5 on this build). Since 0.2.0-dev.32.2. Read by game clients only. |
| `deadly.noiseBlend` | float -3.4028234663852886e+38..3.4028234663852886e+38 | now | number | 1.0.0 | mapped | localOnly | How strongly the detail noise modulates deadly Shroud fog (0 on this build). Requires live fog on qualified clients. Since 1.0. Read by game clients only. |
| `cloud.density` | float -3.4028234663852886e+38..3.4028234663852886e+38 | restart | number | 0.1.0 | mapped | localOnly | How much of it there is: a scale of its density (1 on this build). Since 0.2.0-dev.32.2. Read by game clients only. |
| `cloud.extinction` | float -3.4028234663852886e+38..3.4028234663852886e+38 | restart | number | 0.1.0 | mapped | localOnly | How much light it takes away per metre: how thick it looks (0.5 on this build). Since 0.2.0-dev.32.2. Read by game clients only. |
| `cloud.noiseBlend` | float -3.4028234663852886e+38..3.4028234663852886e+38 | now | number | 1.0.0 | mapped | localOnly | How strongly the detail noise modulates cloud fog (1 on this build). Requires live fog on qualified clients. Since 1.0. Read by game clients only. |
| `trees.density` | float -3.4028234663852886e+38..3.4028234663852886e+38 | restart | number | 0.1.0 | mapped | localOnly | How much of it there is: a scale of its density (0.1 on this build). Since 0.2.0-dev.32.2. Read by game clients only. |
| `trees.extinction` | float -3.4028234663852886e+38..3.4028234663852886e+38 | restart | number | 0.1.0 | mapped | localOnly | How much light it takes away per metre: how thick it looks (0.015 on this build). Since 0.2.0-dev.32.2. Read by game clients only. |
| `trees.noiseBlend` | float -3.4028234663852886e+38..3.4028234663852886e+38 | now | number | 1.0.0 | mapped | localOnly | How strongly the detail noise modulates fog around trees (0 on this build). Requires live fog on qualified clients. Since 1.0. Read by game clients only. |
| `weather.rain` | float -3.4028234663852886e+38..3.4028234663852886e+38 | restart | number | 0.1.0 | mapped | localOnly | The fog's extinction in rain (0.00095 on this build). Since 0.2.0-dev.32.2. Read by game clients only. |
| `weather.snow` | float -3.4028234663852886e+38..3.4028234663852886e+38 | restart | number | 0.1.0 | mapped | localOnly | The fog's extinction in snow (0.0018 on this build). Since 0.2.0-dev.32.2. Read by game clients only. |
| `weather.blizzard` | float -3.4028234663852886e+38..3.4028234663852886e+38 | restart | number | 0.1.0 | mapped | localOnly | The fog's extinction in a blizzard (0.0018 on this build). Since 0.2.0-dev.32.2. Read by game clients only. |
| `barrier.dangerous` | float -3.4028234663852886e+38..3.4028234663852886e+38 | restart | number | 0.1.0 | mapped | localOnly | The extinction of the wall of dangerous Shroud fog (0.35 on this build). Since 0.2.0-dev.32.2. Read by game clients only. |
| `barrier.deadly` | float -3.4028234663852886e+38..3.4028234663852886e+38 | restart | number | 0.1.0 | mapped | localOnly | The extinction of the wall of deadly Shroud fog (0.5 on this build). Since 0.2.0-dev.32.2. Read by game clients only. |
| `height.density` | float -3.4028234663852886e+38..3.4028234663852886e+38 | restart | number | 0.1.0 | mapped (this game version does not read it; edits are taken and logged once) | localOnly | Density scale for live height fog (0.0012 on this build). Since 0.2.0-dev.32.2. Read by game clients only. |
| `height.extinction` | float -3.4028234663852886e+38..3.4028234663852886e+38 | restart | number | 0.1.0 | mapped (this game version does not read it; edits are taken and logged once) | localOnly | Extinction for live height fog (0.15 on this build). Since 0.2.0-dev.32.2. Read by game clients only. |
| `cameraFade.slope` | float -3.4028234663852886e+38..3.4028234663852886e+38 | now | number | 1.0.0 | mapped | localOnly | Distance slope of camera fade-out in the fog shader (about 0.002655 on this build), derived from the fog resource's fade-out scale, end distance and exponent. Scale together with offset by the same factor to thin fog evenly. Since 1.0. Formula: `fog.cameraFadeSlope`. Read by game clients only. |
| `cameraFade.offset` | float -3.4028234663852886e+38..3.4028234663852886e+38 | now | number | 1.0.0 | mapped | localOnly | Near-camera offset of camera fade-out in the fog shader (about 0.05 on this build), derived from the fog resource's fade-out scale. Scale together with slope by the same factor to thin fog evenly. Since 1.0. Formula: `fog.cameraFadeOffset`. Read by game clients only. |
| `cameraFade.power` | float -3.4028234663852886e+38..3.4028234663852886e+38 | now | number | 1.0.0 | mapped | localOnly | Exponent of camera fade-out applied to the clamped fade factor. Since 1.0. Read by game clients only. |
| `noise.detail.scaleX` | float -3.4028234663852886e+38..3.4028234663852886e+38 | now | number | 1.0.0 | mapped | localOnly | X axis scale of volumetric fog detail noise. Since 1.0. Read by game clients only. |
| `noise.detail.scaleY` | float -3.4028234663852886e+38..3.4028234663852886e+38 | now | number | 1.0.0 | mapped | localOnly | Y axis scale of volumetric fog detail noise. Since 1.0. Read by game clients only. |
| `noise.detail.scaleZ` | float -3.4028234663852886e+38..3.4028234663852886e+38 | now | number | 1.0.0 | mapped | localOnly | Z axis scale of volumetric fog detail noise. Since 1.0. Read by game clients only. |
| `noise.detail.morphSpeed` | float -3.4028234663852886e+38..3.4028234663852886e+38 | now | number | 1.0.0 | mapped | localOnly | Animation speed of volumetric fog detail noise. Since 1.0. Read by game clients only. |
| `noise.cloud.tiling` | float -3.4028234663852886e+38..3.4028234663852886e+38 | now | number | 1.0.0 | mapped | localOnly | Cloud detail noise tiling scale (must be non-zero). Since 1.0. Read by game clients only. |
| `noise.cloud.windScale` | float -3.4028234663852886e+38..3.4028234663852886e+38 | now | number | 1.0.0 | mapped | localOnly | Cloud detail noise wind speed scale. Since 1.0. Read by game clients only. |
| `noise.barrier.scale` | float -3.4028234663852886e+38..3.4028234663852886e+38 | now | number | 1.0.0 | mapped | localOnly | Shroud barrier detail noise scale. Since 1.0. Read by game clients only. |
| `noise.barrier.morphSpeed` | float -3.4028234663852886e+38..3.4028234663852886e+38 | now | number | 1.0.0 | mapped | localOnly | Shroud barrier detail noise animation speed. Since 1.0. Read by game clients only. |

## Entries

- Add (stage add, id `<your mod id>:<name>`): no. The game has one fog setting: a mod changes its values, it cannot add another.
- Remove: no. The game's renderer needs its fog setting: it cannot be removed.
- Raw game paths in edits (the Advanced tier): allowed (written at game start; changes take effect after a restart, from GameStart only).

## Edit it from a data pack

The single entry `game:fog` controls how volumetric fog looks on the player's own screen. Its display name is Fog.
It leaves the Shroud's location, danger and timer unchanged.

- Each of the five materials has a `density` scale, an `extinction` value that controls how much light the fog absorbs
  per metre, and a `noiseBlend` weight for detail noise modulation. Use `decorative` for ordinary fog, `dangerous` and
  `deadly` for the Shroud, `cloud` for clouds and `trees` for fog around trees.
- `weather.rain`, `weather.snow` and `weather.blizzard` control the extra extinction from each kind of weather.
- `barrier.dangerous` and `barrier.deadly` control the extinction of the fog walls at the Shroud's borders.
- `height.density` and `height.extinction` control height fog. Both require live fog because the game recalculates them
  from the weather every frame.
- `cameraFade.slope`, `cameraFade.offset` and `cameraFade.power` control near-camera fade-out of the volumetric fog ray
  march (`saturate(distance * slope + offset) ^ power`, since 1.0). Scaling `slope` and `offset` by the same share (for
  example `{"mul": 0.25}`) thins fog evenly around the camera while keeping the game's own values readable and restoring
  them when the owner ends.
- `noise.detail.{scaleX, scaleY, scaleZ, morphSpeed}`, `noise.cloud.{tiling, windScale}` and
  `noise.barrier.{scale, morphSpeed}` control volumetric fog detail, cloud and barrier noise (since 1.0).

Use a number to set a value or a relative operation to change it. For example, `{"mul": 0.5}` on `decorative.density`
halves ordinary fog density. Multiplying both fade values by 0.25 quarters the input to the exponent before clamping.
Use finite numbers that fit a 32-bit float. Cloud tiling and its reciprocal must both be finite and non-zero.
Kiln checks the composed values before publishing a live change. If an operation over a frame's weather sample overflows,
Kiln leaves that height field at the game's value for that update.

### When edits take effect

The table's `restart` timing and mapping status describe startup. Live fog has a separate client check and needs Kiln
0.2.0-dev.33.22 or later (1.0 for `noiseBlend`, `cameraFade` and `noise`).

- **Data packs and GameStart** write the 15 ordinary fields before the game copies them. Changing those startup
  edits requires a restart, including after a data pack reload. GameStart edits of the two height fields are also
  accepted and written to the resource, with a one-time notice in `kiln.log` that weather overwrites the startup
  resource value every frame (use WorldLoad or live edits for visible height fog changes). The renderer applies
  `*.noiseBlend`, `cameraFade.*` and `noise.*` once the world opens.
- **WorldLoad, HotReload and `Registries.Change`** can edit all 33 fields on qualified clients. A change made before
  a world is available can return `PendingWorld`. A live commit that returns `PendingResource` has queued the
  composition for the next primary fog update. Neither result confirms a visible change. The Gate also reports
  pending while it waits for the renderer. A relative height edit uses a fresh weather sample every frame; relative
  `cameraFade`, `noise` and `noiseBlend` edits evaluate over the game's baseline without compounding.
- **On revert or world exit**, the next primary fog update restores only values Kiln still owns. When no mod owns a fog
  field and restoration finishes, Kiln skips per-frame fog reads and writes. Changes made at mod load return in the next
  world. World-specific changes expire.

Kiln checks `render.fog_live` for the 15 ordinary fields and material `noiseBlend`, `render.fog_height` for the height
pair, `render.fog_fade` for `cameraFade.*` and `render.fog_noise` for `noise.*`. If a check fails, ordinary edits in
that group return `RestartRequired` and live-only edits are refused. A first edit can also fail while Kiln connects to
the renderer. If the reason says that game threads could not be checked, the next fog change retries. A permanent
installation failure disables live editing until restart.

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
            fog.CameraFade.Slope *= 0.5;
            fog.CameraFade.Offset *= 0.5;
            fog.Decorative.Density *= 0.5;
            fog.Weather.Rain = 0;
            fog.Barrier.Deadly = 0.8;
        });
    }
}
```

`RegistryStage.Fog` exposes the single `FogEntry`. Each material, such as `FogDecorative` or `FogDeadly`, contains
`Density`, `Extinction` and `NoiseBlend`. `CameraFade` exposes `Slope`, `Offset` and `Power`, and `Noise` exposes
`Detail`, `Cloud` and `Barrier`. The example runs at startup. To use live fog at world load, change the entry point to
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
It records the skip in `kiln.log` and `registry.json`. A 1.0 client can change its fog on a 33.x server.
Players on older clients keep their own fog when they join a 1.0 server.

## Known limits

- Only client build 27410447 currently qualifies for live fog. Offline checks cover the startup writer, the client's
  fog update instructions and simulated renderer memory. The visible effect still needs confirmation in a running game.
- If another writer changes an ordinary field, Kiln leaves it alone until the game refreshes the resource or replaces
  the fog object. A height field that differs from its fresh source is skipped for that update.
- Live edits target the primary renderer. Separate preview objects do not consume them.
- The registry excludes height fog elevations and cloud scattering.

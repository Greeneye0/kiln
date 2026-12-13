# kiln.client.build_cursor / `BuildCursor`: a mod's target for the game's building cursor

A session-scoped target for the game client's own building cursor. While a mod's session has a target, the game's
building input (the hammer's shapes, a held prop, any placeable item) uses its world position, surface normal and
voxel material. A mod can aim at a planting row on soil or at a point in the air. The game uses the target for its
ghost, its placement checks and the cursor it sends to the server. The usual placement rules still apply.

**Since 0.2.0-dev.32.16.** Bound on game clients 26430625, 27054636, 27063612, 27093864 and 27234833 (sigdb feature
`client.build_cursor_query`). Read-only sigdb tests check each client executable. Native and managed tests cover the
cursor with a simulated host. Placement and planting on a live client still need verification.

| Layer | Where |
|---|---|
| C table | `native/core/abi/services/kiln_client_build_cursor.h` (`kiln.client.build_cursor` v1, in-core) |
| Native | `native/core/src/services/client_build_cursor.cpp` (layout, session, target store, terrain sampling, the write, the lazy installer), `client_build_cursor_voxel.cpp` (live client `ecs::VoxelGrid` reader), `client_build_cursor_service.cpp` (the hook, the table) |
| Managed | `managed/services/Kiln.Ui/BuildCursor.cs`: `BuildCursor`, `BuildCursorSession`, `BuildCursorOptions`, `BuildCursorEnd` |
| sigdb | `sigdb/symbols/client.d/client-build-cursor.json` (`client.build_cursor_query`) |
| Game side | [docs/re/client.md, "The building cursor's query"](../../re/client.md#the-building-cursors-query-kilnclientbuild_cursor-since-020-dev3216) |
| Tests | `native/core/tests/test-client-build-cursor.sh` (asan, tsan), `test-caps.sh`; `tools/sigport/tests/test_client_build_cursor.py`; `managed/tests/Kiln.Ui.Tests/BuildCursorTests.cs` |

## C#

Keep the session alive across cursor steps. In this example `session` is a field on the mod.
Dispose it when the player leaves placement mode.

```csharp
if (!BuildCursor.Available) return;                       // client.build_cursor: a game client, this build verified
if (session is { Active: true }) return;
session = BuildCursor.Begin(new BuildCursorOptions
{
    DisplayName = "Air placement",
    OnEnd = why => Log.Info($"building cursor ended: {why}"),   // GameMenu, Death, World, Fault ... (not Unloaded)
});
if (!session.Ok) { Log.Info(session.Reason!); return; }  // another session, a menu, dead, no world ...

// Aim at a point in the air with an upward normal.
if (!session.SetTarget(new WorldPosition(x, y, z), Vector3.UnitY))
    session.ClearTarget();
```

- `BuildCursor.Available`: the row `client.build_cursor` is on. Any thread; never throws.
- `BuildCursor.Begin(BuildCursorOptions? options = null)`: the calling mod's session, without a target yet (the game's
  own hit is used until `SetTarget`). One session at a time in the game. Not `Ok`, with the reason, where the row is off,
  a game screen is open, the local player is dead or not in a world, another session is active, or the game's first hook
  was refused (try again later). Throws `InvalidOperationException` outside mod code or while the mod unloads.
- `BuildCursorSession.SetTarget(WorldPosition position, Vector3 normal)` applies from the next cursor step until the
  target changes, is cleared or the session ends. Kiln normalises the normal. Both methods throw
  `ArgumentOutOfRangeException` for a nonfinite coordinate, one outside the open range ±2^31 m, or a nonfinite
  normal or one shorter than 1e-6. Since 0.2.0-dev.33, a moved target reports the terrain material under it
  ([Snapping seedlings to soil](#snapping-seedlings-to-soil)).
- `SetTargetWithMaterial(WorldPosition position, Vector3 normal, byte? material)` adds the target surface's voxel material
  (since 0.2.0-dev.32.38). Both methods return `false` when the session ends or the host refuses the target.
  A refusal can leave the previous target active.
- `ClearTarget()`: the game's own hit again; the session stays. `Dispose()`: ends it (`Closed`).
- `Target`, `TargetNormal`: the target while one is set. `Applied`: the game's cursor steps that took this session's
  target so far. `Active`, `Ended`, `Ok`, `Reason`, `DisplayName` (never null: the option, else the mod's id).
- `BuildCursorOptions.OnEnd`: once, as the mod, with the reason; not for `Unloaded` (the mod is going).

## Snapping seedlings to soil

Seedlings, saplings and other items with `allowedVoxels` require a suitable terrain material at the cursor.
**Since 0.2.0-dev.33**, when you call `session.SetTarget(at, normal)` (or `session.SetTargetWithMaterial(at, normal, null)`),
Kiln keeps the game's own material on an exact position match and otherwise samples the live client world's level-6
voxel grid along `-normal` at `at` for real terrain material (`1..127`), so existing mods plant seedlings on soil without
changing their code. `SetTargetWithMaterial` remains available when a mod wants to supply or force a specific material
byte explicitly. From 0.2.0-dev.32.38 until just before 0.2.0-dev.33, a moved target reported `0` unless the mod
supplied the material. Keep passing the material when supporting those versions. Before 0.2.0-dev.32.38 every
target reported `0`.

| What you pass | Material the game sees |
|---|---|
| `session.SetTarget(at, normal)` or `session.SetTargetWithMaterial(at, normal, null)` | The current building query's material if it hit exactly `at` in game coordinates; otherwise the terrain material (`1..127`) sampled at `at` from the live client voxel world. Falls back to `0` when no terrain lies within `0.375 m` along `-normal` (in the air, or on top of a tall prop), the first matter there is a building block (`128..255`), the tile is not loaded, or the client voxel grid (`build.read`) is unavailable. |
| `session.SetTargetWithMaterial(at, normal, material: 0)` | No material (`0`), even on an exact hit or over terrain. |
| `session.SetTargetWithMaterial(at, normal, material: soil)` | The explicit byte you supplied (overrides world sampling). The game still checks whether the plant accepts it. |

When automatic terrain sampling cannot read terrain at `at`, it keeps the prior fallback (`0`):
- **Air or a prop above terrain**: probing stops `0.375 m` (`3/4` of a `0.5 m` cell) along `-normal`, so a target
  more than `0.375 m` above the top of the ground's highest voxel cell reports `0`. The visible surface lies inside
  that cell, so depending on how full the cell is, a target up to about `0.9 m` above a thin top layer can still read
  its soil. Voxel sampling reads the terrain grid only (not entity colliders), so a target on a low prop standing on
  soil reads the soil under it unless the mod passes an explicit material with `SetTargetWithMaterial(..., material: 0)`.
- **Building blocks (`128..255`)**: hitting an occupied building-block cell stops the probe and reports `0` (it never
  punches through a floor to read soil underneath).
- **Unloaded tiles or unavailable voxel grid**: Kiln checks streaming tile residency read-only (`build/VoxelGridReady`)
  before reading cells so unloaded tiles never trigger streaming and report `0`.

If you want to supply an explicit soil sample yourself (for example from a dedicated server or after custom validation),
`Crosshair.TryGet(out var hit)` gives the client's own trace (use `hit.VoxelMaterial` only on a fresh `hit.IsHit` at the
exact same point — **never copy soil from the crosshair to a different point**). **In a hosted world or on a dedicated
server**, you can also use [Queries](queries.md) on the server tick, outside a world program, wrap or system hook:

```csharp
static (WorldPosition Position, byte Material)? SampleBed(double x, double y, double z, byte realm)
{
    if (!Capabilities.Is("queries.ground")) return null;
    var ray = Queries.GroundBelow(new WorldPosition(x, y + 0.25, z), maxDown: 0.5, realm: realm);
    if (!ray.Ok || ray.Hit is not { Distance: > 0 } surface) return null;
    byte soil = (byte)(surface.Voxel & 0xff);
    if (soil == 0) return null;
    return (surface.Position, soil);
}
```

The cursor uses the low byte of the **packed voxel**, also available as `new Voxel(surface.Voxel).Material`
with Kiln.Build. The ray's separate `surface.Material` is a 32-bit ID. Truncating it can pick an unrelated
soil, and rejecting IDs above 255 can discard real ground hits.

Clear the old target while awaiting a new sample. Send the position and byte together, tagged with the
request ID, through the mod's network channel for a remote player. On the client, discard replies for an
old request, session or world. For the current reply on a flat bed, call
`session.SetTargetWithMaterial(sample.Position, Vector3.UnitY, material: sample.Material)`. An explicit material lasts
with its target. Refresh it after terrain changes and call `session.ClearTarget()` on a miss, unavailable
data or a refused set.

## What the game does with the target

- **Everything after the hit is the game's.** The game's building cursor (its transforms, snapping, the ghost, its own
  placement verdict: "too far", "not enough free space", surface angle, terrain material) is made of the query's result,
  and so of the target. The cursor the client sends is judged again by the server as for the player's own cursor.
- **Reach.** The server keeps its reach rule: a target farther than the player may build is refused there ("too far
  away"), as a far hit would be. A mod that wants far placement says so with Kiln.Rules, as for any other waiver:
  `Rules.Apply(player, new PlayerRules { IgnoreTooFarAway = true })`. Zones, the Shroud, base permissions and occupied
  space work the same way (their own `PlayerRules` waivers).
- **The normal** is what the game's surface-angle check and the piece's orientation read; that check is one the game
  leaves to the client, as always.
- `Crosshair` (kiln.client.crosshair) keeps reporting the game's own crosshair trace. The override affects only
  the building cursor.

## Ends

| `BuildCursorEnd` | When |
|---|---|
| `Closed` | the mod's `Dispose` |
| `GameMenu` | a game screen opened over play (the pause menu, the inventory, the map, a crafting menu, a chest, a dialog, the chat): any `ScreenKind` but `InGame`, where `Ui.Screens` knows it |
| `Death` | the local player died (Kiln.Players' `PlayerStateId.Dead`) |
| `World` | the client world it began in stopped, another one is live, or the local player is another entity |
| `Unloaded` | the mod that began it unloads (no `OnEnd`) |
| `Fault` | writing the target into the game's result faulted (kiln.log says more) |

The menu, death and world checks run on Kiln's own client tick; the native service ends a session itself at the world's
stop, the owner's revocation and a fault, and the C# session takes that reason. A session begun through the C table
alone has no menu or death end: the C caller ends it (`end` with `GAME_MENU` or `DEATH` records why). Where the game's screens are not known
(row `ui.screens` off), a session ends only by the mod, death, the world, the unload and a fault.

## Threads

Any thread for every member. The game never waits for a mod: the target is copied out of a lock-free store by a kiln.hooks
mid link where the game runs its cursor program (the client step), and a set in progress makes that one step use the
target before (or skip the write). A mod usually moves the target on `Client.Tick`.

## The lazy hook

Kiln adds its link at the **first `Begin` of the process**, never at boot: a game without a mod that uses the building
cursor never has the hook. The install is a checked one (every other thread stopped and checked to stand outside the
replaced bytes). When some thread could not be checked nothing is written and that `Begin` is refused with "try again
later" (the row stays available); a `Begin` at least a second later tries again, three attempts in all. Any other
failure, or the third refusal, is final for the process: the row turns `faulted`.

## Capability row `client.build_cursor`

| State | Reason | When |
|---|---|---|
| available | none | a game client with kiln.client.build_cursor, the query verified on this build: "ready ... hooked at the first begin", then "hooked" |
| unavailable | `wrong-side` | a dedicated server |
| unavailable | `policy` | safe idle |
| unavailable | `service-missing` | kiln.client.build_cursor did not start, or an older Kiln (Kiln.Ui says so then) |
| unavailable | `symbol-missing` | sigdb `client.build_cursor_query` did not resolve on this build, or its layout is out of range (the text names it) |
| unavailable | `faulted` | the first begin's install failed for good |

## C

```c
const KilnClientBuildCursorApi* bc =
    (const KilnClientBuildCursorApi*)api->service((KilnStr){"kiln.client.build_cursor", 24}, 1);
uint64_t session = 0;
if (bc && bc->begin(owner, &session) == KILN_OK) {
    KilnBuildCursorTarget t = { sizeof t, KILN_BUILD_CURSOR_TARGET_SET, { x, y, z }, { 0.0f, 1.0f, 0.0f }, 0 };
    bc->set(owner, session, &t);          /* NULL (or flags 0): the game's own hit again */
    /* ... */
    bc->end(owner, session, KILN_BUILD_CURSOR_END_CLOSED);
}
```

- `begin(owner, &session)`: `KILN_OK`; `KILN_BUILD_CURSOR_ERR_BUSY` (a session of any owner is active),
  `KILN_BUILD_CURSOR_ERR_STALE` (no client world is live), `KILN_ERR_UNAVAILABLE` (the row is off, or the first install
  was refused: try again later), `KILN_ERR_REVOKED`, `KILN_ERR_INVALID_ARGUMENT`.
- `set(owner, session, target)` returns `KILN_ERR_INVALID_ARGUMENT` for a short record, invalid flags or material,
  a nonfinite or out-of-range position, or a normal outside the 1e-2 unit-length tolerance. It returns
  `KILN_BUILD_CURSOR_ERR_STALE` for a wrong owner or session, or setting a target outside the session's live world.
- `end(owner, session, reason)`: `CLOSED`, `GAME_MENU` or `DEATH` (another value is `CLOSED`).
- `status(owner, session, &out)`: `KilnBuildCursorStatus` (32 bytes): `state` (`UNKNOWN`, `ACTIVE`, `ENDED`),
  `end_reason` (`KILN_BUILD_CURSOR_END_*`), `client_session`, `has_target`, `applied`. The newest ended session is kept.
- `KilnBuildCursorTarget` is 48 bytes: `size`, `flags`, `position[3]` (double, world metres), `normal[3]` (float),
  `reserved`. With `KILN_BUILD_CURSOR_TARGET_SET | KILN_BUILD_CURSOR_TARGET_MATERIAL`, put the material byte (0–255)
  in `reserved`. Otherwise leave `reserved` zero. The v1 layout is unchanged. Older v1 hosts reject the new flag
  with `KILN_ERR_INVALID_ARGUMENT` and keep the previous target.

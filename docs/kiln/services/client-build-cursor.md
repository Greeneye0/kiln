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
| Native | `native/core/src/services/client_build_cursor.cpp` (layout, session, target store, the write, the lazy installer), `client_build_cursor_service.cpp` (the hook, the table) |
| Managed | `managed/services/Kiln.Ui/BuildCursor.cs`: `BuildCursor`, `BuildCursorSession`, `BuildCursorOptions`, `BuildCursorEnd` |
| sigdb | `sigdb/symbols/client.d/client-build-cursor.json` (`client.build_cursor_query`) |
| Game side | [docs/re/client.md, "The building cursor's query"](../../re/client.md#the-building-cursors-query-kilnclientbuild_cursor-since-020-dev3216) |
| Tests | `native/core/tests/test-client-build-cursor.sh` (asan, tsan), `test-caps.sh`; `tools/sigport/tests/test_client_build_cursor.py`; `managed/tests/Kiln.Ui.Tests/BuildCursorTests.cs` |

## C#

```csharp
if (!BuildCursor.Available) return;                       // client.build_cursor: a game client, this build verified
using var session = BuildCursor.Begin(new BuildCursorOptions
{
    DisplayName = "Air placement",
    OnEnd = why => Log.Info($"building cursor ended: {why}"),   // GameMenu, Death, World, Fault ... (not Unloaded)
});
if (!session.Ok) { Log.Info(session.Reason!); return; }  // another session, a menu, dead, no world ...

// 6 m in front of the camera, standing on a surface that faces up: the game's ghost and placement go there
session.SetTarget(new WorldPosition(x, y, z), Vector3.UnitY);
// ... every step the mod may move it; ClearTarget() gives the game its own hit back; Dispose() ends the session
```

- `BuildCursor.Available`: the row `client.build_cursor` is on. Any thread; never throws.
- `BuildCursor.Begin(BuildCursorOptions? options = null)`: the calling mod's session, without a target yet (the game's
  own hit is used until `SetTarget`). One session at a time in the game. Not `Ok`, with the reason, where the row is off,
  a game screen is open, the local player is dead or not in a world, another session is active, or the game's first hook
  was refused (try again later). Throws `InvalidOperationException` outside mod code or while the mod unloads.
- `BuildCursorSession.SetTarget(WorldPosition position, Vector3 normal)` applies from the next cursor step until the
  target changes, is cleared or the session ends. Kiln normalises the normal. Both overloads throw
  `ArgumentOutOfRangeException` for a nonfinite coordinate, one outside the open range ±2^31 m, or a nonfinite
  normal or one too short to normalise.
- `SetTarget(WorldPosition position, Vector3 normal, byte? material)` adds the target surface's voxel material
  (since 0.2.0-dev.32.38). Both overloads return `false` when the session ends or the host refuses the target.
  A refusal can leave the previous target active.
- `ClearTarget()`: the game's own hit again; the session stays. `Dispose()`: ends it (`Closed`).
- `Target`, `TargetNormal`: the target while one is set. `Applied`: the game's cursor steps that took this session's
  target so far. `Active`, `Ended`, `Ok`, `Reason`, `DisplayName` (never null: the option, else the mod's id).
- `BuildCursorOptions.OnEnd`: once, as the mod, with the reason; not for `Unloaded` (the mod is going).

## Snapping seedlings to soil

A seedling can require particular terrain materials. If a mod snaps its ghost to the next spot in a planting row
and reports no material there, the game can say “Terrain material unsuited” even on farm soil.

| What you pass | Material the game sees since 0.2.0-dev.32.38 |
|---|---|
| `session.SetTarget(at, normal)` or `material: null` | The current building query's material if it hit exactly `at` in game coordinates. A miss or a different position gives 0. |
| `session.SetTarget(at, normal, material: 0)` | No material, even on an exact hit. |
| `session.SetTarget(at, normal, material: soil)` | The byte you sampled at `at`. The game still checks whether the plant accepts it. |

`Crosshair.TryGet(out var hit)` gives the client's own trace. Use `hit.VoxelMaterial` only on a fresh
`hit.IsHit` with a material and a position that matches the target in the same client world.
**Never copy soil from the crosshair to a different point.** Even the next row can cross a material boundary.
The cursor has no client-side voxel probe for an arbitrary snapped destination.

**With a dedicated server**, the mod can sample the destination through [Queries](queries.md).

1. On the server tick, outside a world program or system hook, validate the requested point and realm. For a flat
   bed at height `y`, try `Queries.GroundBelow(new WorldPosition(x, y + 0.25, z), maxDown: 0.5, realm: realm)`
   at the snapped `x` and `z`. Check `Capabilities.Is("queries.ground")` first.
2. Accept a result only if `ray.Ok && ray.Hit is { Distance: > 0, Material: > 0 and <= byte.MaxValue } surface`
   and `surface.Position` is on the intended bed. A roof counts as a hit. Zero distance can mean the ray started
   inside a solid. The ray supplies no normal.
3. Return `surface.Position` and `(byte)surface.Material` together through your mod's network channel, tagged with
   the request ID. On the client, match the reply to the current target, cursor session and world before calling
   `session.SetTarget(surfacePosition, Vector3.UnitY, material: soil)` on a flat bed.
4. Clear the old target while awaiting a new sample. Discard stale replies, refresh after terrain changes and use
   `session.ClearTarget()` on a miss, unavailable data or a refused set. An explicit material lasts with its target.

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

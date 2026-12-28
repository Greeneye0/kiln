<!-- SPDX-License-Identifier: MIT -->
# Personal map pins

`kiln.pins` v1, published by `kiln-markers.dll`, reads and writes the **current player's own character map pins**. These are the
pins the game saves with that character, not [session markers](markers.md) drawn by a mod. A client hosting a world
is still a client; a dedicated server cannot read another player's personal pins and answers `KILN_ERR_UNAVAILABLE`.
Sharing pins is a mod's choice, not automatic framework replication.

## Availability

The native contract is [kiln_pins.h](../../../native/core/abi/services/kiln_pins.h). This build implements all six
members: `status`, `snapshot`, `subscribe`, `unsubscribe`, `create` and `remove`. C# mods use `Markers.Pins` in
Kiln.Markers ([From a mod](#from-a-mod)); the Gate has the kind `personalPins` ([The Gate kind](#the-gate-kind-personalpins)).

Status exposes separate read, events, create and remove capability bits. Read requires the client executable guards,
checked layout, lifecycle/tick support and a safely copied current registry. Events require owner validation and the
core's retirement observer. Writes additionally require both qualified mutation functions and the client Pre drain.
Before the first valid sample, in menus, after world stop or a bad read, snapshot and new writes are unavailable
rather than using stale pins. A later valid sample can recover.

## From a mod

Kiln.Markers wraps the service as `Markers.Pins` (since 0.2.0-dev.32.2). It is client only, like the service: on a
dedicated server `Markers.Pins.Status` has `Capabilities` `None` and says why in `Detail`, `Snapshot` is empty and
requests come back `Unavailable`. Nothing throws for that.

```csharp
var status = Markers.Pins.Status;
if (!status.Capabilities.HasFlag(PinCapabilities.Create)) { Log.Info($"map pins: {status.Detail}"); return; }
foreach (var pin in Markers.Pins.Snapshot()) Log.Info($"{pin.DisplayName} at {pin.Position} ({pin.Id})");
var watch = Markers.Pins.Subscribe(e => Log.Info($"pin {e.Kind}: {(e.After ?? e.Before)?.DisplayName}"));  // Dispose stops it

var made = await Markers.Pins.CreateAsync(new PinSpec(new WorldPosition(3670.5, 820, 1500.25), chestIcon, PinColour.Yellow, "Boss gate"));
if (!made.Ok) { Log.Warn($"no pin: {made.Reason}"); return; }  // Invalid, QueueFull, Full, NotReady, ...
var removed = await Markers.Pins.RemoveAsync(made.Pin!.Id);
if (!removed.Ok) Log.Warn($"the pin stays: {removed.Reason}");
```

`chestIcon` is a marker-type id: the `MarkerIcon.Id` of a `Markers.Icons` icon (`icon_chest` is the game's chest pin),
or an existing pin's `Type`.

- **Records.** A `Pin` is a copy: its `Id` (a `PinId`: Kiln's epoch and serial, `0x...` as text; never a slot, stale
  after a reload, never saved), its `Position` in the `WorldPosition` metres Kiln.Markers uses everywhere (the stored
  32.32 value / 2^32, exact within ±2^21 m), `Type`, `Colour` (`PinColour`, the game's eight names White to Black),
  `Name` (the UTF-8 of its counted bytes, may be empty) and `DisplayName` (the name, or "Map pin": never empty).
  `Snapshot` returns an immutable list.
- **Creating.** A `PinSpec`'s position becomes 32.32, rounded to the nearest 2^-32 m. NaN, an infinity or a value
  outside [-2^31, 2^31) m, a colour outside White to Black and a name over 128 bytes of UTF-8 (or with a lone
  surrogate) come back `Invalid` at once, before anything is queued; a type the game does not have comes back `Invalid`
  from the service's own check.
- **Notes (kiln#330).** The game's personal pin record in the character save has **only one text field** (`Name`, up
  to 128 UTF-8 bytes) and no separate note field (verified on client build `27410447`, `0x3b0430` / `0xe8f470`;
  [docs/re/map.md](../../re/map.md)). Pass your note text in `PinSpec.Name`. For longer notes (up to 256 UTF-8 bytes)
  or custom PNG pin kinds, use `MapCustomPins` (`Kiln.Map`).
- **Results.** Kiln's error rule: every refusal is a completed `PinResult` with `Ok` false and a `Reason` that starts
  with its `Status`: `NotFound`, `Full`, `NotReady`, `Cancelled` and `GameRefused` from the service's answer, and
  `QueueFull`, `Unavailable` and `Invalid` before anything was queued. `NativeResult` is the game's create byte;
  `OutcomeUncertain` is true when a fault stopped the game's call (`UINT32_MAX`): it may have applied. Null arguments,
  `default(PinId)` and a call outside a mod's code throw, as elsewhere in Kiln.Markers.
- **Threads.** Any thread. A request's task completes at a later client Pre on the main thread; its continuations run
  asynchronously, never inside kiln.pins' callback. Handlers run on the client's main thread at Post, as code of the
  mod that subscribed; one that throws is logged and removed, and a mod's handlers go when it unloads.
- **Unload.** kiln.pins drops a revoked owner's work and never calls it back, so Kiln.Markers completes that mod's
  waiting tasks `Cancelled` when it unloads (a request already running at that moment may still have applied: read the
  snapshot). No callback handle stays behind, and an unload never removes a pin.

## The Gate kind (personalPins)

Kiln.Gate's client-owned kind `personalPins` (since 0.2.0-dev.32.2; reference page
[personalPins.md](../modding/registries/personalPins.md)) answers through this service's own table, never the game's
list. It is client only like the service: a dedicated server knows the kind only to refuse it (`gate:client_owned`).

- **`count`** (read-only, any thread): the published copy's count. With no copy (a menu, no character yet, a game
  build Kiln has not checked) the read is unavailable, never a made-up 0.
- **`remove`** takes `id`, the `Pin.Id` as text: decimal or `0x` hexadecimal (`PinId.ToString()` gives the hex form).
  It queues through kiln.pins' own `remove` under the calling mod's owner, at the client world's turn, exactly as
  `Markers.Pins.RemoveAsync` does. Its receipt `{"queued": true, "ticket": n}` is the admission, not the removal: the
  removal runs at a later client Pre and shows as the pin's `Removed` event and in `count`. Refused before anything is
  queued: a text that is not a nonzero 64-bit id (`gate:range`), a stale or unknown id (`gate:refused: NotFound`), a
  full queue (`gate:queue_full`), an unloading mod (`gate:revoked`), a client without the capability
  (`gate:unavailable` with kiln.pins' detail).
- **No `create`** (a pin spec is more than one JSON line: use `Markers.Pins.CreateAsync`) and **no `clear`**.
  `NO_SAVE`: the game saves the pins with the character; Kiln keeps no copy, and a Gate journal has nothing of them to
  replay. Calls made through `Markers.Pins` are not recorded with the Gate.

## Creating and removing pins

`create` and `remove` copy their arguments into a lock-protected queue from any thread. `KILN_OK` returns a nonzero
ticket, **not a completed mutation**. The queue holds at most 1024 waiting operations; a full queue returns
`KILN_ERR_BUFFER_TOO_SMALL`, ticket zero and no callback. Retry after a later Pre drains some work. This is queue
backpressure, not a per-mod pin limit. At most 16 operations from the admission batch execute at each client **Pre**,
before the game program pass and pin copier; the remaining queue waits. Never mutate these nodes at Post/render:
the UI cache borrows their inline name pointers. Done callbacks receive copied receipts at Pre after the batch,
outside native calls and watcher locks. A callback's newly queued work waits for another Pre.

Create validates size, zero reserved fields/id, colour 0..7, at most 128 bytes and strict UTF-8 before queueing.
Names are counted; valid UTF-8 control bytes, including NUL, are not subjected to session-marker single-line policy.
Coordinates are already signed int64 32.32: every representable value is finite and in range. Float-converting
callers must reject NaN/infinity and overflow before conversion; there is no additional map-region policy.
Type membership uses the complete copied `MapMarkerRegistryResource`, including types without icons. **If that list
is not reachable, any nonzero type id is accepted**; that fallback does not guarantee the game has the type.

On native success the new tail is copied, reconciled and assigned its Kiln id before the completion callback.
Exactly **one ADDED per successful Kiln create** is queued for Post, with no origin field. The later Post diff
already knows it and does not add it twice. Native status `0x27` completes as FULL with the reason
"the game's pin list is full (1024)". Other native refusals remain failed receipts with the native result.

Remove takes a live Kiln id, never a native slot. An unknown/stale id is refused at admission with
`KILN_ERR_NOT_FOUND`, ticket zero and no callback. Before native removal, Kiln rechecks the epoch, current record,
slot count/stride, occupancy and full payload. **Bounds are checked before reading the bitmap word**, unlike the
native remover. Reused/out-of-range/unoccupied slots never reach that remover. A successful receipt copies the
removed pin's before-value; its REMOVED event is queued for Post.

Owner unload/revoke immediately drops pending writes and their callbacks; a dead owner is never called and accepted
pins are never deleted. World/session/registry replacement cancels admitted work rather than applying it to the
new character. A **still-live owner receives CANCELLED at the next client Pre**; if no client world is ticking,
completion waits for a later client Pre. There is no separate cancellation API.

A native structured fault yields GAME_REFUSED, not a success. The call may have partially changed game data:
there is **no blind rollback or transactional guarantee**. The snapshot is invalidated and reconciled later;
`native_result` is `UINT32_MAX` when a native fault prevented obtaining a result.

## Snapshots

All API calls may run on any thread; they read Kiln-owned copies, never traverse the game list on the caller's thread.
Set the size of each input/output structure. First call `snapshot` with a null output, capacity zero and a count
pointer. Allocate that many `KilnPin` elements and initialize every element's size, then copy. The count is the total
required; a short buffer returns `KILN_ERR_BUFFER_TOO_SMALL` and writes no elements. Retry if the count changed.

Each record includes a Kiln id, signed 32.32 fixed-point metre coordinates, marker-type id, colour scheme and a counted
name. Divide a coordinate by 4294967296 to express it in metres. The name holds up to 128 bytes and is **not required
to be NUL-terminated**; use its length, not `strlen`. Kiln copies exactly those bytes, including an embedded zero, and
zeros unused output bytes. It never retains the borrowed name view used by the game's UI.

Colours 0 through 7 are White, Red, Green, Blue, Yellow, Purple, Turquoise and Black. Type ids refer to the game's
marker types; this service does not turn them into session-marker keys or arbitrary RGBA values.

## Sampled events and identity

The existing client **Post** samples once per tick, after the game has updated. It resolves the current client world's
`G38UiPlayData` singleton afresh, then reads the published personal registry. An unchanged registry generation avoids
all list-header/node traversal. A changed generation copies and validates the complete list before publishing it or
calling subscribers. The engine pool has 1024 slots; a larger count, a cycle, duplicated/out-of-range slots, inconsistent
links, invalid payload or an unreadable pointer makes the entire snapshot unavailable. Nothing partial is published.
The map does not have to be open.

Subscribe under the mod's live owner. Events carry immutable before/after copies valid for the callback and increasing
process-local sequence numbers. A subscription has no historical replay; use snapshot for the initial state. A
subscription already present at the first sample receives `RESET` then `ADDED` records. Registry/session replacement
likewise starts a new epoch with `RESET`. Loss invalidates the snapshot immediately and queues `RESET` for the next
client Post. Callbacks run on the client tick thread after the walk, outside game code and watcher locks. A faulting
subscription is removed; owner revocation removes that owner's subscriptions without deleting any pins. Unsubscribe
waits for a callback on another thread; self-unsubscribe returns without waiting on itself.

Events are **sampled, not lossless**: a vanilla add+remove inside one tick is not reported. An edited pin is reported as
removed + added with a new id. A changed payload in an existing slot cannot be distinguished from removal followed
by pool-slot reuse, even when the node address is the same. Unchanged payload keeps its id; an invisible remove/create
of an identical payload cannot be detected. `CHANGED` remains reserved in the ABI and is never emitted until a native
edit path is qualified.

An id is a nonzero Kiln epoch/serial pair, **not a native pool slot**, and does not survive reload or process restart.
Do not save it for the next session. Pins themselves remain character data owned by the player: unloading the mod
never deletes them. Successful creation means acceptance into the game's data, not an immediate disk or
cloud write; actual durability remains the game's normal character-save cycle.

## Qualified registry publication

On client build 26430625, instructions at RVA `0x3af173` load the registry from client-state `+0x3e80`, and the store at
`0x3af17a` publishes it at `G38UiPlayData+0x4667f0`; on client build 27054636 (0.2.0-dev.32.6) the same pair sits at
`0x3b3a7e`/`0x3b3a85` in a reordered sequence: client-state `+0x3ed0`, `G38UiPlayData+0x469e00`. Both offsets are
captured per build, never fixed: `pins/Publication` (one strategy per code shape) captures both, `pins/Registry`'s getter
must agree on the client-state offset and a UI reader of the published slot (`@pins/PublishedReader`, common to both
builds) on the published one; kiln.markers reads the slot sigdb captured (`pins/ui.registry`).
`pins/Generation` and `pins/ListHeader` are independently guarded qualified getters. Reads/calls and every node copy
use structured-exception guards on Windows. No game executable is launched by the static qualification tests.

## Not verified in a real game

Host tests check the walker and diff, the queue and drain, safe slot resolution and the service on fake lists and
owners; Kiln.Markers.Tests check `Markers.Pins` on a fake table; the markers host runner checks the `personalPins` kind
on a fake Gate. Cross-building proves compilation. **Seen in a real game** (0.2.0-dev.33.28, a hosting client, 2026-12-23): a pin
made with `Markers.Pins.CreateAsync` is on the map with its type, colour and name. A mod that filters the map's pins can hide it.
No real client has shown yet:

- that `Snapshot` and `count` match the pins the map shows, with the map closed and open;
- that a removed pin goes, and that both also work while the map is open (the UI's borrowed name views are rebuilt);
- that created and removed pins survive the game's save, quit and reload (and what a crash before the next save loses);
- that the player's own edits on the map arrive as events (an edit as `Removed` then `Added`);
- that another character or another world starts a new epoch (`Reset`) and cancels waiting requests;
- that a `personalPins` remove through the Gate removes the pin in the game.

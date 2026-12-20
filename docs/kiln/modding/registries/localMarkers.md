# localMarkers (instance registry)

Generated from schema/registry/localMarkers.json by tools/registrygen/registrygen.py: edit the schema, never this page.

Markers this client shows (kiln.markers' local store: world markers, compass and map icons of its mods). Client-owned (owner decision 12): it lives only in the game client's own Gate, a write or action applies there and is never sent; a server refuses it (gate:client_owned).

- Key: `world` (one value per world); side: client; version 0.1.0, experimental (KILNX032)
- Read-only: mods read these values; the Gate refuses a write or a hold of any of them; the actions below are requests of their own. A read can still fail: on the wrong side or thread, or for a key with no value. Kiln.Gate: `LocalMarkers.<Field>`; refs: `localMarkers[<key>].<field>`.

| Field | Type | Holds | Cadence | Saved | Notes |
|---|---|---|---|---|---|
| `count` | int 0..1000000 | - | - | session | read-only; Local marker records of every mod. |

| Action | Arguments | What it does |
|---|---|---|
| `set` | `key` (string, needed), `position` (vec3, needed), `text` (string, needed), `icon` (string, optional), `surfaces` (int, optional, 0..4294967295), `height` (number, optional), `maxDistance` (number, optional), `priority` (int, optional, -2147483648..2147483647), `rgba` (int, optional, 0..4294967295), `mapLabel` (enum, optional: none/nativeTooltip), `textStyle` (enum, optional: none/playerName/mapPlayerName/mapLabel/placeName/bossName/title/notice/hint), `showIcon` (bool, optional), `showDistance` (bool, optional), `bar` (number, optional), `shape` (enum, optional: diamond/circle/square/none) | Sets a local marker of the calling mod (kiln.markers set_local, as Kiln.Markers' Markers.Set; marker JSON's names and MarkerSpec's defaults, no follow lease). The marker's rules are the store's, in its words. Old calls are recorded here with their mod. Kiln.Gate: `LocalMarkers.SetMarker(key, ...)` with its arguments; `LocalMarkers.Set(key)` builds the request with none (a needed argument left out is refused). The wire keeps every argument optional. Receipt: `affected` (int). Unproven: refused (a Gate request sets the marker through kiln.markers set_local as Markers.Set does (host tests); not yet proven in a game client). |
| `remove` | `key` (string) | Removes a local marker of the calling mod by its key. Receipt: `removed` (bool). |
| `clear` | - | Removes every local marker of the calling mod. Receipt: `cleared` (bool). |

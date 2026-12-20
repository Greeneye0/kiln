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
| `set` | - | A local marker of the calling mod (kiln.markers set_local). Old calls are recorded here with their mod. Unproven: refused (performed through Kiln.Markers' Markers.Set (its calls are recorded here with their mod); not a Gate action yet). |
| `remove` | `key` (string) | Removes a local marker of the calling mod by its key. Receipt: `removed` (bool). |
| `clear` | - | Removes every local marker of the calling mod. Receipt: `cleared` (bool). |

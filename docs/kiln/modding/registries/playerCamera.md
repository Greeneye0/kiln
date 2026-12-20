# playerCamera (instance registry)

Generated from schema/registry/playerCamera.json by tools/registrygen/registrygen.py: edit the schema, never this page.

A player's camera as the server sets it (kiln.camera's SERVER_MODE: a stock camera mode for a time, reaching vanilla clients; REMOTE_VISUAL: a render-only lease sent to that player's Kiln client). Server-owned: one player's camera, never another's.

- Key: `entity` (one value per entity); side: server; version 0.1.0, experimental (KILNX032)
- Read-only: mods read these values; the Gate refuses a write or a hold of any of them; the actions below are requests of their own. A read can still fail: on the wrong side or thread, or for a key with no value. Kiln.Gate: `PlayerCamera.<Field>`; refs: `playerCamera[<key>].<field>`.

| Field | Type | Holds | Cadence | Saved | Notes |
|---|---|---|---|---|---|
| `leases` | int 0..65536 | - | - | session | read-only; kiln.camera's live leases of this player (stock mode and remote visual). |

| Action | Arguments | What it does |
|---|---|---|
| `mode` | `camera` (int, 0..45), `durationMs` (int, 1..120000), `priority` (int, optional, -1000..1000), `transition` (enum, optional: none/blink/lerp) | Locks the player's stock camera mode for a time (Kiln.Camera's SetMode). Receipt: `lease` (int). |
| `visual` | `fov` (number, optional, 1..179), `shakeAmplitude` (number, optional, 0.0001..10), `shakeFrequency` (number, optional, 0.01..100), `shakeFalloffMs` (int, optional, 0..120000), `durationMs` (int, 1..120000), `priority` (int, optional, -1000..1000), `blendInMs` (int, optional, 0..120000), `blendOutMs` (int, optional, 0..120000) | A render-only lease (a lens, a shake) sent to the player's Kiln client (Kiln.Camera's Send). Receipt: `lease` (int). |
| `end` | `lease` (int, 1..9007199254740991) | Ends a camera lease of the calling mod. Receipt: `ended` (bool). |

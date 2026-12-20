# localSurfaces (instance registry)

Generated from schema/registry/localSurfaces.json by tools/registrygen/registrygen.py: edit the schema, never this page.

The terrain surface tables as kiln.surfaces cooked them for this process's world tables (a view). Client-owned (owner decision 12): it lives only in the game client's own Gate, a write or action applies there and is never sent; a server refuses it (gate:client_owned).

- Key: `world` (one value per world); side: client; version 0.1.0, experimental (KILNX032)
- Read-only: mods read these values; the Gate refuses a write or a hold of any of them. A read can still fail: on the wrong side or thread, or for a key with no value. Kiln.Gate: `LocalSurfaces.<Field>`; refs: `localSurfaces[<key>].<field>`.

| Field | Type | Holds | Cadence | Saved | Notes |
|---|---|---|---|---|---|
| `state` | int -1..16 | - | - | session | read-only; kiln.surfaces' state. |

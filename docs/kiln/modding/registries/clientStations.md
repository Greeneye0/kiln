# clientStations (instance registry)

Generated from schema/registry/clientStations.json by tools/registrygen/registrygen.py: edit the schema, never this page.

A joined client's read-only copy of the game client's own station cache (kiln.stations.client): a view of server-owned data.

- Key: `world` (one value per world); side: client; version 0.1.0, experimental (KILNX032)
- Read-only: mods read these values; the Gate refuses a write or a hold of any of them. A read can still fail: on the wrong side or thread, or for a key with no value. Kiln.Gate: `ClientStationCache.<Field>`; refs: `clientStations[<key>].<field>`.

| Field | Type | Holds | Cadence | Saved | Notes |
|---|---|---|---|---|---|
| `count` | int 0..1000000 | - | - | session | read-only; Stations the client's cache holds. |
| `ready` | bool | - | - | session | read-only; The cache was read in this client session. |

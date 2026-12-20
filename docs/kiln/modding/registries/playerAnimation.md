# playerAnimation (instance registry)

Generated from schema/registry/playerAnimation.json by tools/registrygen/registrygen.py: edit the schema, never this page.

The player animation graph as kiln.playeranim merged mods' states into it on this process (a view; the states themselves are assets, lane G12). Client-owned (owner decision 12): it lives only in the game client's own Gate, a write or action applies there and is never sent; a server refuses it (gate:client_owned).

- Key: `world` (one value per world); side: client; version 0.1.0, experimental (KILNX032)
- Read-only: mods read these values; the Gate refuses a write or a hold of any of them. A read can still fail: on the wrong side or thread, or for a key with no value. Kiln.Gate: `PlayerAnimation.<Field>`; refs: `playerAnimation[<key>].<field>`.

| Field | Type | Holds | Cadence | Saved | Notes |
|---|---|---|---|---|---|
| `state` | int -1..16 | - | - | session | read-only; kiln.playeranim's state (KILN_PA_*). |
| `states` | int 0..65536 | - | - | session | read-only; Mods' animation states merged into the graph. |

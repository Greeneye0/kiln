# playerMarkers (instance registry)

Generated from schema/registry/playerMarkers.json by tools/registrygen/registrygen.py: edit the schema, never this page.

Markers the server sends to one player (kiln.markers' server layers; e:0 is not a key: the broadcast layer is noted under the sender only). Server-owned: what one player is sent, never another's view.

- Key: `entity` (one value per entity); side: server; version 0.1.0, experimental (KILNX032)
- Read-only: mods read these values; the Gate refuses a write or a hold of any of them; the actions below are requests of their own. A read can still fail: on the wrong side or thread, or for a key with no value. Kiln.Gate: `PlayerMarkers.<Field>`; refs: `playerMarkers[<key>].<field>`.

| Field | Type | Holds | Cadence | Saved | Notes |
|---|---|---|---|---|---|
| `sent` | int 0..1000000 | - | - | session | read-only; Marker sends to this recipient that kiln.markers accepted in this session (every mod; a count Kiln keeps). |

| Action | Arguments | What it does |
|---|---|---|
| `send` | - | A marker sent to the player (kiln.markers send). Old calls are recorded here with their mod. Unproven: refused (performed through Kiln.Markers' Markers.Send (its calls are recorded here with their mod); not a Gate action yet). |
| `unsend` | `key` (string) | Takes a sent marker of the calling mod back by its key. Receipt: `removed` (bool). |
| `clear` | - | Takes back every marker the calling mod sent to the player. Receipt: `cleared` (bool). |
| `suppress` | `key` (string) | Hides one of the calling mod's sent markers from the player without removing it (Kiln.Markers' SuppressSent); unsend or clear shows it again. Receipt: `suppressed` (bool). |

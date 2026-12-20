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
| `send` | `key` (string, needed), `position` (vec3, needed), `text` (string, needed), `icon` (string, optional), `surfaces` (int, optional, 0..4294967295), `height` (number, optional), `maxDistance` (number, optional), `priority` (int, optional, -2147483648..2147483647), `rgba` (int, optional, 0..4294967295), `mapLabel` (enum, optional: none/nativeTooltip), `textStyle` (enum, optional: none/playerName/mapPlayerName/mapLabel/placeName/bossName/title/notice/hint), `showIcon` (bool, optional), `showDistance` (bool, optional), `bar` (number, optional), `shape` (enum, optional: diamond/circle/square/none) | Sends a marker of the calling mod to the player (kiln.markers send, as Kiln.Markers' Markers.Send; marker JSON's names and MarkerSpec's defaults, no follow lease). Applied when the player's link took it (MarkerResult.Ok). Refused otherwise, and a marker the server stored without delivering it says so: committed true in the receipt, the server's words in the reason; it stays stored until unsend or clear. Old calls are recorded here with their mod. Kiln.Gate: `PlayerMarkers.SendMarker(key, ...)` with its arguments; `PlayerMarkers.Send(key)` builds the request with none (a needed argument left out is refused). The wire keeps every argument optional. Receipt: `committed` (bool), `affected` (int), `queued` (int), `refused` (int), `delivery` (string). Unproven: refused (a Gate request sends the marker through kiln.markers send as Markers.Send does (host tests); not yet proven on a server with a Kiln client). |
| `unsend` | `key` (string) | Takes a sent marker of the calling mod back by its key. Receipt: `removed` (bool). |
| `clear` | - | Takes back every marker the calling mod sent to the player. Receipt: `cleared` (bool). |
| `suppress` | `key` (string) | Hides one of the calling mod's sent markers from the player without removing it (Kiln.Markers' SuppressSent); unsend or clear shows it again. Receipt: `suppressed` (bool). |

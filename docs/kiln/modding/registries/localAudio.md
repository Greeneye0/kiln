# localAudio (instance registry)

Generated from schema/registry/localAudio.json by tools/registrygen/registrygen.py: edit the schema, never this page.

Sounds this client plays (kiln.audio: cues in a scene, voice-over lines, narration). Client-owned (owner decision 12): it lives only in the game client's own Gate, a write or action applies there and is never sent; a server refuses it (gate:client_owned).

- Key: `world` (one value per world); side: client; version 0.1.0, experimental (KILNX032)
- Read-only: mods read these values; the Gate refuses a write or a hold of any of them; the actions below are requests of their own. A read can still fail: on the wrong side or thread, or for a key with no value. Kiln.Gate: `LocalAudio.<Field>`; refs: `localAudio[<key>].<field>`.

| Field | Type | Holds | Cadence | Saved | Notes |
|---|---|---|---|---|---|
| `live` | int 0..4096 | - | - | session | read-only; Kiln's sounds pending or playing. |
| `voiceVolume` | float 0..100 | - | - | session | read-only; The voice-over volume the game's manager applies. |

| Action | Arguments | What it does |
|---|---|---|
| `play` | `cue` (string), `scene` (int, optional, 0..6), `at` (vec3, optional), `follow` (int, optional, 1..4294967295), `volume` (number, optional, 0..1), `fadeInMs` (int, optional, 0..60000) | Plays a cue for the calling mod (kiln.audio play): 2D, at a place, or following an entity. Receipt: `sound` (int). |
| `stop` | `sound` (int, optional, 1..9007199254740991), `fadeMs` (int, optional, 0..60000) | Stops one sound of the calling mod (sound), or every sound and line it started (no sound). Receipt: `stopped` (int). |
| `voiceover` | `line` (string, needed), `speaker` (int, optional, 0..4294967295), `at` (vec3, optional) | Speaks a voice-over line for the calling mod on the game's dialogue channel (kiln.audio voiceover_play, as Kiln.Audio's Voiceover.Play and PlayAt): as a speaker, at a place, or at the local player; it replaces the line playing there. Old calls are recorded here with their mod. Kiln.Gate: `LocalAudio.PlayVoiceover(key, ...)` with its arguments; `LocalAudio.Voiceover(key)` builds the request with none (a needed argument left out is refused). The wire keeps every argument optional. Receipt: `sound` (int). Unproven: refused (a Gate request speaks the line through kiln.audio voiceover_play as Voiceover.Play does (host tests); not yet proven in a game client). |
| `narrate` | `line` (string, needed), `nameLoca` (int, optional, 0..4294967295), `descriptionLoca` (int, optional, 0..4294967295) | Narrates a voice-over line for the calling mod through the lore queue (kiln.audio narrate, as Kiln.Audio's Voiceover.Narrate): at once or after the current lore line, per the player's setting. Old calls are recorded here with their mod. Kiln.Gate: `LocalAudio.NarrateVoiceover(key, ...)` with its arguments; `LocalAudio.Narrate(key)` builds the request with none (a needed argument left out is refused). The wire keeps every argument optional. Receipt: `sound` (int). Unproven: refused (a Gate request queues the line through kiln.audio narrate as Voiceover.Narrate does (host tests); not yet proven in a game client). |

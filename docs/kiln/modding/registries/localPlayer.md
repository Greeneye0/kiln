# localPlayer (instance registry)

Generated from schema/registry/localPlayer.json by tools/registrygen/registrygen.py: edit the schema, never this page.

This client's local player as the client sees it (kiln.client: the local player's entity and session, its crosshair trace) and the input Kiln sends through its own input path (building input). Client-owned (owner decision 12): it lives only in the game client's own Gate, a write or action applies there and is never sent; a server refuses it (gate:client_owned).

- Key: `world` (one value per world); side: client; version 0.2.0, experimental (KILNX032)
- Read-only: mods read these values; the Gate refuses a write or a hold of any of them; the actions below are requests of their own. A read can still fail: on the wrong side or thread, or for a key with no value. Kiln.Gate: `LocalPlayer.<Field>`; refs: `localPlayer[<key>].<field>`.

| Field | Type | Holds | Cadence | Saved | Notes |
|---|---|---|---|---|---|
| `entity` | int 0..4294967295 | - | - | session | read-only; The local player's entity in the client world (0: none). |
| `session` | int 0..4294967295 | - | - | session | read-only; The client world's session (each joined or hosted game is one). |
| `crosshair.hit` | bool | - | - | session | read-only; The game's crosshair trace hit something within its reach (a fresh sample). |
| `crosshair.entity` | int 0..4294967295 | - | - | session | read-only; The hit entity (0: terrain or nothing). |
| `crosshair.distance` | float m 0..100000 | - | - | session | read-only; Metres from the trace's start to the hit. |
| `crosshair.x` | float m -10000000..10000000 | - | - | session | read-only; The hit point: x, world metres. |
| `crosshair.y` | float m -10000000..10000000 | - | - | session | read-only; The hit point: y (up), world metres. |
| `crosshair.z` | float m -10000000..10000000 | - | - | session | read-only; The hit point: z, world metres. |

| Action | Arguments | What it does |
|---|---|---|
| `build` | `action` (enum: select/place/remove/undo/dismantle), `item` (int, optional, 1..4294967295), `material` (int, optional, 1..4294967295), `slot` (int, optional, 0..255), `position` (vec3, optional), `rotation` (json, optional), `scale` (vec3, optional), `target` (int, optional, 1..4294967295) | One building action through the local player's own input (kiln.client building input); the server still checks it as the player's own input. Receipt: `request` (int). |
| `input` | `step` (enum, needed: press/hold/release/select/selectAmmo), `action` (enum, optional: primaryAttack/secondaryAttack/block/dodge/jump/interact/sneak/sprint/special), `samples` (int, optional, 1..36000), `directionX` (number, optional, -1..1), `directionY` (number, optional, -1..1), `slot` (int, optional, -128..127), `relative` (bool, optional), `whileUnfocused` (bool, optional) | Plays one step of game input for the calling mod through Kiln's own input path (kiln.client.game_input plays, as Kiln.Client's GameInputPlayer Press, Hold, Release, SelectSlot and SelectAmmo): the game sees it as a key of the local player. The game decides the step at a later sample (a hold: at its release), then it is applied with the samples Kiln wrote, or refused with the reason GameInputResult gives. Old calls (GameInput repeats, holds and players) are recorded here with their mod. Kiln.Gate: `LocalPlayer.PlayInput(key, ...)` with its arguments; `LocalPlayer.Input(key)` builds the request with none (a needed argument left out is refused). The wire keeps every argument optional. Receipt: `samples` (int), `unchecked` (bool), `firstSequence` (int), `lastSequence` (int). Pending first: the game finishes it in a later step. Unproven: refused (a Gate request plays the step through kiln.client.game_input's plays as GameInputPlayer does, and answers when the game decided it (host tests); not yet proven in a game client). |

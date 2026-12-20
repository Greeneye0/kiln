# personalPins (instance registry)

Generated from schema/registry/personalPins.json by tools/registrygen/registrygen.py: edit the schema, never this page.

The current player's own map pins (kiln.pins: the pins the game saves with the character, not kiln.markers' session markers). Client-owned: it lives only in the game client's own Gate, an action applies there and is never sent; a server refuses it (gate:client_owned). Kiln keeps no copy: the game saves the pins. Creating one takes a whole pin spec, so it stays Kiln.Markers' Markers.Pins.CreateAsync.

- Key: `world` (one value per world); side: client; version 0.1.0, experimental (KILNX032)
- Read-only: mods read these values; the Gate refuses a write or a hold of any of them; the actions below are requests of their own. A read can still fail: on the wrong side or thread, or for a key with no value. Kiln.Gate: `PersonalPins.<Field>`; refs: `personalPins[<key>].<field>`.

| Field | Type | Holds | Cadence | Saved | Notes |
|---|---|---|---|---|---|
| `count` | int 0..1024 | - | - | session | read-only; Pins in kiln.pins' copy of the current character's pins (the last client step's); unavailable while it has none: a menu, no character yet, a game build Kiln has not checked. |

| Action | Arguments | What it does |
|---|---|---|
| `remove` | `id` (string) | Queues the removal of one of the player's pins by its Kiln pin id, through kiln.pins' own remove (Markers.Pins.RemoveAsync's path): it runs at a later client step, after Kiln has checked the id still names that pin. The receipt says it was queued, with its ticket; the pin's Removed event follows. A stale or unknown id, a full queue or a client without the capability is refused at once. Receipt: `queued` (bool), `ticket` (int). |

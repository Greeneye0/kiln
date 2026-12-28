# localRender (instance registry)

Generated from schema/registry/localRender.json by tools/registrygen/registrygen.py: edit the schema, never this page.

What Kiln draws over or into this client's frames (kiln.ui: outlines of entities in the game's own highlight, the overlay, the graphics tools and the upscaler behind the game's FSR 3 option, the main menu's Kiln line and page). Client-owned (owner decision 12): it lives only in the game client's own Gate, a write or action applies there and is never sent; a server refuses it (gate:client_owned).

- Key: `world` (one value per world); side: client; version 1.0.0
- Read-only: mods read these values; the Gate refuses a write or a hold of any of them; the actions below are requests of their own. A read can still fail: on the wrong side or thread, or for a key with no value. Kiln.Gate: `LocalRender.<Field>`; refs: `localRender[<key>].<field>`.

| Field | Type | Holds | Cadence | Saved | Notes |
|---|---|---|---|---|---|
| `outlines` | int 0..65536 | - | - | session | read-only; Entity outlines of every mod drawn now. |
| `overlayOpen` | bool | - | - | session | read-only; Kiln's overlay has the input (its menu or a window takes the mouse). |
| `lights.reach.min` | float m 0..3.4028234663852886e+38 | - | - | session | read-only; Distance where the far lights start fading on this client, in metres. |
| `lights.reach.max` | float m 0..3.4028234663852886e+38 | - | - | session | read-only; Distance where the far lights disappear on this client, in metres. |
| `views.requested` | int 0..2147483647 | - | - | session | read-only; Second views of the world this start of the game made room for: limits.sceneViews as it was before the game's own code ran. |
| `views.room` | int 0..2147483647 | - | - | session | read-only; Second views of the world that can be there at the same time now: 0 without a request, without a world and wherever something is in the way. Render.ViewRoom says what. |
| `views.open` | int 0..2147483647 | - | - | session | read-only; Second views of the world the mods on this client hold now, hidden and waiting ones too. |
| `views.live` | int 0..2147483647 | - | - | session | read-only; Of these, the ones whose pictures arrive. |
| `views.objects` | int 0..2147483647 | - | - | session | read-only; Objects shown in the last drawings of live second views on this client. |
| `views.actors` | int 0..2147483647 | - | - | session | read-only; Posed groups in the last drawings of live second views on this client. |

| Action | Arguments | What it does |
|---|---|---|
| `outline` | `entity` (int, 1..4294967295), `rgba` (int, 1..4294967295), `priority` (int, optional, -1000000..1000000), `durationMs` (int, optional, 1..86400000) | Outlines an entity for the calling mod in the game's own highlight (kiln_render.h outline). Receipt: `outline` (int). |
| `clearOutlines` | - | Removes every outline of the calling mod. Receipt: `cleared` (bool). |
| `gameUi` | - | Kiln's own lines in the game's menus and popups (the menu footer, the Kiln page, popups), recorded once each under kiln.ui when they go in. A record of what Kiln shows: no mod's request runs them, so a request is refused. Unproven: refused (a record of Kiln's own lines (kiln.ui puts them in at start); a request for them is refused, since no mod runs them). |
| `setLightReach` | `min` (number, 0..3.4028234663852886e+38), `max` (number, 0..3.4028234663852886e+38) | Holds the far lights' draw distances on this client. The latest request wins until cleared, the mod unloads or the world ends. Receipt: `queued` (bool). |
| `clearLightReach` | - | Releases the calling mod's hold on far lights. The previous request or the game's pair returns at the next frame. Receipt: `cleared` (bool). |

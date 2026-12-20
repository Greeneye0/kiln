# localUi (instance registry)

Generated from schema/registry/localUi.json by tools/registrygen/registrygen.py: edit the schema, never this page.

The game's own UI on this client as Kiln's mods change it (kiln.ui.values and its siblings: item detail values and lines, slot tints and bars, the native chest row, the Gem Forge's grid; Kiln's details window). Client-owned (owner decision 12): it lives only in the game client's own Gate, a write or action applies there and is never sent; a server refuses it (gate:client_owned).

- Key: `world` (one value per world); side: client; version 0.1.0, experimental (KILNX032)
- Read-only: mods read these values; the Gate refuses a write or a hold of any of them; the actions below are requests of their own. A read can still fail: on the wrong side or thread, or for a key with no value. Kiln.Gate: `LocalUi.<Field>`; refs: `localUi[<key>].<field>`.

| Field | Type | Holds | Cadence | Saved | Notes |
|---|---|---|---|---|---|
| `providers` | int 0..1000000 | - | - | session | read-only; Live providers of mods (values, scales, lines, tints, chest buttons, slot and change observers). |
| `detailsOpen` | bool | - | - | session | read-only; Kiln's tooltip details window is open. |

| Action | Arguments | What it does |
|---|---|---|
| `provider` | `handle` (string, needed) | Removes one of the calling mod's live UI providers by its UiValueRegistration.Handle, as disposing that registration does: Kiln.Ui takes it out of its records, kiln.ui.values out of the game's UI, and ProviderChanged says so once. For the providers of Ui.Values (bars and HUD pairs) and Ui.Tooltip (lines, values, details); any other handle (a slot or Gem Forge observer, a tint, a chest button, a native plugin's own registration) is refused with nothing changed, its registration disposed where it was made. Registering one stays code through Kiln.Ui; old registrations are recorded here with their mod. Kiln.Gate: `LocalUi.RemoveProvider(key, ...)` with its arguments; `LocalUi.Provider(key)` builds the request with none (a needed argument left out is refused). The wire keeps every argument optional. Receipt: `removed` (bool). Unproven: refused (a Gate request disposes the calling mod's own registration through Kiln.Ui as Dispose does (host tests); not yet proven in a game client). |
| `gemForge` | `categories` (int, needed, 0..16383) | Sets the item categories the calling mod lets the Gem Forge socket, as Kiln.Abilities' Gems.AllowSockets does (kiln.ui.values gemforge_sockets): the grid shows gems for the categories any mod allows, plus the game's own weapons. 0 takes the calling mod's back. Sources, payers and linked stock stay code. Old calls are recorded here with their mod. Kiln.Gate: `LocalUi.SetGemForgeSockets(key, ...)` with its arguments; `LocalUi.GemForge(key)` builds the request with none (a needed argument left out is refused). The wire keeps every argument optional. Receipt: `categories` (int), `effective` (int). Unproven: refused (a Gate request sets the calling mod's Gem Forge sockets through kiln.ui.values as Gems.AllowSockets does (host tests); not yet proven in a game client). |
| `closeDetails` | - | Closes Kiln's tooltip details window (kiln.ui.values close_tooltip_details). Receipt: `closed` (bool). |

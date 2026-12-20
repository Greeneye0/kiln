# clientSkills (instance registry)

Generated from schema/registry/clientSkills.json by tools/registrygen/registrygen.py: edit the schema, never this page.

A joined client's read-only copy of the local player's skill tree as the game client holds it (kiln.skills.client): a view of server-owned data.

- Key: `world` (one value per world); side: client; version 0.1.0, experimental (KILNX032)
- Read-only: mods read these values; the Gate refuses a write or a hold of any of them. A read can still fail: on the wrong side or thread, or for a key with no value. Kiln.Gate: `ClientSkillCache.<Field>`; refs: `clientSkills[<key>].<field>`.

| Field | Type | Holds | Cadence | Saved | Notes |
|---|---|---|---|---|---|
| `nodes` | int 0..1000000 | - | - | session | read-only; Skill nodes in the client's copy. |
| `ready` | bool | - | - | session | read-only; The tree was read in this client session. |

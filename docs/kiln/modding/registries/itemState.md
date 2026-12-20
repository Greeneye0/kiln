# itemState (instance registry)

Generated from schema/registry/itemState.json by tools/registrygen/registrygen.py: edit the schema, never this page.

One item entity's live values (a piece of gear, a tool, a water container): its durability, level, rarity and enhancements, Kiln's power and armour scales, and its fuel. Keyed by the item entity and its kiln.items stamp (ie:<entity>.<stamp>), so a key never names a newer item that took the id. Server world: what the game replicates (durability, level, rarity) reaches joined clients and their tooltips.

- Key: `item` (one value per item); side: server; version 0.1.0, experimental (KILNX032)
- Values are live: a write applies at the Gate's next turn (one-time, owned by the mod), a hold is re-applied at its cadence until released. Kiln.Gate: `ItemState.<Field>`; refs: `itemState[<key>].<field>`.

| Field | Type | Holds | Cadence | Saved | Notes |
|---|---|---|---|---|---|
| `durability` | int 0..1000000 | pin, min, max | step | world | replicated by game; Current durability. A write wears or restores the item through the game's own durability path (0 breaks it). Never above durabilityMax. |
| `durabilityMax` | int 1..1000000 | - | - | world | replicated by game; Max durability, current kept at the same share of it. The game computes max again after a save load: a mod that wants it across restarts holds it or writes it again. |
| `level` | int 1..255 | - | - | world | replicated by game; unproven: writes refused (no lab proof of this field on this game build yet); The shown level (enhancements included); its base must be in the item type's level range. |
| `rarity` | int 0..4 | - | - | world | replicated by game; 0 Common .. 4 Legendary (the item's enhancement slots: rarity + 1). Lower than the unlocked enhancements: those come down with it. |
| `enhancements` | int 0..5 | - | - | world | replicated by game; unproven: writes refused (no lab proof of this field on this game build yet); Unlocked enhancements (perks), 0 .. rarity + 1; the level moves with them as the game's own upgrade does. |
| `powerScale` | float 0.01..100 | - | - | session | x the damage the item's impacts deal (1 = its own power), applied where the game computes it; nothing of the item's saved state changes. Server world; the game's tooltip shows the type's number. |
| `armourScale` | float 0.01..100 | - | - | session | unproven: writes refused (no lab proof of this field on this game build yet); x the armour the item adds to its wearer (1 = its own). |
| `fuel` | int 0..1000000 | pin, min, max | step | world | replicated by game; unproven: writes refused (no lab proof of this field on this game build yet); Water in a container (units, 64 per charge). A min or pin hold at fuelMax keeps it full, re-applied after the game's programs of each step. |
| `fuelMax` | int 0..1000000 | - | - | world | read-only; unproven: reads not blocked, writes and holds refused with gate:unproven unless an ordinary check refuses them first (no lab proof of this field on this game build yet); The container's capacity. |
| `gem` | int 0..4294967295 | - | - | world | read-only; unproven: reads not blocked, writes and holds refused with gate:unproven unless an ordinary check refuses them first (no lab proof of this field on this game build yet); The socketed gem's item id (0: an empty gem slot; absent without one). |
| `gemLevel` | int 0..255 | - | - | world | read-only; unproven: reads not blocked, writes and holds refused with gate:unproven unless an ordinary check refuses them first (no lab proof of this field on this game build yet); The socketed gem's level. |
| `dye` | int 0..4294967295 | - | - | world | read-only; unproven: reads not blocked, writes and holds refused with gate:unproven unless an ordinary check refuses them first (no lab proof of this field on this game build yet); The dye's item id (0: undyed). |
| `equipped` | bool | - | - | world | read-only; unproven: reads not blocked, writes and holds refused with gate:unproven unless an ordinary check refuses them first (no lab proof of this field on this game build yet); Worn or held. |

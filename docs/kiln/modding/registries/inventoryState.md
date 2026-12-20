# inventoryState (instance registry)

Generated from schema/registry/inventoryState.json by tools/registrygen/registrygen.py: edit the schema, never this page.

One holder's inventories (a player, a chest, a villager): a read view of its slots, and the game's own inventory actions (give, take, move, equip, unequip, rename) owned by the mod that asks. Keyed by the holder entity (h:<entity>).

- Key: `holder` (one value per holder); side: server; version 0.1.0, experimental (KILNX032)
- Read-only: mods read these values; the Gate refuses a write or a hold of any of them; the actions below are requests of their own. A read can still fail: on the wrong side or thread, or for a key with no value. Kiln.Gate: `InventoryState.<Field>`; refs: `inventoryState[<key>].<field>`.

| Field | Type | Holds | Cadence | Saved | Notes |
|---|---|---|---|---|---|
| `slots` | list of entries | - | - | world | read-only; unproven: reads not blocked, writes and holds refused with gate:unproven unless an ordinary check refuses them first (no lab proof of this field on this game build yet); Every stack: {slot (flat, as the save numbers it), item (the item id), count, itemState (ie:<entity>.<stamp> of gear, else absent), equipped}. |

| Action | Arguments | What it does |
|---|---|---|
| `give` | `item` (id), `count` (int, optional, 1..100000), `level` (int, optional, 1..255), `rarity` (int, optional, 0..4), `slot` (int, optional, 0..1099511627775), `allOrNothing` (bool, optional), `notify` (bool, optional) | Puts items into the holder's inventories through the game's own inventory transaction (stacks topped up first, gear created with its own item entity, as the game's admin create item does). Receipt: `status` (string), `given` (int), `requested` (int). Pending first: the game finishes it in a later step. |
| `take` | `item` (id), `count` (int, optional, 1..100000), `slot` (int, optional, 0..1099511627775) | Takes items out of the holder's inventories through the game's own transaction (all or nothing). Receipt: `status` (string), `taken` (int), `requested` (int). Pending first: the game finishes it in a later step. |
| `move` | `from` (int, 0..1099511627775), `to` (int, 1..4294967295), `toSlot` (int, optional, 0..1099511627775), `count` (int, optional, 1..100000), `item` (id, optional), `actionBar` (bool, optional), `equipped` (bool, optional) | Moves a stack from one of the holder's slots into another holder (or one of its slots), keeping the item's own state, checked: the slot must still hold the item. Receipt: `status` (string), `moved` (int). Pending first: the game finishes it in a later step. |
| `equip` | `slot` (int, 0..1099511627775), `equipmentSlot` (int, optional, 0..255) | Puts on an item a player has, through the game's own equip (the holder is the player). Receipt: `status` (string). Pending first: the game finishes it in a later step. Unproven: refused (no lab proof of this action on this game build yet). |
| `unequip` | `equipmentSlot` (int, 0..23) | Takes off what an equipment slot of the player holds (it needs a free slot). Receipt: `status` (string). Pending first: the game finishes it in a later step. Unproven: refused (no lab proof of this action on this game build yet). |
| `rename` | `text` (string) | Names a container the way a player's Rename button does (an empty text clears the name). Receipt: `status` (string), `changed` (bool). Pending first: the game finishes it in a later step. Unproven: refused (no lab proof of this action on this game build yet). |

# Registry entry texts and no-reader evidence (dev.33 F, J1)

See the [mod-author guide](../modding/registry-and-world-identities.md).

## F · one game entry's own texts

**Problem.** A game item's name and description are loca tags: a 16-byte GUID in the item's record, its tag id FNV-1a of
those bytes. Many items share one tag (every level of one ammo). Changing the tag's text renames all of them.

**Mechanism.** The registry IR's texts edit takes `"gameTexts": true` with an exact id (`registry/ir.cpp`: no glob, where or
traits). Composition keeps each game entry's texts per slot and language, the mod that shows each, and every mod that gave
one (`compose.h` `Result::game_texts`; a later mod's same slot and language is an Overridden line; kept plans carry them,
`plan_cache.cpp` `gameTexts`, compose version 3). At each start's live handoff (`stage_service.cpp` `hand_game_texts`) the
set goes to kiln.content (`newcontent.cpp` "game entries' own texts"):

- Client Pre or a handoff on that live client world thread verifies the world, session, numeric item ID and object GUID. A worker or menu
  handoff only queues the plan. The client retains the item identity, original 16 bytes and replacement for each slot.
  Clones inherit the original tag. The hosted server can flush or reset its store independently.
- the Kiln tag is derived from the item's own GUID, the slot and an attempt number (the same on every client and start). A
  derivation Kiln already answers for something else, that another item holds, or that the game's own table knows (asked on
  the main thread) is skipped for the next one;
- the tag's texts go through the loca hook as an added item's do (`set_texts`), and the tag stands in for the record's
  original tag (`set_text_fallback`), so a text with neither `en` nor `*` shows the game's own in the languages it lacks;
- On replacement or client STOPPING, including a failed join, resolve the item again and restore the original bytes
  only if the identity and replacement still match. Release the lookup after restoration. A failed write retains the
  lookup for retry. A stale stop for an earlier session cannot undo the next host's plan.

**Sides.** Presentation only. On a game client the client world's records take the tag; a hosted server world reads the
same resident records. A dedicated server keeps the game's records and refuses nothing (it shows no text). Items only:
perks and buffs have no resident-record text backend in kiln.content, so their rows are unavailable (service-older) and
their edits are refused by name, per mod, in `registry.json`.

**Joining.** Each client composes the installed GameStart texts locally. The existing registry boot handshake
compares version 1 text rows by stable item ID, slot and language for shared mods when both peers send registry
fingerprints and have the same shared mods and versions. Personal overlays are excluded. A different shared value
is a boot mismatch. No game address or localization tag crosses the connection. A peer without the registry
handshake skips this comparison. Server-only packs do not distribute translations to joining clients.

**Capabilities.** `registry.<registry>.game_texts`, one per registry whose entries take texts (items, perks, buffs), from
`Env::game_text_support` (`nc_registry_game_text_reason`): items require the verified build and its item identity mapping, client step and stop
callbacks, reflected 16-byte GUID fields for the name and description, and the loca hook; wrong-side on a dedicated server; the text hook's own reason when it is off.

**Evidence boundary.** Host tests drive the real `newcontent.cpp` code over a fake item map, fake reflection, a fake store
and the fake loca lookup (`tests/registry_game_text_test.cpp`): shared tags, languages, derivation collisions, a new
session, a handoff on another thread, no client world, an item the world lacks, refusals. Not shown without a game: the real
tooltip and inventory UI reading the swapped tag; whether the item search index shows the new name; joining
players' clients composing the same plan.

## J1 · `not-applicable` (reason 12)

`regmap/notread.json` (outside `regmap/common/`, so the common digest and every record stay as they are) lists exact
`<registry>.<field>` rows with the game executables (sha256) that have no reader of them, and the evidence. A row counts only
when the record of the running exe is verified, its exe is listed, and the field is unproven in both the common map and the
record (`RegMap::not_read_here`). `stage.cpp` then reports the field `not-applicable`; a registry rolls up to it only when
every field on that side is. Edits stay refused.

Listed: `items.fuel.burnTime` (server 26430253, client 26430625, server 27235125) and the five `movement.slide.*` fields
(26430253, 26430625). Rechecked statically for build 1321983 with `tools/registrygen/notread_scan.py`: the server's
`burnTime` readers are one-to-one with 26430253 (listed); the client's are not (29 to 31 sites; not listed); the slide
heuristic is not proof (not listed). A new game build is listed only after the scan or a trace shows it.

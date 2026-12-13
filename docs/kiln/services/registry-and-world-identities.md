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
- Kiln derives candidates from the item GUID, slot and attempt number. The client skips tags held by other items,
  definitions and prompts, and tags the game already resolves. It waits for a definitive answer before writing
  either slot. A failed write rolls back the other slot on the same item.
- `LocaRecord` and `LocaLookup` share a private lookup containing each slot's localized texts and original tag.
  If neither `en` nor `*` is available, an untranslated language uses that original tag. Withdrawal releases the
  lookup. A view already returned to the game stays valid for the process lifetime. Reapplying the same texts
  to the same tag reuses that backing.
- On replacement or client STOPPING, including a failed join, resolve the item again and restore the original bytes
  only if the identity and replacement still match. Release the lookup after restoration. A failed write retains the
  lookup for retry. A stale stop for an earlier session cannot undo the next host's plan.

**Sides.** Only the client world thread writes or restores tags. A hosted server can read the same resident
records. Switching the active content store to that server leaves client undo records intact. A dedicated server
checks the build and resolved item identity for the join comparison and leaves the game's tags alone.
Stock perks and buffs remain unavailable (`service-older`). The registry report names each refused mod.

**Joining.** Each client composes the installed GameStart texts locally. The existing registry boot handshake
compares version 1 text rows by stable item ID, slot and language for shared mods when both peers send registry
fingerprints and have the same shared mods and versions. Personal overlays are excluded. A different shared value
is a boot mismatch. No game address or localization tag crosses the connection. A peer without the registry
handshake skips this comparison. Server-only packs do not distribute translations to joining clients.

**Capabilities.** `registry.items.game_texts` requires a verified, write-qualified item mapping for this build,
the reflected item identity and at least one usable text slot, client step and stop callbacks, and both text hooks.
A read-only carry cannot authorize tag writes. The dedicated server reports `wrong-side`. Kiln checks each requested
slot before accepting an edit, including on a cached plan. Language-specific choices require the game language
selector. A lone `en` or `*` value works without it.

**Evidence boundary.** Host tests drive the real `newcontent.cpp` code over a fake item map, fake reflection, a fake store
and the two localization callbacks (`tests/registry_game_text_test.cpp`). They cover shared tags, languages,
collisions, failed joins, repeated sessions, a handoff on another thread and refusal paths. The real tooltip,
inventory, item search index and display on a joining client still need observation.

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

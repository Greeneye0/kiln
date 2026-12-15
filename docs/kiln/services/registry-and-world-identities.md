# Registry entry texts and no-reader evidence (since 0.2.0-dev.33.3)

See the [mod-author guide](../modding/registry-and-world-identities.md).

## F · one game entry's own texts

**Problem.** A game item's name and description are loca tags: a 16-byte GUID in the item's record, its tag id FNV-1a of
those bytes. Many items share one tag (every level of one ammo). Changing the tag's text renames all of them.

**Mechanism.** The registry IR's texts edit takes `"gameTexts": true` with an exact id (`registry/ir.cpp`: no glob, where or
traits). Composition keeps each game entry's texts per slot and language, the mod that shows each, and every mod that gave
one (`compose.h` `Result::game_texts`; a later mod's same slot and language is an Overridden line; kept plans carry them,
`plan_cache.cpp` `gameTexts`, compose version 3). At each start's live handoff (`stage_service.cpp` `hand_game_texts`) the
set goes to kiln.content (`newcontent.cpp` "game entries' own texts"):

- The handoff queues a plan, even on a live client thread. Only client Pre applies the plan. The world,
  session, live registry, item number, object GUID and slot must agree. A clone inherits the original tag.
- Kiln derives candidates from the item GUID, slot and attempt number. Before writing, the client checks all
  requested slots and excludes tags held by items, definitions, prompts or the game. It scans resident tags
  again after the last lookup callback. If a lookup is inconclusive or changes a claim, the client can retry
  on a later step. A failed write rolls back the other slot on that item.
- Kiln publishes the private lookup and stores undo information in the client world before writing each tag.
  `LocaRecord` and `LocaLookup` share that lookup. Missing translations fall back to the original tag after
  English and `*`. The game may keep a returned view for the process lifetime. Reapplying identical texts to
  the same tag reuses its backing.
- Each Pre rechecks active bindings. A lost identity or a changed slot retires both edits for the item.
  On replacement or matching client STOPPING, including a failed join, Kiln restores only bytes it still
  owns and releases the lookup after restoration. It retries a failed restore only in the same client session.
  On loss of the registry or final stop it discards every write address. An unresolved tag can then resolve
  only to the original game text and stays reserved until restart. A new edit over that tag is refused.
- The live handoff records accepted declarations in composition order. A code edit retains its submitting owner
  in memory. Cached callback turns bind to the current callback owner. Revocation drops that layer, reveals the
  earlier text and schedules the normal client restoration. File declarations remain part of GameStart until a
  restart. The historical report and boot digest stay fixed.

**Sides.** Only the client world thread writes or restores tags. A hosted server can read the same resident
records. Switching the active content store to that server leaves client undo records intact. A dedicated server
checks the build and resolved item identity for the join comparison and leaves the game's tags alone.
Stock perks and buffs remain unavailable (`service-older`). The registry report names mods refused at startup.
Later client refusals appear in the log and expire with that client session or a replacement plan.

**Managed names.** `game_item_text`, a size-checked addition to v4, reads an immutable snapshot keyed by item number
and slot. A client publishes only applied labels and drops them on retirement, identity loss or world stop. A dedicated
server publishes accepted labels without touching game memory. Kiln.Items consults that copy before shipped texts and
returns `DisplayNameSource.Mod` for a replacement name. The original tag and a clone inheriting it remain unchanged.

**Joining.** Each client composes the installed GameStart texts locally. The existing registry boot handshake
compares version 1 text rows by stable item ID, slot and language for shared mods when both peers send registry
fingerprints and have the same shared mods and versions. Personal overlays are excluded. A different shared value
is a boot mismatch. No game address or localization tag crosses the connection. A peer without the registry
handshake skips this comparison. A start that refuses a shared stock text edit sends no registry boot part, as for
any other refused shared edit. Examples are a client without its text hooks or language selector and a peer without
build proof. The other peer may have accepted the edit, so mod lists alone decide that join.

**Server-only translations.** The stage exports declarations from server-side mods. Content sync applies the same
`clients: kiln` filter as definitions, merges per language and attaches an optional `gameItemTexts` section under
`@definitions`. Clients validate the session and resolve each stable ID against the local verified item mapping.
Only the lower server layer changes. Local edits win for the same slot and language. A new snapshot replaces the
old one, an omitted section withdraws it, and leaving or losing the client world also withdraws it. A malformed or
stale snapshot cannot install any slots. The content receipt covers admission. A later world-thread refusal is
reported in the client log. Older clients ignore this optional section.

**Capabilities.** `registry.items.game_texts` requires a verified, write-qualified item mapping for this build,
including a match between the recorded and running item layouts. It also needs the usual content layouts,
verified item identity fields, at least one usable text slot, client step and stop callbacks, and both text hooks.
The capability describes process support. A particular item still has to pass the client checks.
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
every field on that side is. Edits stay refused. The core bundle installs the evidence on both sides,
and direct server deployment copies the same file. Without matching local evidence the ordinary refusal applies.

Listed: `items.fuel.burnTime` (server 26430253, client 26430625, server 27235125) and the five `movement.slide.*` fields
(26430253, 26430625). Rechecked statically for build 1321983 with `tools/registrygen/notread_scan.py`: the server's
`burnTime` readers are one-to-one with 26430253 (listed); the client's are not (29 to 31 sites; not listed); the slide
heuristic is not proof (not listed). A new game build is listed only after the scan or a trace shows it.

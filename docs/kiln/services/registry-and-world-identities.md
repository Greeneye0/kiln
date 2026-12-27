# Registry entry texts and no-reader evidence (since 0.2.0-dev.33.3)

See the [mod-author guide](../modding/registry-and-world-identities.md).

## F · one game entry's own texts

**Problem.** A stock item, perk or buff references its name and description by 16-byte loca GUIDs. The tag ID
is FNV-1a of those bytes. Changing a shared tag's text renames every entry using it.

**Mechanism.** The registry IR's texts edit takes `"gameTexts": true` with an exact id (`registry/ir.cpp`: no glob, where or
traits). Composition keeps each game entry's texts per slot and language, the mod that shows each, and every mod that gave
one (`compose.h` `Result::game_texts`; a later mod's same slot and language is an Overridden line; kept plans carry them,
`plan_cache.cpp` `gameTexts`, compose version 3). At each start's live handoff (`stage_service.cpp` `hand_game_texts`) the
set goes to kiln.content (`newcontent.cpp` "game entries' own texts"):

- The handoff queues a plan. Only client Pre applies it, after checking the session, world and live registry.
  Items match by number and object GUID. A perk's GUID must hash to its map key and the live map must point at
  that same resource. For buffs, Kiln checks the collection resource GUID, both ID-to-index maps and the
  `buffTypeId` in both records. A clone inherits the original tags. When a buff collection switches to Kiln's
  mirror, Kiln restores the source before transferring an edit to the verified copy.
- Kiln derives candidates from the registry, resource identity, buff ID where applicable, slot and attempt number.
  Before writing, the client checks all requested slots and excludes tags held by resident records,
  definitions, prompts or the game. It scans resident tags
  again after the last lookup callback. If a lookup is inconclusive or changes a claim, the client can retry
  on a later step. A failed write rolls back the other slot on that entry.
- Kiln publishes the private lookup and stores undo information in the client world before writing each tag.
  `LocaRecord` and `LocaLookup` share that lookup. Missing translations fall back to the original tag after
  English and `*`. The game may keep a returned view for the process lifetime. Reapplying identical texts to
  the same tag reuses its backing.
- Each Pre rechecks active bindings. A lost identity or a changed slot retires both edits for the entry.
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
checks the build and resolved entry identity for the join comparison and leaves the game's tags alone.
The registry report names mods refused at startup.
Later client refusals appear in the log and expire with that client session or a replacement plan.

**Managed names.** The size-checked v4 `game_item_text` reader uses selectors 0/1 for item name/description,
2/3 for perks and 4/5 for buffs. Selector 6 maps a private tag back to its source for caches populated after
the edit. A client publishes only applied labels and drops them on retirement, identity loss or world stop.
A dedicated server publishes accepted labels without touching game memory. A replacement name has source
`DisplayNameSource.Mod`. Other records sharing the tag and clones inheriting it keep their original text.

**Joining.** Each client composes the installed GameStart texts locally. The existing registry boot handshake
compares version 1 text rows by registry, stable entry ID, slot and language for shared mods when both peers send registry
fingerprints and have the same shared mods and versions. Personal overlays are excluded. A different shared value
is a boot mismatch. No game address or localization tag crosses the connection. A peer without the registry
handshake skips this comparison. A start that refuses a shared stock text edit sends no registry boot part, as for
any other refused shared edit. Examples are a client without its text hooks or language selector and a peer without
build proof. The other peer may have accepted the edit, so mod lists alone decide that join.

**Server-only translations.** The stage exports declarations from server-side mods. Content sync applies the same
`clients: kiln` filter as definitions and merges per language. Under `@definitions`, `gameItemTexts` retains
the original three-element item rows. `gameEntryTexts` carries `[registry, id, slot, texts]` for perks and buffs.
Clients validate both sections together and resolve each stable ID against their own verified mapping in the current session.
Only the lower server layer changes. Local edits win for the same slot and language. A new snapshot replaces the
old one, an omitted section withdraws it, and leaving or losing the client world also withdraws it. A malformed or
stale snapshot cannot install any slots. The content receipt covers admission. A later world-thread refusal is
reported in the client log. Older clients ignore unsupported optional sections.

**Capabilities.** `registry.items.game_texts`, `registry.perks.game_texts` and `registry.buffs.game_texts`
each require a verified, write-qualified mapping for this side and executable, including matching live and recorded
layouts. Buffs require the collection layout too. The client needs verified identity fields, at least one usable
text slot, client step and stop callbacks, and both text hooks. A particular entry still has to pass the client checks.
A read-only carry cannot authorize tag writes. The dedicated server reports `wrong-side`. Kiln checks each requested
slot before accepting an edit, including on a cached plan. Language-specific choices require the game language
selector. A lone `en` or `*` value works without it.

**Evidence boundary.** Hotfix 9 archives for client 27410447 and server 27410843 agree on the identities and
text references of 4,386 items, 372 perks and 278 buffs. The two executables agree on all four record layouts.
Host tests exercise the localization callbacks and registry writers over fixtures, including shared tags,
mirrored buffs, rollback, withdrawal and replacement. Tooltip, inventory, search, perk and buff UI behavior
and live join or reconnect still need observation.

## J1 · `not-applicable` (reason 12)

Since 0.2.0-dev.33.36 the fields that the game never reads are not refused any more. `regmap/common` marks them
`"read": "never"`: an edit is taken, changes nothing in the game, and `kiln.log` says once for each field
`registry: <registry>.<field>: edit accepted, but this game version does not read this field`. These are `movement.slide.*`,
`items.fuel.burnTime`, `perks.damage.wood`, `stone`, `metal` and `explosion`, `difficultyUi.durability` and
`worldRefreshTime`. For `fog.height.density` and `fog.height.extinction` at startup the warning ends differently:
`edit accepted, but this game version does not read the startup fog resource value (weather overwrites it every frame; use WorldLoad or live edits)`.
What follows is for a field that a build still has as unproven.

`regmap/notread.json` (outside `regmap/common/`, so the common digest and every record stay as they are) lists exact
`<registry>.<field>` rows with the game executables (sha256) that have no reader of them, and the evidence. A row counts only
when the record of the running exe is verified, its exe is listed, and the field is unproven in both the common map and the
record (`RegMap::not_read_here`). `stage.cpp` then reports the field `not-applicable`; a registry rolls up to it only when
every field on that side is. Edits stay refused. The core bundle installs the evidence on both sides,
and direct server deployment copies the same file. Without matching local evidence the ordinary refusal applies.

Listed: `items.fuel.burnTime` (server 26430253, client 26430625, server 27235125, server 27410843, client 27410447), the five
`movement.slide.*` fields (26430253, 26430625, 27410843, 27410447), `perks.damage` wood, stone, metal and explosion (server 27410843,
client 27410447), `perks.damage.healing` (server 27410843 only: the client's tooltip shows it) and `difficultyUi.durability` and `.worldRefreshTime` (client 27410447). Rechecked
statically for build 1321983 with `tools/registrygen/notread_scan.py`: the server's
`burnTime` readers are one-to-one with 26430253 (listed); the client's are not (29 to 31 sites; not listed); the slide
heuristic is not proof (not listed). For build 1326332 every reader was traced (docs/re/players.md, content.md section 11, creatures.md
section 16, world-settings.md). `movement.slope.steepFloor` is not listed: the game reads it. A new game build is listed only after a trace shows it.

The capability row of a refused field reads `<registry>.<field>: <reason>; edits stay refused; applies: <when>`. The reason is the
build record's own (`RegMap::row_reason`, the words of the refusal itself), or a general one when the record has none.

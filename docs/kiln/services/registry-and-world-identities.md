# Registry entry texts, no-reader evidence and villager identities (dev.33 F, J1, K)

Design notes and evidence boundaries of three building blocks. Mod-author guide:
[modding/registry-and-world-identities.md](../modding/registry-and-world-identities.md).

## F · one game entry's own texts

**Problem.** A game item's name and description are loca tags: a 16-byte GUID in the item's record, its tag id FNV-1a of
those bytes. Many items share one tag (every level of one ammo). Changing the tag's text renames all of them.

**Mechanism.** The registry IR's texts edit takes `"gameTexts": true` with an exact id (`registry/ir.cpp`: no glob, where or
traits). Composition keeps each game entry's texts per slot and language, the mod that shows each, and every mod that gave
one (`compose.h` `Result::game_texts`; a later mod's same slot and language is an Overridden line; kept plans carry them,
`plan_cache.cpp` `gameTexts`, compose version 3). At each start's live handoff (`stage_service.cpp` `hand_game_texts`) the
set goes to kiln.content (`newcontent.cpp` "game entries' own texts"):

- the client world's sync gives the item's record a **Kiln tag of its own** for that slot: a content-store layer (owner
  `registry:game-texts`) over the record's 16 tag bytes, so the game's bytes come back when the layer goes (a new set, the
  world's end, Kiln's exit);
- the Kiln tag is derived from the item's own GUID, the slot and an attempt number (the same on every client and start). A
  derivation Kiln already answers for something else, that another item holds, or that the game's own table knows (asked on
  the main thread) is skipped for the next one;
- the tag's texts go through the loca hook as an added item's do (`set_texts`), and the tag stands in for the record's
  original tag (`set_text_fallback`), so a text with neither `en` nor `*` shows the game's own in the languages it lacks;
- game memory is written only on the client world's own thread (its next sync, or at once when the handoff runs there),
  or at once when no client world exists;
- a changed set drops the owner's layers; after the flush gives the records their tags back, the texts of tags no row names
  any more go (`drop_texts`), so a record never names a tag with no text.

**Sides.** Presentation only. On a game client the client world's records take the layer; a hosted server world reads the
same resident records. A dedicated server keeps the game's records and refuses nothing (it shows no text). Items only:
perks and buffs have no resident-record text backend in kiln.content, so their rows are unavailable (service-older) and
their edits are refused by name, per mod, in `registry.json`.

**Capabilities.** `registry.<registry>.game_texts`, one per registry whose entries take texts (items, perks, buffs), from
`Env::game_text_support` (`nc_registry_game_text_reason`): items available on a client with `layouts()`, 16-byte name and
description fields and the loca hook; wrong-side on a dedicated server; the text hook's own reason when it is off.

**Evidence boundary.** Host tests drive the real `newcontent.cpp` code over a fake item map, fake reflection, a fake store
and the fake loca lookup (`tests/registry_game_text_test.cpp`): shared tags, languages, derivation collisions, a new
session, a handoff on another thread, no client world, an item the world lacks, refusals. Not shown without a game: the real
tooltip, Survivors page and inventory UI reading the swapped tag; whether the item search index shows the new name; joining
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

## K · villager instances

**Finding.** The game keeps one NPC entity per NpcId (`unique_npc_spawns`, both executables), and an NpcId is FNV-1a of
the NPC template's GUID (`docs/re/npc-roster.md`). NPC templates and the roster are resources read once per process
(`docs/kiln/services/npcs.md`, "Changes need a restart"). A copy spawned from its survivor's template shares the survivor's
NpcId, and the game removes one of the two. An independent copy therefore needs a template of its own, which exists only
if it was defined before the world loaded: a restart per new copy, a durable per-copy record, a per-copy definition made at
the registry boundary before restore, and a lab qualification of identity, interaction, saves and joining clients. None of
that is built or proven.

**What ships.** `VillagerInstances` (`Kiln.Quests`): `Place`, `List`, `Remove`, `VillagerInstance` and
`VillagerInstanceResult` with never-empty display names. kiln.quests reports `npcs.instances` unavailable (policy) with the
reason above (`roster.cpp` `roster_ready`); every call throws `KilnUnavailableException` before anything is written. No
Kiln count, quota or survivor list.

**Remaining work to make it real.** A versioned world record per instance (owning mod, permanent id, source, home, range,
lifecycle revision, removal tombstone); per-instance templates derived from the source before the world's restore; a live
path for creation and removal that never aliases a stock roster key, bed or progression; `npcs.expanded_roster` and
`quests/NpcRegistrySetUnlocks` isolation for roster-backed copies; and the lab cases: two copies and the original, homes
and ranges, reload, interrupted create and remove, mod disable and re-enable, two worlds, a late joiner.

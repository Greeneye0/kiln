/* SPDX-License-Identifier: MIT
 * kiln.internal.resource_rules v1: a resource whose fields Kiln.Api's Overrides change (ReflectedResource.Set) keeps the values
 * of kiln.content's data rules. Kiln-internal (docs/kiln/services/README.md "Kiln-internal tables"): NOT a public ABI, never in
 * native/core/abi, kiln-abi or the SDK; it may change between Kiln builds. Published by kiln-content.dll
 * (native/services/content/resource_rules.cpp) for two readers: Kiln.Api's Overrides, through the managed host's KilnApi
 * (native/core/src/api.cpp, api_service_managed_host), and kiln.assets' Gate override that names another asset of the same kind
 * (native/services/assets/gate_binder.cpp, through copy). Both check header.version for an exact match and header.size, and
 * without the table keep their earlier path (Overrides: ResourceCopy, a copy of the served bytes; the Gate: the source's served
 * bytes as they are).
 *
 * Why: the game asks for a resource once per world and keeps the pointer, and a data rule writes into that block (its "home"). A
 * field edit is written there too, so kiln.content does both: an edit made before the world started lies under the rules, one made
 * while the world runs over them, and when the world ends the rules go and every edit counts as made before the next one, so the
 * next world applies each rule once (docs/kiln/services/gamedata.md "Field edits and data rules on one resource"). Nothing is put
 * in kiln.assets for it. The exception is an override another mod put while this world runs: the game holds what was served before
 * it, so an edit made on it is served at another address, composed in the same order (a list a rule moved out of the resource is
 * copied behind it, its offset corrected) and composed again when a rule changes.
 *
 * Threads: any. put and remove take kiln.content's store lock; read and copy take only leaf locks (they may be called under
 * another service's lock, as the Gate's write is). Lock order: kiln.content's store lock comes before Overrides' own lock (a pack
 * section's code, kiln.gamedata register_section, runs under the store lock and may call Overrides), so Overrides takes it with
 * hold() or try_hold() before its own and lets it go with release() (put and remove then take it again, recursively). A mod's own
 * code may run under Overrides' lock (an Overrides.Claim's apply or restore) and take the store lock too (a Content write), so
 * Overrides never waits for one of the two while it holds the other, except while held() says kiln.content's code holds the store
 * lock on this thread, and inside an apply or restore, where a field change waits for the store lock (try_hold) only while no
 * thread that holds it waits for Overrides' lock, and is refused otherwise (Kiln.Api's Overrides.cs). The lock is taken as a read
 * takes it: the Gate's Content writes that wait on the thread (code_frontend.h) are not landed by hold, put or remove. `why`
 * (optional, NUL-terminated, cut to why_cap) says what went wrong.
 */
#ifndef KILN_RESOURCE_RULES_H
#define KILN_RESOURCE_RULES_H
#include <stddef.h>
#include <stdint.h>

#include "kiln_api.h"
#include "services/kiln_assets.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_RESOURCE_RULES_SERVICE "kiln.internal.resource_rules"
#define KILN_RESOURCE_RULES_VERSION 1u

/* One field edit: `size` bytes at `offset` of the bytes read() gave. `id` is the edit's own number (Overrides' claim
 * sequence): an edit keeps the place it took when it was first put, under the rules (put while no world runs) or over them
 * (put while one runs), for as long as its number is put again, a remove with KILN_RESOURCE_RULES_FORGET between included; every
 * edit counts as made before the next world once a world ends. */
typedef struct KilnResourceEdit { /* 24 bytes, align 8 */
    uint64_t id;
    uint32_t offset;
    uint32_t size;
    const uint8_t* bytes;
} KilnResourceEdit;

/* remove() flags */
enum {
    KILN_RESOURCE_RULES_FORGET = 1 /* drop the record now (the resource's mod registered it again: Overrides.Rebase) */
};

typedef struct KilnResourceRulesApi {
    KilnServiceHeader header; /* size, version */
    /* read: the bytes of `key` without what data rules changed in them, every list, text, optional and variant they refer
     *   to inside them (one a rule moved out comes back as it was; one that lies outside anyway is copied behind them, its
     *   offset corrected). A resource with a record: its bytes without rules with every edit in. out_len is set even when
     *   capacity is too small (KILN_ERR_BUFFER_TOO_SMALL). KILN_ERR_NOT_FOUND: not served. KILN_ERR_UNAVAILABLE: kiln.content
     *   can't compose this resource (kiln.assets or the type's reflection is missing): keep the earlier path.
     *   KILN_ERR_INVALID_ARGUMENT: a list outside could not be read; `why` names it. */
    KilnResult(KILN_CALL* read)(const KilnAssetKey* key, void* buffer, size_t capacity, size_t* out_len, char* why, size_t why_cap);
    /* put: makes the resource (`original`: what read gave) hold `edits` beside the rules' values, for `owner`, and keeps the
     *   record until remove(). Every edit of the resource is passed each time (several mods' fields: one owner puts them); only
     *   those that changed are written. In place, or as an override of `owner`'s (KILN_ASSET_PUT_OVERRIDE; Why, above).
     *   KILN_OK: the game gets the edited bytes.
     *   KILN_ERR_NOT_FOUND: the resource is not served. KILN_ERR_UNAVAILABLE: as for read, or the process exits.
     *   KILN_ERR_INVALID_ARGUMENT: refused, nothing changed: an edit lies in a list a data rule replaced, a rule's list can't be
     *   read (`why` names the list), or an edit is new and the game is served another block than the one the edits lie in.
     *   KILN_ERR_INTERNAL: the game's memory did not take a write (the block is as it was), or kiln.assets did not take the
     *   override or serves another owner's bytes (`why` says). */
    KilnResult(KILN_CALL* put)(KilnOwner owner, const KilnAssetKey* key, const void* original, size_t len, const KilnResourceEdit* edits,
                               size_t count, char* why, size_t why_cap);
    /* remove: `owner` holds no edit of `key` any more. In place: each edited byte gets the rule's value back, or the game's, also
     *   under another mod's override that came while the world runs (the game's registries still hold the block under it).
     *   Served as an override: while a world runs and the rules lie on one of these puts, the resource is served without edits
     *   and with the rules until that world ends, then the override goes; else it goes now. FORGET: now in any case. */
    KilnResult(KILN_CALL* remove)(KilnOwner owner, const KilnAssetKey* key, uint32_t flags);
    /* copy: what `key` serves now, the data rules' values and every edit in (what a copy of the served bytes held before 1.0:
     *   the Gate's override that names another asset copies what that asset serves at that moment, a clone's own fields
     *   included), each list, text, optional and variant they refer to outside them read where it lies and put behind them, its
     *   offset corrected, so the copy reads right at any address. Results as for read. */
    KilnResult(KILN_CALL* copy)(const KilnAssetKey* key, void* buffer, size_t capacity, size_t* out_len, char* why, size_t why_cap);
    /* hold: takes kiln.content's store lock (recursive) on this thread; release: lets it go, on the same thread, once per hold
     *   or try_hold that gave 1. Overrides holds it around every change it puts through put or remove, before its own lock
     *   (Threads, above). */
    void(KILN_CALL* hold)(void);
    void(KILN_CALL* release)(void);
    /* try_hold: as hold when the lock is free or this thread holds it (1), else 0 at once. held: 1 when this thread holds the
     *   store lock (kiln.content runs a pack section's code under it, or a hold), else 0. */
    int(KILN_CALL* try_hold)(void);
    int(KILN_CALL* held)(void);
} KilnResourceRulesApi;

#ifdef __cplusplus
}
#endif
#endif

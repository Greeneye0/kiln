/* SPDX-License-Identifier: MIT
 * kiln.internal.resource_rules v1: a resource whose fields Kiln.Api's Overrides change (ReflectedResource.Set) keeps the values
 * of kiln.content's data rules. Kiln-internal (docs/kiln/services/README.md "Kiln-internal tables"): NOT a public ABI, never in
 * native/core/abi, kiln-abi or the SDK; it may change between Kiln builds. Published by kiln-content.dll
 * (native/services/content/resource_rules.cpp) for two readers: Kiln.Api's Overrides, through the managed host's KilnApi
 * (native/core/src/api.cpp, api_service_managed_host), and kiln.assets' Gate override that names another asset of the same kind
 * (native/services/assets/gate_binder.cpp). Both check header.version for an exact match and header.size, and without the table
 * keep their earlier path (Overrides: ResourceCopy, a copy of the served bytes; the Gate: the source's served bytes as they are).
 *
 * Why: a data rule writes into the block the game was served when the world's registries were listed (its "home"). A field edit
 * is served at another address, so kiln.content composes it: the bytes without rules, then the edits made before the world
 * started, then the rules' current values (a list a rule moved out of the resource is copied behind it, its offset corrected),
 * then the edits made while the world runs. It composes again when a rule changes, and puts the bytes without rules, with every
 * edit, when the world ends, so the next world applies each rule once (docs/kiln/services/gamedata.md "Field edits and data
 * rules on one resource").
 *
 * Threads: any. put and remove take kiln.content's store lock; read takes only leaf locks (it may be called under another
 * service's lock, as the Gate's write is). `why` (optional, NUL-terminated, cut to why_cap) says what went wrong.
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
 * (put while one runs), for as long as its number is put again; every edit counts as made before the next world once a world
 * ends. */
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
    /* put: serves `original` (what read gave) with `edits` in and the rules' current values, for `owner` (an override,
     *   KILN_ASSET_PUT_OVERRIDE), and keeps the record that follows the rules until remove(). Every edit of the resource is
     *   passed each time (several mods' fields: one owner composes them). KILN_OK: the game gets the composed bytes.
     *   KILN_ERR_NOT_FOUND: the resource is not served. KILN_ERR_UNAVAILABLE: as for read. KILN_ERR_INVALID_ARGUMENT: refused,
     *   nothing changed: an edit lies in a list a data rule replaced, or a rule's list can't be read (`why` names the list).
     *   KILN_ERR_INTERNAL: kiln.assets did not take it or serves another owner's bytes (`why` says). */
    KilnResult(KILN_CALL* put)(KilnOwner owner, const KilnAssetKey* key, const void* original, size_t len, const KilnResourceEdit* edits,
                               size_t count, char* why, size_t why_cap);
    /* remove: `owner` holds no edit of `key` any more. While a world runs and the rules lie on one of these puts, the resource
     *   is served without edits and with the rules until that world ends, then the override goes; else it goes now. FORGET:
     *   now in any case. */
    KilnResult(KILN_CALL* remove)(KilnOwner owner, const KilnAssetKey* key, uint32_t flags);
} KilnResourceRulesApi;

#ifdef __cplusplus
}
#endif
#endif

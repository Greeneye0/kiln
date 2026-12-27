/* SPDX-License-Identifier: MIT */
/*
 * kiln.resource_copies v1 (since mod API 0.2.80 (0.2.0-dev.33.37)): the read side of boot resource copies (blocks files "resourceCopies",
 * ResourceCopyBlock in Mod.OnBoot). Published by kiln-content.dll (gamedata_bootpatch.cpp, resource_copy.hpp).
 * Docs: docs/kiln/modding/resource-patches.md, "Resource copies".
 *
 * A mod asks Kiln at boot to copy a game resource (such as a keen::VfxResource), apply the same operations a resource
 * patch takes, and serve the result under a new GUID of the mod's own while leaving the original untouched. If a field
 * moved after a game update, Kiln logs a warning and serves the plain unmodified base resource under the new GUID so
 * the copy is never broken.
 *
 * state() answers this process's copies as JSON (NUL-terminated):
 *   {"applied": true|false,
 *    "copies": [
 *      {"mod": "<mod id>", "name": "<key>", "guid": "<copy GUID>", "base": "<base GUID>",
 *       "type": "<qualified type name>", "part": 0, "personal": false,
 *       "served": true|false, "allFieldsFit": true|false, "fallback": true|false, "clientOnly": true|false,
 *       "changes": 2, "dataBytes": 4096, "warning": "...", "error": "..."}
 *    ],
 *    "planned": [{"mod": "<mod id>", "name": "<key>", "guid": "<copy GUID>", "type": "<qualified type name>"}]}
 * "planned" is there only while "applied" is false: the copies of the published boot generation, which are made when the
 * game's resources are up. Mods load before that and may ask for a copy's GUID then.
 * Returns KILN_ERR_BUFFER_TOO_SMALL (with *out_len the length without the NUL) when cap is too small.
 *
 * Threads: any thread (copied under kiln.content's mutex; no game memory read).
 */
#ifndef KILN_RESOURCE_COPIES_H
#define KILN_RESOURCE_COPIES_H

#include "../kiln_api.h"

#ifdef __cplusplus
extern "C" {
#endif

#define KILN_RESOURCE_COPIES_SERVICE "kiln.resource_copies"
#define KILN_RESOURCE_COPIES_VERSION 1

typedef struct KilnResourceCopiesApi {
    KilnServiceHeader header;
    KilnResult(KILN_CALL* state)(char* json, size_t cap, size_t* out_len);
} KilnResourceCopiesApi;

#ifdef __cplusplus
}
static_assert(sizeof(KilnServiceHeader) == 8, "kiln_resource_copies.h: KilnServiceHeader layout");
static_assert(offsetof(KilnResourceCopiesApi, state) == 8, "kiln_resource_copies.h: v1 layout");
static_assert(sizeof(KilnResourceCopiesApi) == 8 + sizeof(void*), "kiln_resource_copies.h: v1 size");
#endif
#endif

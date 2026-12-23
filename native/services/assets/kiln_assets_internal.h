/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): checked with the build stamp, never an ABI promise.
 *
 * kiln.internal.assets v1 (0.2.0-dev.32 round 3, review of G12): what kiln.content asks kiln.assets beside the public table
 * (kiln_assets.h registry_json). registry_generation(): the asset registry's generation, which moves with every change of a
 * layer (a registration, a removal, a binding, a revoke); kiln.content reads it from its tick, at most every 2 s, and writes
 * registry.json's "assets" member again when the file has an older one (registry/assets_section.h). Any thread, lock-free.
 * Resolved only through the KilnApi of kiln/services DLLs of this build (the core's kiln.internal. name rule, api.cpp) and the
 * managed host's (Kiln.Audio asks for sound_take).
 *
 * carry_now(data, offset, length) (appended in 0.2.0-dev.32.14; check header.size): when `data` is the start of a served
 * copy kiln.assets keeps in step with the game's own (kiln_assets.h KILN_ASSET_PUT_GAME_LAYOUT), carries the game copy's
 * changes in [offset, offset + length) into it now, as its 250 ms pass would (Kiln's words keep Kiln's value), and answers
 * 1; else 0 and nothing happens. For a reader about to use a range of a resource that another writer may have just changed
 * (kiln.players' 32-bit KnowledgePoints sum asks for the reward table before it adds, so the game's join check sees a value
 * written just before it). Only the numeric scalars kiln.assets carries are carried (kiln_assets.h); the range is read in
 * chunks of at most 64 KiB, each under one short hold of the carry lock (never behind a whole pass); a chunk of at most 4 KiB
 * is read on the stack. 0 also while carrying is paused (a world stopping, the exit). Any thread; never throws.
 *
 * carry_scalars(data, offset, length, stride, count) (appended in 0.2.0-dev.32.14; check header.size): when `data` is the start
 * of such a served copy, declares [offset + i * stride, offset + i * stride + length) for i < count numeric scalars of the
 * resource, kept for the key while the process runs, and answers 1; else 0. They are carried only when kiln.types has no map
 * of the resource's type (no type information for it); with one, only the map's scalars are carried. A Kiln service that
 * knows a resource's layout from its own names declares what it reads (kiln.players: the knowledge rewards' amounts). Any
 * thread; never throws.
 *
 * sound_take(sound_guid) (appended in 0.2.0-dev.33.27; check header.size): what kiln.assets knows of the streamed blob of a
 * SoundResource it serves, KILN_ASSETS_SOUND_*. UNKNOWN: no sound Kiln serves a blob for (a game sound, a take of 1 s or
 * less), a start where Kiln cannot see the game's reads (the content file on disk), or a sound a reload gave other bytes after
 * its earlier ones were read (the game may play those). UNREAD: no read since the start: it cannot have been heard. Any thread.
 *
 * resource_late(key) (appended for 1.0; check header.size): 1 when what `key` serves is an override that was put while the worlds
 * that run now were already running, else 0. The game's registries ask for a resource once per world and keep the pointer, so in
 * this world they hold what was served before it. kiln.content writes a field edit into the served block when this says 0, and
 * serves an edited copy when it says 1 (resource_rules.cpp). Any thread, lock-free; never throws.
 *
 * resource_block(key, data, length) (appended for 1.0; check header.size): whose the block [data, data + length) is,
 * KILN_ASSETS_BLOCK_*. GAME: the game's own copy of `key` lies there now, whatever override is served over it. KILN: it is what
 * Kiln serves for `key`; Kiln never frees such a block, so it stays readable and writable after another one is served. NONE: neither.
 * kiln.content asks before it takes a field edit out of a block that is not the served one any more. Any thread; never throws.
 */
#pragma once
#include <stddef.h>
#include <stdint.h>

#include "kiln_api.h"
#include "services/kiln_assets.h"

#define KILN_ASSETS_INTERNAL_SERVICE "kiln.internal.assets"
#define KILN_ASSETS_INTERNAL_VERSION 1u

#define KILN_ASSETS_SOUND_UNKNOWN 0u
#define KILN_ASSETS_SOUND_UNREAD 1u
#define KILN_ASSETS_SOUND_READ 2u
#define KILN_ASSETS_SOUND_REFUSED 3u /* the game will refuse its bytes (kiln.log says why) */

#define KILN_ASSETS_BLOCK_NONE 0u
#define KILN_ASSETS_BLOCK_GAME 1u
#define KILN_ASSETS_BLOCK_KILN 2u

#ifdef __cplusplus
extern "C" {
#endif

typedef struct KilnAssetsInternalApi {
    KilnServiceHeader header;                       /* { sizeof(KilnAssetsInternalApi), KILN_ASSETS_INTERNAL_VERSION } */
    uint64_t(KILN_CALL* registry_generation)(void); /* 0: no registry */
    uint32_t(KILN_CALL* carry_now)(const void* data, size_t offset, size_t length); /* 0.2.0-dev.32.14 */
    uint32_t(KILN_CALL* carry_scalars)(const void* data, size_t offset, size_t length, size_t stride, size_t count); /* 0.2.0-dev.32.14 */
    uint32_t(KILN_CALL* sound_take)(const uint8_t* sound_guid); /* 16 bytes; 0.2.0-dev.33.27 */
    uint32_t(KILN_CALL* resource_late)(const KilnAssetKey* key); /* 1.0 */
    uint32_t(KILN_CALL* resource_block)(const KilnAssetKey* key, const void* data, size_t length); /* 1.0 */
} KilnAssetsInternalApi;

#ifdef __cplusplus
}
#endif

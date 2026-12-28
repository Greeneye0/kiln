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
 * composed_by(key, mods, again) (appended in 0.2.0-dev.33.33; check header.size): a Kiln service that reads a served resource,
 * changes it and puts it back says, right before that put and on its thread, whose changes the copy holds (mod ids, ", "
 * between them): kiln.log names them when the copy goes with the mod's copy it was made from, or a mod's later whole copy
 * covers it. KILN_ASSETS_AGAIN_*: when the service makes the changes again. Unsaid: the owner's mod, else the service. Never throws.
 *
 * serves(owner, key) (appended in 0.2.0-dev.33.33; check header.size): 1 while what the game gets for `key` is the copy this
 * owner put. 0: it put none, a later copy covers it, or it went with the copy it was made from. A service that keeps what it
 * read for its next build asks first: after a 1, its next put on this thread without a new read replaces that copy where it
 * stands. Not a read (kiln_assets.h KILN_ASSET_PUT_GAME_LAYOUT): the next put compares as before.
 * Any thread; takes the store's lock; never throws.
 *
 * registry_entry(key, out, cap, out_len) (appended in 0.2.0-dev.33.33; check header.size): registry_json's entry of one
 * resource alone, built from that key's registrations (registry_json builds, and its reader parses, every entry of every mod).
 * As registry_json: *out_len without the 0 at the end, KILN_ERR_BUFFER_TOO_SMALL when cap is not above it. KILN_ERR_NOT_FOUND:
 * no owner has a layer of the key, the game's own is served. Any thread; takes the store's lock.
 *
 * memory(out, cap, out_len) (appended in 0.2.0-dev.33.35; check header.size): the copies Kiln keeps of what it serves, for the host's
 * memory line, as JSON: {"cooked":N,"effects":N,"mods":[["<mod id>",cooked,effects],...]}, bytes. "effects" are
 * kiln.vfx's, "cooked" everything else; a copy two entries share counts once; Kiln's own count in the totals only. Buffer
 * protocol of registry_entry. Any thread; takes the store's lock; never throws.
 *
 * model_mods(debug_name, out, cap, out_len) (appended in 0.2.0-dev.33.35; check header.size): the mods that registered a RenderModel
 * whose debugName is `debug_name` (what the game's log calls a model), their ids joined with ", "; "" when none did. Buffer
 * protocol of registry_entry. Any thread; takes the store's lock; never throws.
 *
 * blob_for(owner, mod, hash) (appended in 0.2.0-dev.33.35; check header.size): the blob `owner` serves under `hash`
 * (blob_override) was made for `mod`: kiln.vfx says whose effect each of its files is, for memory's account. It changes
 * nothing about what is served. An unknown owner or hash, or an empty mod, does nothing. Any thread; takes the store's
 * lock; never throws.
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
 *
 * on_windy_model(fn, user) (appended in 0.2.0-dev.33.42; check header.size): fn is called once, when a mod has registered a RenderModel with a
 * swinging line that has a wind (../line_wind_format.h): at once when one is there already, else on the thread that registers it, with none of the
 * store's locks held. A null fn takes it back; a call that is running then still ends. Any thread; never throws.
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

#define KILN_ASSETS_AGAIN_NEXT_START 0u
#define KILN_ASSETS_AGAIN_NEXT_WORLD 1u

#ifdef __cplusplus
extern "C" {
#endif

typedef struct KilnAssetsInternalApi {
    KilnServiceHeader header;                       /* { sizeof(KilnAssetsInternalApi), KILN_ASSETS_INTERNAL_VERSION } */
    uint64_t(KILN_CALL* registry_generation)(void); /* 0: no registry */
    uint32_t(KILN_CALL* carry_now)(const void* data, size_t offset, size_t length); /* 0.2.0-dev.32.14 */
    uint32_t(KILN_CALL* carry_scalars)(const void* data, size_t offset, size_t length, size_t stride, size_t count); /* 0.2.0-dev.32.14 */
    uint32_t(KILN_CALL* sound_take)(const uint8_t* sound_guid); /* 16 bytes; 0.2.0-dev.33.27 */
    void(KILN_CALL* composed_by)(const KilnAssetKey* key, KilnStr mods, uint32_t again); /* KILN_ASSETS_AGAIN_*; 0.2.0-dev.33.33 */
    uint32_t(KILN_CALL* serves)(KilnOwner owner, const KilnAssetKey* key); /* 0.2.0-dev.33.33 */
    KilnResult(KILN_CALL* registry_entry)(const KilnAssetKey* key, char* out, size_t cap, size_t* out_len); /* 0.2.0-dev.33.33 */
    KilnResult(KILN_CALL* memory)(char* out, size_t cap, size_t* out_len);                     /* 0.2.0-dev.33.35 */
    KilnResult(KILN_CALL* model_mods)(KilnStr debug_name, char* out, size_t cap, size_t* out_len); /* 0.2.0-dev.33.35 */
    void(KILN_CALL* blob_for)(KilnOwner owner, KilnStr mod, const KilnContentHash* hash);      /* 0.2.0-dev.33.35 */
    uint32_t(KILN_CALL* resource_late)(const KilnAssetKey* key); /* 1.0 */
    uint32_t(KILN_CALL* resource_block)(const KilnAssetKey* key, const void* data, size_t length); /* 1.0 */
    /* 1.0 (resource copies): reserve VFX table room for `extra_vfx` boot-copied keen::VfxResources before resources-ready
     * starts (calls kiln.vfx's room request if held + extra_vfx exceeds capacity). Returns capacity in force. */
    uint32_t(KILN_CALL* vfx_need_room)(uint32_t extra_vfx);
    /* 1.0 (resource copies): report a served boot-copied keen::VfxResource's gpuResourceData size to kiln.vfx's effect data
     * store (buffered until kiln.vfx registers its sink, or delivered immediately). */
    void(KILN_CALL* vfx_data_notify)(KilnStr mod, KilnStr id, uint32_t bytes);
    void(KILN_CALL* vfx_set_data_sink)(void(KILN_CALL* fn)(KilnStr mod, KilnStr id, uint32_t bytes, void* user), void* user);
    void(KILN_CALL* on_windy_model)(void(KILN_CALL* fn)(void* user), void* user); /* 0.2.0-dev.33.42 */
} KilnAssetsInternalApi;

#ifdef __cplusplus
}
#endif

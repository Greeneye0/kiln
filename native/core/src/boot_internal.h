/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): never an ABI promise.
 *
 * kiln.internal.boot v1: this boot's identity (bootId), for Kiln.Host to stamp into kiln/state/mods.json, and
 * (appended, 0.2.0-dev.33.23) the copy of a loaded world for Kiln.Content, and (appended, 0.2.0-dev.33.36) a call after the late DLLs.
 *  - resolved only through the managed host's KilnApi (api_service_managed_host, api.cpp). The plugin, service
 *    and public views never resolve it, and nobody publishes the name;
 *  - boot_id(): the hex bootId already assigned in boot.cpp for this run (before clr::boot and write_boot_json),
 *    or empty when system random sources failed; never changes during the process.
 *    Any thread; never blocks;
 *  - copy_world(): copies one loaded world and Kiln's records of it into <game>/kiln/backups/new-build before the game
 *    saves it without mod content it was saved with (save_backup.h run_world). `request` is UTF-8 JSON: {"world": "<id>",
 *    "revision": n, "worldUnix": n, "file": "<the world file>", "note": "...", "missing": ["mod:name", ...], "unknown": bool}; an empty
 *    "world": which one it is could not be told; the core reads it and its revision from the file. Such a world, and one with
 *    "unknown": true, is copied only if Kiln's record of that save holds things from mods. The answer, UTF-8 JSON with a closing
 *    NUL: {"outcome": "made" | "done" | "nothing" | "off" | "too-big" | "no-room" | "failed", "folder", "files", "bytes", "reason", "ms"}.
 *    BUFFER_TOO_SMALL: `len` is what it needs, and the copy is made (asked again, the answer is "done"). Any thread but
 *    the tick's: it reads and writes files until the copy is complete. Check the header's size: an older core's table
 *    ends before it.
 *  - after_late(): for work of Kiln.Host's own that should not start while a chain.ini [late] DLL, another author's loader,
 *    starts. KILN_OK: `fn(user)` is called once, on the boot's thread, when the last of them has been loaded or refused.
 *    KILN_ERR_UNAVAILABLE: there is no such DLL in this start, or they are loaded; nothing will be called. One caller, on the
 *    boot's thread. Check the header's size, as for copy_world().
 */
#pragma once
#include <cstddef>
#include <cstdint>

#include "kiln_api.h"

#define KILN_BOOT_INTERNAL_SERVICE "kiln.internal.boot"
#define KILN_BOOT_INTERNAL_VERSION 1u

extern "C" {

typedef struct KilnBootInternalApi {
    KilnServiceHeader header; /* { sizeof(KilnBootInternalApi), KILN_BOOT_INTERNAL_VERSION } */
    KilnStr(KILN_CALL* boot_id)(void);
    KilnResult(KILN_CALL* copy_world)(KilnStr request, char* out, size_t cap, size_t* len); /* since 0.2.0-dev.33.23 */
    KilnResult(KILN_CALL* after_late)(void(KILN_CALL* fn)(void* user), void* user);         /* since 0.2.0-dev.33.36 */
} KilnBootInternalApi;

}  // extern "C"

static_assert(sizeof(KilnBootInternalApi) == 32 && offsetof(KilnBootInternalApi, boot_id) == 8 &&
                  offsetof(KilnBootInternalApi, copy_world) == 16 && offsetof(KilnBootInternalApi, after_late) == 24,
              "kiln.internal.boot v1 (Kiln-internal; not an ABI promise)");

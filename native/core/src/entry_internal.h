/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): checked with the build stamp, never an ABI promise.
 *
 * kiln.internal.entry v1: one call right before the game's own code runs, for Kiln's own services.
 *
 * The game makes its task system about 60 ms after its entry point, its renderer seconds later and reads its resources after
 * that; the registry stage and everything a mod sees come later still. What a start is made with has to be settled before.
 * The one moment for it is the end of the core's boot: every service is up, native boot mods and Kiln.Host have run (the load
 * order, a boot generation's exclusions, the content files of the enabled mods), and nothing of the game has.
 *  - before(owner, fn, user): fn(user) is called once, on the game's main thread, still inside the core's boot, after every
 *    mod's early code and before the game's entry point. In the order of the calls to before(). KILN_ERR_UNAVAILABLE once
 *    that moment has passed; never called in safe idle, in a start without mods or when the owner is gone by then.
 *  - a fault in fn is caught, logged with the owner's name, and the next one runs.
 *  - it holds up the start of the game: read what is needed and return. fn may install hooks (kiln.gate.functions, kiln.hooks).
 *  - resolved only through the services' KilnApi (the core's kiln.internal. name rule, api.cpp); nobody publishes the name.
 */
#pragma once
#include <cstddef>
#include <cstdint>

#include "kiln_api.h"

#define KILN_ENTRY_INTERNAL_SERVICE "kiln.internal.entry"
#define KILN_ENTRY_INTERNAL_VERSION 1u

extern "C" {

typedef struct KilnEntryInternalApi {
    KilnServiceHeader header; /* { sizeof(KilnEntryInternalApi), KILN_ENTRY_INTERNAL_VERSION } */
    KilnResult(KILN_CALL* before)(KilnOwner owner, KilnTaskFn fn, void* user);
} KilnEntryInternalApi;

}  // extern "C"

static_assert(sizeof(KilnEntryInternalApi) == 16 && offsetof(KilnEntryInternalApi, before) == 8,
              "kiln.internal.entry v1 (Kiln-internal; checked with the build stamp, not an ABI promise)");

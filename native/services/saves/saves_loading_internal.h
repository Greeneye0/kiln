/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): checked with its layout_size, never an ABI promise.
 *
 * kiln.internal.saves.loading v1: the window in which a world being loaded can still get what it needs before the game
 * reads its placed things (KILN_SAVE_EVENT_LOADING: the stand-ins of a missing mod). kiln.saves raises that event from the
 * game's load step, before the original, once per load, at the first call with a known header, and keeps the window open
 * only while that call is in the hook: on the tick thread it runs the pump itself; on another thread it waits at most 2 s
 * for the tick thread. Kiln.Saves takes the event with begin and says done when it finished. After the call went on, the
 * window is gone for good: nothing may be defined for that load any more. kiln.saves hands the table over through its
 * gate_table member (kiln_saves.h) by this name; nobody publishes it.
 *  - begin(seq): 1 the load of this LOADING event still waits: take it (once); 0 the window is closed or another's: do
 *    nothing for this load. Any thread.
 *  - done(seq): what was taken is finished; the load goes on. Any thread.
 */
#pragma once
#include <cstddef>
#include <cstdint>

#include "kiln_api.h"

#define KILN_SAVES_LOADING_INTERNAL_SERVICE "kiln.internal.saves.loading"
#define KILN_SAVES_LOADING_INTERNAL_VERSION 1u

extern "C" {

typedef struct KilnSavesLoadingInternalApi {
    KilnServiceHeader header; /* { sizeof(KilnSavesLoadingInternalApi), KILN_SAVES_LOADING_INTERNAL_VERSION } */
    uint32_t layout_size;     /* sizeof(KilnSavesLoadingInternalApi) of the build that made it */
    uint32_t reserved;
    int32_t(KILN_CALL* begin)(uint64_t seq);
    void(KILN_CALL* done)(uint64_t seq);
} KilnSavesLoadingInternalApi;

}  // extern "C"

static_assert(sizeof(KilnSavesLoadingInternalApi) == 32 && offsetof(KilnSavesLoadingInternalApi, begin) == 16 &&
                  offsetof(KilnSavesLoadingInternalApi, done) == 24,
              "kiln.internal.saves.loading v1 (Kiln-internal; checked with layout_size, not an ABI promise)");

/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): checked with the build stamp, never an ABI promise.
 *
 * kiln.internal.tick.post v1: lazy WaitWorldJobs gating for server-world KILN_TICK_POST subscribers.
 *  - resolved only through the services' KilnApi (the core's kiln.internal. name rule, api.cpp). The plugin, managed
 *    host and public views never resolve it, and nobody publishes the name, not even a Kiln service;
 *  - set_gate(handle, gate, user): attaches or clears a predicate `gate(user)` on a live server-world KILN_TICK_POST
 *    subscription handle (passing gate == NULL clears the gate so the subscriber runs unconditionally again).
 *  - On each server step after SimStep returns and BEFORE WaitWorldJobs, the core evaluates each live Post
 *    subscriber's gate (unconditional subscribers always want Post). If no Post subscriber wants Post and no window
 *    service wants end, the core skips WaitWorldJobs and Post completely for that step. If Post runs because another
 *    subscriber or window service needed it, gated subscribers whose predicate returned 0 are still skipped.
 *  - Gate predicates run on the server world's thread while background world jobs may still be running: they MUST only
 *    inspect service-owned atomics / flags (never read game world memory, never block, never allocate).
 *  - A gate predicate that faults removes its Post subscription and clears its gate, just like a faulting tick handler.
 */
#pragma once
#include <cstddef>
#include <cstdint>

#include "kiln_api.h"

#define KILN_TICK_POST_INTERNAL_SERVICE "kiln.internal.tick.post"
#define KILN_TICK_POST_INTERNAL_VERSION 1u

extern "C" {

typedef uint32_t(KILN_CALL* KilnPostWantFn)(void* user);

typedef struct KilnTickPostInternalApi {
    KilnServiceHeader header; /* { sizeof(KilnTickPostInternalApi), KILN_TICK_POST_INTERNAL_VERSION } */
    KilnResult(KILN_CALL* set_gate)(KilnHandle handle, KilnPostWantFn gate, void* user);
} KilnTickPostInternalApi;

}  // extern "C"

static_assert(sizeof(KilnTickPostInternalApi) == 16 && offsetof(KilnTickPostInternalApi, set_gate) == 8,
              "kiln.internal.tick.post v1 (Kiln-internal; checked with the build stamp, not an ABI promise)");

/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): checked with the build stamp, never an ABI promise.
 *
 * kiln.internal.tick.post v1: opt-in lazy demand gating for server-world KILN_TICK_POST subscribers.
 *  - Resolved only through the services' KilnApi (the core's kiln.internal. name rule, api.cpp). Plugins, the managed
 *    host and external native mods never see it and keep unconditional KILN_TICK_POST delivery (zero ABI change).
 *  - set_gate(handle, want, user): attaches a demand predicate to an existing server-world KILN_TICK_POST subscription
 *    handle returned by KilnApi.subscribe_tick / subscribe_world_tick(KILN_WORLD_SERVER, KILN_TICK_POST, ...).
 *    Passing want == NULL clears the gate and restores unconditional Post delivery. Returns KILN_ERR_INVALID_ARGUMENT
 *    for handle 0 or a non-server-world handle, and KILN_ERR_NOT_FOUND when handle is not a live server-world Post sub.
 *  - On each server step after SimStep returns, if no unconditional Post subscriber exists and no window service wants
 *    end(), tick.cpp asks each live gated subscriber's `want(tick, user)`. When every gated subscriber returns 0,
 *    WaitWorldJobs and Post delivery are skipped completely for that step. When WaitWorldJobs does run (because any
 *    subscriber or window service needed it), gated subscribers whose `want` returns 0 are still skipped.
 *  - `want` runs on the server world's thread BEFORE WaitWorldJobs (and, if WaitWorldJobs ran for another subscriber,
 *    may be re-checked after WaitWorldJobs if it previously returned 0 or was not yet evaluated). It MUST NOT read
 *    game memory that world jobs may still be writing; it should read only atomic flags or tick-thread state written
 *    before/during Pre or set atomically by hooks/APIs, take no blocking locks, allocate nothing, and never throw.
 *  - Any thread may call set_gate; takes effect on the next server step (or the current step if called during Pre).
 */
#pragma once
#include <cstddef>
#include <cstdint>

#include "kiln_api.h"

#define KILN_TICK_POST_INTERNAL_SERVICE "kiln.internal.tick.post"
#define KILN_TICK_POST_INTERNAL_VERSION 1u

extern "C" {

typedef uint32_t(KILN_CALL* KilnTickPostWantFn)(const KilnTickInfo* tick, void* user);

typedef struct KilnTickPostInternalApi {
    KilnServiceHeader header; /* { sizeof(KilnTickPostInternalApi), KILN_TICK_POST_INTERNAL_VERSION } */
    KilnResult(KILN_CALL* set_gate)(KilnHandle handle, KilnTickPostWantFn want, void* user);
} KilnTickPostInternalApi;

}  // extern "C"

static_assert(sizeof(KilnTickPostInternalApi) == 16 && offsetof(KilnTickPostInternalApi, set_gate) == 8,
              "kiln.internal.tick.post v1 (Kiln-internal; checked with the build stamp, not an ABI promise)");

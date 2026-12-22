/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): checked with the build stamp, never an ABI promise.
 *
 * kiln.internal.tickstats v1: sections Kiln's own services add to the server world's tick-stats.jsonl line
 * (tick_stats.h Line::sections, since 0.2.0-dev.32.9). The first user is kiln.net's "net" section: the game's network
 * packet pool, the game's own network trouble lines and Kiln's traffic (docs/re/network.md "The receive livelock").
 *  - resolved only through the services' KilnApi (the core's kiln.internal. name rule, api.cpp). The plugin, managed
 *    host and public views never resolve it, and nobody publishes the name, not even a Kiln service;
 *  - add_section(owner, key, fn, user, &handle): `key` is [a-z0-9_], 1 to 32 characters, and not a key the line already
 *    has; one section per key. fn(out, cap, user) writes one JSON object (no newline) into out and returns its length,
 *    0 for "nothing this minute". It is called once a minute on the server world's thread when that line is written
 *    (never on a step), outside every core lock but the line's own; a section that returns more than cap, or text
 *    that is not one object, is left out of that line (the older fields are never touched). The call is the window's
 *    end: fn starts its next window there;
 *  - remove_section(handle): no call after it returns (it waits for a running one). An owner that goes is skipped.
 * Any thread for add/remove; never call them from inside fn.
 *
 * kiln.internal.tickstats.host v1 (since 0.2.0-dev.32.17) / v2 (append-only, since 0.2.0-dev.33.11) / v3 (append-only,
 * since 0.2.0-dev.33.28): the managed host's
 * one table here, resolved through the managed host's KilnApi (api_service_managed_host) and, since 0.2.0-dev.32.25, the
 * services' one (kiln.content's Pre parts, services/content/pre_parts.h; kiln.build's voxel save, services/build/voxel_save.cpp);
 * nobody publishes the name, the plugins' view never resolves it.
 *  - note_slow(name, len, ms): Kiln.Host's slowest handler of this step (a Kiln service tick handler, a queued event, a
 *    part of its own step or a mod's Pre; PreTiming.cs) or a slow native service part (e.g. kiln.content's Pre or
 *    kiln.build's voxel save), called on the world's thread when that handler or part took at least 50 ms. During a
 *    world's step, the step keeps the slowest it was told (name cut to 63 bytes, copied: `name` need not outlive the
 *    call) and, when the step is the window's worst, tick-stats.jsonl says it as worst.hostSlow (tick_stats.h). On the
 *    server world's thread between steps (e.g. serverSaveTick after SimStep returns), note_slow updates last_slow
 *    directly (keeping the slowest until the next server step ends) without writing to tick-stats.jsonl.
 *  - enter_hold(name, len) / leave_hold(token) (v2): lock-free active hold stack on the server world's thread (up to 63
 *    UTF-8 bytes, depth 4). Never allocates or blocks. enter_hold returns a non-zero token on the server thread while a
 *    server world is live (0 off-thread, without a server world, on empty/null name, or when full); leave_hold pops only
 *    the matching top token on the server thread (no-op otherwise).
 *  - current_hold(out, cap) (v2): callable from ANY thread (e.g. UI thread in HostedPause.Frame). Reads the active native
 *    hold label via bounded lock-free seqlock retry into `out` (returns bytes written, 0 when idle or cap == 0).
 *  - last_slow(out, cap, ms_out) (v2): reads the slowest note_slow recorded on the most recent server step or between
 *    server steps (updated/cleared at server step boundaries; inside server_step on the server thread also includes the
 *    current in-progress step's note_slow so pre-Host native stalls are seen by HostedPause.Stepped). Returns bytes
 *    written, 0 when none.
 *  - prediction_state(out) (v3): counters since boot of the three worlds' steps, the prediction world's rollbacks (steps
 *    whose clock did not go forward: one per replay) and the time of its steps (at most 1 ms of each), and the longest
 *    gap between two server-world steps of the last minute with how long ago it was (paused gaps left out). Kiln.Host's watch for a local player that fell out of the
 *    game's prediction reads it (PredictionWatch.cs). The server world's thread only (KILN_ERR_WRONG_THREAD elsewhere);
 *    it reads Kiln's own counters, no game memory.
 *  - note_gc(ms) (v3): the process's .NET garbage collection pauses since the host's Pre of the step running on this
 *    thread began; the step keeps the largest it was told and, when it is the window's worst, tick-stats.jsonl says it as worst.gcMs.
 */
#pragma once
#include <cstddef>
#include <cstdint>

#include "kiln_api.h"

#define KILN_TICKSTATS_INTERNAL_SERVICE "kiln.internal.tickstats"
#define KILN_TICKSTATS_INTERNAL_VERSION 1u

extern "C" {

typedef size_t(KILN_CALL* KilnTickStatsSectionFn)(char* out, size_t cap, void* user);

typedef struct KilnTickStatsInternalApi {
    KilnServiceHeader header; /* { sizeof(KilnTickStatsInternalApi), KILN_TICKSTATS_INTERNAL_VERSION } */
    KilnResult(KILN_CALL* add_section)(KilnOwner owner, const char* key, KilnTickStatsSectionFn fn, void* user,
                                       KilnHandle* out);
    KilnResult(KILN_CALL* remove_section)(KilnHandle handle);
} KilnTickStatsInternalApi;

#define KILN_TICKSTATS_HOST_SERVICE "kiln.internal.tickstats.host"
#define KILN_TICKSTATS_HOST_VERSION 3u

typedef struct KilnPredictionState {
    uint32_t size;     /* set by the caller: sizeof(KilnPredictionState) */
    uint32_t reserved; /* 0 */
    uint64_t server_steps, client_steps, prediction_steps; /* since boot */
    uint64_t rollbacks; /* prediction steps whose clock did not go forward, since boot */
    uint64_t prediction_ns; /* time of the prediction steps (the game's part, at most 1 ms of each), since boot */
    float gap_max_ms;   /* longest gap between two server steps in the last minute; 0: none */
    float gap_age_ms;   /* how long ago that gap ended */
} KilnPredictionState;

typedef struct KilnTickStatsHostApi {
    KilnServiceHeader header; /* { sizeof(KilnTickStatsHostApi), KILN_TICKSTATS_HOST_VERSION } */
    void(KILN_CALL* note_slow)(const char* name, size_t len, float ms);
    uint64_t(KILN_CALL* enter_hold)(const char* name, size_t len);
    void(KILN_CALL* leave_hold)(uint64_t token);
    size_t(KILN_CALL* current_hold)(char* out, size_t cap);
    size_t(KILN_CALL* last_slow)(char* out, size_t cap, float* ms_out);
    KilnResult(KILN_CALL* prediction_state)(KilnPredictionState* out);
    void(KILN_CALL* note_gc)(float ms);
} KilnTickStatsHostApi;

}  // extern "C"

static_assert(sizeof(KilnTickStatsHostApi) == 64 && offsetof(KilnTickStatsHostApi, note_slow) == 8 &&
                  offsetof(KilnTickStatsHostApi, enter_hold) == 16 && offsetof(KilnTickStatsHostApi, leave_hold) == 24 &&
                  offsetof(KilnTickStatsHostApi, current_hold) == 32 && offsetof(KilnTickStatsHostApi, last_slow) == 40 &&
                  offsetof(KilnTickStatsHostApi, prediction_state) == 48 && offsetof(KilnTickStatsHostApi, note_gc) == 56,
              "kiln.internal.tickstats.host v3 (append-only over v1/v2; Kiln.Host's TickStatsHostApi binds this layout)");
static_assert(sizeof(KilnPredictionState) == 56 && offsetof(KilnPredictionState, server_steps) == 8 &&
                  offsetof(KilnPredictionState, rollbacks) == 32 && offsetof(KilnPredictionState, prediction_ns) == 40 &&
                  offsetof(KilnPredictionState, gap_max_ms) == 48,
              "KilnPredictionState (Kiln.Host's PredictionStateNative binds this layout)");
static_assert(sizeof(KilnTickStatsInternalApi) == 24 && offsetof(KilnTickStatsInternalApi, add_section) == 8 &&
                  offsetof(KilnTickStatsInternalApi, remove_section) == 16,
              "kiln.internal.tickstats v1 (Kiln-internal; checked with the build stamp, not an ABI promise)");

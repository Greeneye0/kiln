/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): checked with the build stamp, never an ABI promise.
 *
 * kiln.internal.world.lifetime v1 (0.2.0-dev.33, world.entity_incarnation): kiln.world's entity lifetime ledger
 * (lifetime_ledger.h) for Kiln's own services that keep a nonplayer entity across steps (kiln.playeranim's actor
 * captures, kiln.creature_control's bodies, kiln.queries' placement exclusions). The ledger keeps each numeric entity
 * id's incarnation from the engine's entity map emplace and its lower retirement routine, hooked on the exact builds
 * sigdb qualifies (qualified/world.entity_incarnation); an id reused for a new entity always has a new incarnation.
 * kiln.world's entity reads report the same number as KilnObjectRef.generation once the ledger runs (0: none).
 * Published by kiln-world.dll; resolved through the KilnApi of kiln/services DLLs only (the core's kiln.internal. rule).
 * A consumer takes the table only with header.version == KILN_WORLD_LIFETIME_INTERNAL_VERSION and header.size covering
 * what it calls; without it, or while ready() refuses, the consumer's nonplayer identity is off (its row says why).
 */
#pragma once
#include <cstddef>
#include <cstdint>

#include "kiln_api.h"

#define KILN_WORLD_LIFETIME_INTERNAL_SERVICE "kiln.internal.world.lifetime"
#define KILN_WORLD_LIFETIME_INTERNAL_VERSION 1u

extern "C" {

typedef struct KilnWorldLifetimeInternalApi {
    KilnServiceHeader header; /* { sizeof(KilnWorldLifetimeInternalApi), KILN_WORLD_LIFETIME_INTERNAL_VERSION } */
    /* Any thread: does the ledger cover the server world's entities now (the exact build qualified, both hooks in,
     * not suspended)? KILN_OK; else KILN_ERR_UNAVAILABLE and why (NUL-terminated, may be cut at cap). */
    KilnResult(KILN_CALL* ready)(char* why, size_t cap);
    /* Any thread; no lock, no allocation, bounded (safe in an ECS program and in the engine's write gate): the
     * incarnation of `entity` in the server world now. KILN_OK with *incarnation != 0; KILN_ERR_NOT_FOUND: the id has
     * none (born before coverage, forgotten, or no entity); KILN_ECS_ERR_BUSY (kiln_world.h): its writers kept it busy
     * through every retry, so there is no answer now (never "another entity": decide nothing, ask again later);
     * KILN_ERR_UNAVAILABLE: the ledger does not answer (it does not cover, or no server world). The ledger alone
     * answers: complete coverage stands for the engine's record here (entity_open's generation also compares the mapped
     * record; it answers unreadable, not stale, when the ledger is busy). */
    KilnResult(KILN_CALL* current)(KilnEntity entity, uint32_t* incarnation);
    /* Any thread, as current(): 1 when `entity` still has exactly `incarnation` (!= 0) now; 0 otherwise (a busy ledger
     * included: the write is refused this time). The check a consumer makes right before it writes to the entity. */
    int32_t(KILN_CALL* same)(KilnEntity entity, uint32_t incarnation);
    /* Any thread: the invalidation epoch (+ 1 whenever every incarnation was forgotten at once or a server world
     * stopped), 0 when coverage never started. A suspended ledger keeps its last epoch: ready() says it stopped. */
    uint32_t(KILN_CALL* epoch)(void);
} KilnWorldLifetimeInternalApi;

static_assert(sizeof(KilnWorldLifetimeInternalApi) == sizeof(KilnServiceHeader) + 4 * sizeof(void*),
              "kiln.internal.world.lifetime v1 layout");

}  // extern "C"

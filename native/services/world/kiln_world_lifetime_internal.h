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
 * retired() (0.2.0-dev.33, appended) hands on the world objects the engine retired on the server, and why, so
 * Kiln.Saves (through kiln.saves' gate_table) can tell a destroyed object from one whose area only unloaded.
 * A consumer takes the table only with header.version == KILN_WORLD_LIFETIME_INTERNAL_VERSION and header.size covering
 * what it calls; without it, or while ready() refuses, the consumer's nonplayer identity is off (its row says why).
 */
#pragma once
#include <cstddef>
#include <cstdint>

#include "kiln_api.h"

#define KILN_WORLD_LIFETIME_INTERNAL_SERVICE "kiln.internal.world.lifetime"
#define KILN_WORLD_LIFETIME_INTERNAL_VERSION 1u
/* How many retirements the buffer behind retired() keeps. */
#define KILN_WORLD_RETIREMENT_KEPT 8192u

extern "C" {

/* KilnWorldRetirement.cause. */
#define KILN_WORLD_RETIREMENT_UNKNOWN 0u   /* not placed (teardown, a sweep, the deserializer, the delta applier) */
#define KILN_WORLD_RETIREMENT_DESTROYED 1u /* the game destroyed it */
#define KILN_WORLD_RETIREMENT_UNLOADED 2u  /* its area unloaded */

typedef struct KilnWorldRetirement {
    uint32_t entity; /* a world object's id (bit 31), its generation bits as retired */
    uint8_t cause;   /* KILN_WORLD_RETIREMENT_* */
    uint8_t reason;  /* the engine's own reason byte, for a log */
    uint16_t reserved;
} KilnWorldRetirement;

/* Where one reader of retired() stands. Zeroed for a new reader; kept by the reader, changed by the call. */
typedef struct KilnWorldRetirementCursor {
    uint64_t instance;
    uint64_t next;
} KilnWorldRetirementCursor;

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
    /* Any thread; no lock, no allocation: the world objects retired on the server since *cursor, oldest first, at most
     * cap into out. *count how many; *missed how many the reader will never get (the buffer of the last
     * KILN_WORLD_RETIREMENT_KEPT ran over, a record could not be read, or another instance of the ledger answers):
     * decide nothing from what is missed. KILN_ERR_UNAVAILABLE while the ledger does not cover (ready() says why);
     * KILN_ERR_INVALID_ARGUMENT for a null pointer. */
    KilnResult(KILN_CALL* retired)(KilnWorldRetirementCursor* cursor, KilnWorldRetirement* out, uint32_t cap,
                                   uint32_t* count, uint32_t* missed);
} KilnWorldLifetimeInternalApi;

static_assert(sizeof(KilnWorldLifetimeInternalApi) == sizeof(KilnServiceHeader) + 5 * sizeof(void*),
              "kiln.internal.world.lifetime v1 layout");
static_assert(sizeof(KilnWorldRetirement) == 8 && sizeof(KilnWorldRetirementCursor) == 16,
              "kiln.internal.world.lifetime v1 retirement layout");

}  // extern "C"

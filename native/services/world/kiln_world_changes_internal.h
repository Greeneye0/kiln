/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): checked with the build stamp, never an ABI promise.
 *
 * kiln.internal.world.changes v1: server-world entity birth, retirement and queued component-add feed, backed by
 * kiln.world's existing entity lifetime observers (world/EntityMapEmplace and world/EntityRetire on qualified builds,
 * plus kiln.world's own queue_push(kind=3) add commands on server storage). Lets Kiln services such as kiln.decisions
 * maintain a component-filtered entity set incrementally instead of scanning the full entity map every step.
 * Published by kiln-world.dll; resolved through the KilnApi of kiln/services DLLs only (the core's kiln.internal. rule).
 */
#pragma once
#include <cstddef>
#include <cstdint>

#include "kiln_api.h"

#define KILN_WORLD_CHANGES_INTERNAL_SERVICE "kiln.internal.world.changes"
#define KILN_WORLD_CHANGES_INTERNAL_VERSION 1u

extern "C" {

enum {
    KILN_WORLD_CHANGE_BORN = 1u,            /* EntityMapEmplace left a non-null record in server storage (fresh or rebirth) */
    KILN_WORLD_CHANGE_RETIRED = 2u,         /* EntityRetire about to tear down a record in server storage */
    KILN_WORLD_CHANGE_COMPONENT_ADDED = 3u, /* kiln.world command-buffer add (kind 3) pushed on server storage */
};

enum {
    KILN_WORLD_CHANGES_OK = 0,       /* copied *out_count changes (<= capacity) and advanced *cursor */
    KILN_WORLD_CHANGES_RESYNC = 1,   /* epoch changed, invalidated or cursor fell behind: *epoch and *cursor reset to head */
    KILN_WORLD_CHANGES_INACTIVE = 2, /* lifetime observers not running (unqualified build or suspended) */
};

typedef struct KilnWorldEntityChange {
    KilnEntity entity;
    uint32_t kind;
} KilnWorldEntityChange;

typedef struct KilnWorldChangesInternalApi {
    KilnServiceHeader header; /* { sizeof(KilnWorldChangesInternalApi), KILN_WORLD_CHANGES_INTERNAL_VERSION } */
    /* Copies up to `capacity` server-world entity changes after `*cursor` in `*epoch` into `out` and advances `*cursor`.
     * Callers loop while return == KILN_WORLD_CHANGES_OK && *out_count == capacity. Pass *epoch == 0 (with capacity == 0)
     * to snap (*epoch, *cursor) to the current head before a full scan (returns RESYNC when active, INACTIVE otherwise). */
    int32_t(KILN_CALL* read)(uint64_t* epoch, uint64_t* cursor, KilnWorldEntityChange* out, uint32_t capacity,
                             uint32_t* out_count);
} KilnWorldChangesInternalApi;

static_assert(sizeof(KilnWorldChangesInternalApi) == sizeof(KilnServiceHeader) + sizeof(void*),
              "kiln.internal.world.changes v1 layout");

}  // extern "C"

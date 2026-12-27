// SPDX-License-Identifier: MIT
#pragma once

#include <cstddef>

#include "services/kiln_world.h"

// Private same-build transport from kiln.world to kiln.queries and kiln.combat. The public
// kiln.world table keeps its existing prefixes.
inline constexpr char kWorldOriginScan[] = "kiln.internal.world_origin_scan";
inline constexpr uint32_t kWorldOriginScanVersion = 1;
enum : uint32_t {
    KILN_WORLD_ORIGIN_UNREADABLE = 0,
    KILN_WORLD_ORIGIN_CLEAR = 1,
    KILN_WORLD_ORIGIN_OCCUPIED = 2,
    KILN_WORLD_ORIGIN_BUDGET = 3,
    KILN_WORLD_ORIGIN_LIMIT = 4,
};

struct KilnWorldPlacementOriginRequest {
    uint64_t session, step;
    KilnVec3 center, half_extents;
};

struct KilnWorldPlacementOriginResult {
    uint32_t status, visited;
};

struct KilnWorldPlacementOriginApi {
    KilnServiceHeader header;
    KilnResult(KILN_CALL* origin_overlap)(const KilnWorldPlacementOriginRequest*, KilnWorldPlacementOriginResult*);
};

// Same-build extension for combat. A complete live pass, in world.find slot order, with no placement
// quota consumed. A failed pass has no usable prefix. No engine pointers cross the service boundary.
struct KilnWorldOriginRow {
    KilnEntity entity;
    KilnVec3 position;
};
// Private failure codes for positions only. Like every other failure they leave count zero.
enum : KilnResult {
    kWorldRowsDeadline = -1,
    kWorldRowsLimit = -2,
    kWorldRowsClock = -3,
    kWorldRowsLayout = -4,
    kWorldRowsUnreadable = -5,
};
struct KilnWorldOriginRowsApi {
    KilnWorldPlacementOriginApi base;
    KilnResult(KILN_CALL* positions)(uint32_t component, KilnWorldOriginRow* rows, uint32_t capacity, uint32_t* count);
};

namespace kw {
void placement_origins_register();
}

static_assert(offsetof(KilnWorldPlacementOriginApi, origin_overlap) == 8 && sizeof(KilnWorldPlacementOriginApi) == 16);

// SPDX-License-Identifier: MIT
#pragma once

#include <cstddef>

#include "services/kiln_world.h"

// Private, append-only kiln.world v4 tail. A consumer checks the header size and entry point.
// Current-world reads only, between programs. Placement manages exclusion identity before using this view.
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
    KilnWorldBoundedFindApi previous;
    KilnResult(KILN_CALL* origin_overlap)(const KilnWorldPlacementOriginRequest*, KilnWorldPlacementOriginResult*);
};

namespace kw {
KilnResult KILN_CALL t_placement_origin_overlap(const KilnWorldPlacementOriginRequest*, KilnWorldPlacementOriginResult*);
}

static_assert(offsetof(KilnWorldPlacementOriginApi, origin_overlap) == 680 && sizeof(KilnWorldPlacementOriginApi) == 688);

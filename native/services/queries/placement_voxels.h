// SPDX-License-Identifier: MIT
#pragma once

#include "services/kiln_build.h"

namespace kq {

struct Clock;

enum class VoxelPlacementStatus { Clear, Blocked, Unresolved, PendingBudget };

// Half-open, axis-aligned world-metres box for the body. Build has a verified source only for realm zero.
struct VoxelPlacementBox {
    KilnVec3 min, max;
    uint32_t realm;
};

VoxelPlacementBox placement_voxel_box(KilnVec3 center, KilnVec3 half, uint32_t realm);

struct VoxelPlacementAnswer {
    VoxelPlacementStatus status;
    const char* reason;
    uint32_t cells;  // cells read from complete batches
};

// Internal Queries call on the server tick, between world steps. A clear answer applies only to the pinned
// session/step and the supplied box. Voxel clearance supplies no evidence about entity colliders.
VoxelPlacementAnswer check_placement_voxels(const KilnApi* api, const KilnBuildApi* build, const Clock& expected,
                                           const VoxelPlacementBox& box);

}  // namespace kq

// SPDX-License-Identifier: MIT
// kiln.camera: the client world's own half-metre cells (terrain and buildings) for COLLISION_CLOSER (voxel_field.h).
#ifndef KILN_CAMERA_VOXEL_SOURCE_H
#define KILN_CAMERA_VOXEL_SOURCE_H

#include <cstdint>
#include <string>

#include "kiln_api.h"
#include "voxel_field.h"

namespace kcam {

// What reads them, or null with *why when this game build does not have it. Setup only, on a game client.
// `on_fault(epoch)`: a read faulted; it is off for that world. The source is for the render selection's thread.
VoxelSource* game_voxels(const KilnApi* api, void (*on_fault)(uint32_t epoch), std::string* why);

}  // namespace kcam
#endif

// SPDX-License-Identifier: MIT
// kiln.visuals bone layer and body proportions (native/core/abi/services/kiln_bone_layer.h): capability rows
// visuals.bone_layer and visuals.body_proportions, service kiln.internal.bone_layer.
#pragma once

#include "kiln_api.h"
#include "services/kiln_caps.h"
#include "services/kiln_world.h"

namespace kbl {

void layer_init(const KilnApi* api, KilnOwner owner);
KilnResult layer_register(const KilnApi* api, KilnOwner owner);
void layer_ready(const KilnCapsApi* caps, const KilnWorldApi* world);
void layer_retire(KilnOwner owner);
void layer_unload();
// Whether lengths and thicknesses (BodyShape.Width among them) are drawn on this PC.
bool layer_draws_sizes();
// In a stage with exclusive access to RenderScene. Copies just this pose's current joint, no ongoing watch.
bool joint_matrix(const void* scene, uint32_t pose, uint32_t joint, float* matrix);

}  // namespace kbl

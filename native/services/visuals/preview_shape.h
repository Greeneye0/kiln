// SPDX-License-Identifier: MIT
// kiln.visuals: the shape of the figure in the game's own character preview (KilnBoneLayerApi.preview): capability row
// visuals.body_preview.
#pragma once

#include "bone_layer_core.h"
#include "kiln_api.h"
#include "services/kiln_bone_layer.h"
#include "services/kiln_caps.h"
#include "services/kiln_hooks.h"

namespace kps {

// What the bone layer has found on this build already.
struct Shared {
    const KilnApi* api = nullptr;
    KilnOwner owner = 0;
    const KilnHooksApi* hooks = nullptr;
    const kbl::Layout* layout = nullptr;
    const kbl::StoreLayout* store = nullptr;
    uint32_t scene_poses = 0;    // the pose store inside a RenderScene
    uintptr_t matrices_fn = 0;  // anim/PoseMatrices
};

// Once lengths and thicknesses can be drawn; without them there is no row for the preview either.
void preview_ready(const KilnCapsApi* caps, const Shared& shared);
KilnResult KILN_CALL preview_set(KilnOwner owner, float height, const KilnBoneSizeRow* rows, uint32_t count, uint32_t row_size);
bool preview_draws();
void preview_retire(KilnOwner owner);
void preview_unload();

}  // namespace kps

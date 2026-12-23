// SPDX-License-Identifier: MIT
// kiln.ui: colours and glow of one entity's model, client runtime (kiln_render.h model_colors_*, 0.2.0-dev.33.28).
#pragma once
#include <cstdint>

#include "services/kiln_render.h"

namespace kui::mcolor {

bool init();
KilnResult KILN_CALL set(KilnOwner owner, const KilnRenderModelColors* colors);
KilnResult KILN_CALL clear(KilnOwner owner, KilnEntity entity, uint32_t fade_ms);
KilnResult KILN_CALL clear_owner(KilnOwner owner);
KilnResult KILN_CALL status(KilnRenderModelColorsStatus* out);

// The upload tap (mesh_glow.cpp holds it; render thread). instances_empty is the tap's first question: one load, true
// while nothing is coloured.
bool instances_empty();
void on_upload(uintptr_t renderer, uint32_t index, uint8_t* data);

}  // namespace kui::mcolor

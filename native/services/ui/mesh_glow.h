// SPDX-License-Identifier: MIT
// kiln.ui: held-weapon mesh glow client runtime (kiln_render.h glow_*; kiln#325).
#pragma once
#include <string>

#include "services/kiln_render.h"

namespace kui::mglow {

bool init();
KilnResult KILN_CALL set(KilnOwner owner, const KilnRenderGlow* glow);
KilnResult KILN_CALL clear(KilnOwner owner, KilnEntity entity);
KilnResult KILN_CALL clear_owner(KilnOwner owner);
KilnResult KILN_CALL status(KilnRenderGlowStatus* out);

// The RenderInstanceData upload tap, shared with character overlays (overlay.cpp) and model colours (model_colors.cpp):
// installed once, from a client world's Pre. False with `why` empty: not this time, try again; with `why`: it can't be
// installed on this build.
bool ensure_upload_tap(std::string* why);
bool upload_tap_installed();

}  // namespace kui::mglow

// SPDX-License-Identifier: MIT
// kiln.ui: whole-character overlays' client runtime (kiln_render.h overlay_*; overlay_core.h, overlay_store.h).
#pragma once
#include "services/kiln_render.h"

namespace kui::overlay {

bool init();  // plugin main, on the client

KilnResult KILN_CALL image_create(KilnOwner owner, const void* png, size_t size, uint64_t* out);
KilnResult KILN_CALL image_destroy(KilnOwner owner, uint64_t image);
KilnResult KILN_CALL set(KilnOwner owner, KilnEntity entity, const KilnRenderOverlayLayer* layers, uint32_t count);
KilnResult KILN_CALL clear_owner(KilnOwner owner);
KilnResult KILN_CALL status(KilnRenderOverlayStatus* out);

// For the RenderInstanceData upload tap (mesh_glow.cpp; the render thread). No lock.
bool instances_empty() noexcept;
uint32_t instance_ref(uintptr_t renderer, uint32_t index) noexcept;  // overlay_core.h; 0: not marked
void count_upload() noexcept;

}  // namespace kui::overlay

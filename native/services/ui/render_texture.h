// SPDX-License-Identifier: MIT
// kiln.render v6's render textures (render_texture.cpp, 0.2.0-dev.32.14): what style.cpp, render.cpp and ui.cpp call.
// vk.cpp's frame calls are in render_texture_vk.h.
#pragma once
#include "services/kiln_render.h"

namespace kui::rtex {

// One per lit picture. Save its clip coordinates with the world copy, not the later frame when the CPU reads it.
struct SurfaceMeter {
    float clip[4][4]{};
    uint64_t frame = 0;
    int brightness = -1;  // 0..255, -1 when unavailable
};
void surface_light(KilnHandle texture, uint64_t presents, const float clip[4][4], SurfaceMeter& meter);

// A capture is due now (the overlay records a frame for it even when it has nothing to draw). Any thread. ui.h's
// want_draw reads the same from g_texture_due_ms without a lock.
bool due();
// After each present, outside every overlay lock: ended textures' images whose frames completed are destroyed, and the
// capability row is reported when it changed.
void after_present();
// The overlay's present thread, inside its frame (style.cpp's image draws): the texture id (descriptor set) of a render
// texture's kiln.ui image when it is READY, marking this overlay frame its last use; false: nothing to draw.
bool texture_sample(KilnHandle image, uint64_t* tex_id);
void ready(const KilnApi* api, KilnOwner owner);  // on_ready: owner retirement, the client world, the capability

// kiln.render v6's texture functions (render.cpp's table).
KilnResult KILN_CALL create(KilnOwner owner, uint32_t width, uint32_t height, KilnHandle* out);
KilnResult KILN_CALL capture(KilnHandle texture, const KilnRenderCapture* request);
KilnResult KILN_CALL info(KilnHandle texture, KilnRenderTextureInfo* out);
KilnResult KILN_CALL image(KilnHandle texture, KilnHandle* out_ui_image);
KilnResult KILN_CALL read(KilnHandle texture, uint8_t* rgba, size_t capacity, size_t* bytes);
KilnResult KILN_CALL release(KilnHandle texture);
KilnResult KILN_CALL clear(KilnOwner owner);
KilnResult KILN_CALL status(KilnRenderTextureStatus* out);

KilnResult KILN_CALL texture_photo(KilnOwner, KilnHandle, const KilnRenderCapture*, KilnRenderPhoto*);
KilnResult KILN_CALL camera_photo(KilnOwner, KilnHandle, const KilnCameraPhotoRequest*, KilnCameraPhoto*);
void stop_photo();
void expire_photo(uint64_t generation);

// Pixel upload (1.0, #440): the texture's own pixels (render.cpp's table).
KilnResult KILN_CALL set_pixels(KilnHandle texture, const void* rgba, size_t size, uint32_t flags);
KilnResult KILN_CALL set_png(KilnHandle texture, const void* png, size_t size, uint32_t flags);
KilnResult KILN_CALL reads(KilnHandle texture, KilnRenderTextureReads* out);

}  // namespace kui::rtex

namespace kui {
// style.cpp: a render texture's kiln.ui image record (no pixels of its own: drawn through rtex::texture_sample).
KilnHandle image_create_texture(KilnOwner owner, uint32_t width, uint32_t height);
void image_free(KilnHandle image);
}  // namespace kui

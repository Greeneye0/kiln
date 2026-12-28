// SPDX-License-Identifier: MIT
// kiln.ui.native_image v1 (kiln#184, Kiln-internal; native/core/abi/services/kiln_native_image.h): the game side of
// Kiln-owned native images (native_images.cpp). The pure logic is native_images_core.h.
#pragma once
#include <cstdint>

#include "kiln_api.h"
#include "services/kiln_native_image.h"
#include "scene_picture_core.h"

namespace kui::native_images {
// the table ui.cpp registers (any time: before ready its pools hold nothing and supply defers)
const KilnNativeImageApi* table();
KilnResult KILN_CALL picture_create(KilnOwner owner, uint32_t w, uint32_t h, const uint8_t* data, size_t bytes, KilnHandle* out);
KilnResult KILN_CALL picture_update(KilnOwner owner, KilnHandle pool, const uint8_t* data, size_t bytes);
KilnResult KILN_CALL picture_release(KilnOwner owner, KilnHandle pool);
KilnHandle KILN_CALL picture_overlay(KilnOwner owner, KilnHandle pool);
uint32_t picture_resolve(KilnOwner owner, KilnHandle pool, const void* widget);
bool graph_picture(KilnOwner owner, KilnHandle pool, uintptr_t graph, uint64_t frame, uint64_t& id);
bool graph_pending();
void graph_close(uintptr_t graph);
// on_ready, after gpu_frames::ready: sigdb's names, the registry observer, the subscriptions, the capability row
void ready(const KilnApi* api, KilnOwner owner);
// whether the pump has anything to do (character_preview.cpp's RecordFrame entry link: one relaxed load)
bool busy();
// The game's images for scene_picture.cpp, on the render thread: a colour (RGBA8) or a depth (R32F) image the game's own
// graph owns, sampled by its passes and written by Kiln's compute copy. The same sites and guards as the tiles above.
bool scene_images_ok();
uintptr_t graph_of(uintptr_t app);  // the graph the application records its frame in; 0: none now
kpicture::Call scene_image(uint64_t graph, uint32_t width, uint32_t height, bool depth, uint64_t* owner, uint64_t* id);
// The colour (`depth` false) or the depth a second view is drawn into, made the same way; scene_image_release gives it back.
bool view_targets_ok();
kpicture::Call view_target_image(uint64_t graph, uint32_t width, uint32_t height, bool depth, uint64_t* owner, uint64_t* id);
kpicture::Call scene_image_release(uint64_t graph, uint64_t owner, uint64_t id);
bool read_word(uintptr_t at, uintptr_t* out);  // one guarded read
// character_preview.cpp's RecordHook link, on the render thread, for the application whose frame it records
void frame(uintptr_t app);
// game.cpp's GameUiFrame hook, on the UI thread, after the game's UI frame: UI ids of images going back are freed
void ui_frame();
}  // namespace kui::native_images

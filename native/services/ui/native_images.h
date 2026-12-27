// SPDX-License-Identifier: MIT
// kiln.ui.native_image v1 (kiln#184, Kiln-internal; native/core/abi/services/kiln_native_image.h): the game side of
// Kiln-owned native images (native_images.cpp). The pure logic is native_images_core.h.
#pragma once
#include <cstdint>

#include "kiln_api.h"
#include "services/kiln_native_image.h"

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
// character_preview.cpp's RecordHook link, on the render thread, for the application whose frame it records
void frame(uintptr_t app);
// game.cpp's GameUiFrame hook, on the UI thread, after the game's UI frame: UI ids of images going back are freed
void ui_frame();
}  // namespace kui::native_images

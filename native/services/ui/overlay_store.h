// SPDX-License-Identifier: MIT
// The whole-character overlay's images and tables in the game (overlay_store.cpp over overlay_store_core.h).
#pragma once
#include <cstdint>

#include "kiln_api.h"
#include "overlay_store_core.h"

namespace kui::overlay_store {

ovstore::Core& core();                        // image_create/destroy, set, ref, owner_retired: any thread
bool busy();                                  // something to upload, bind or release
void frame(uintptr_t app);                    // the render thread, from the character preview's RecordHook link
void ui_frame();                              // the game's UI thread (game.cpp's GameUiFrame hook)
void ui_frame_linked(bool linked);            // plugin main: whether that hook is in (game_install)
void ready(const KilnApi* api, KilnOwner owner);  // after gpu_frames::ready: its clock, and the preview's frame link

}  // namespace kui::overlay_store

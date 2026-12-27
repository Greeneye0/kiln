// SPDX-License-Identifier: MIT
// kiln.render v8's GPU frame clock (0.2.0-dev.32.17, kiln#184): gpu_frames.cpp reads the game's own frame counters on
// its graphics device. The pure parts are gpu_frames_core.h.
#pragma once
#include <cstdint>

#include "services/kiln_render.h"

namespace kui::gpu_frames {
// kiln.render v8's gpu_frames (render.cpp's table). Any thread.
KilnResult KILN_CALL query(KilnRenderGpuFrames* out);
// on_ready, after preview_ready: sigdb's names and their checks, the frame link, the capability row.
void ready(const KilnApi* api, KilnOwner owner);
// character_preview.cpp's RecordFrame entry link, every frame: the application the game records the frame for (rcx).
// One relaxed load, and a store only when it changed.
void note_application(uintptr_t app);
// Only inside a synchronous render link. None of these addresses may outlive that call.
bool recording(uintptr_t& app, uintptr_t& graph, uintptr_t& graphics, KilnRenderGpuFrames& counters);
bool photo_clock(uintptr_t graph, uintptr_t graphics, uint64_t& submitted);
}  // namespace kui::gpu_frames

namespace kui {
// character_preview.cpp: whether its RecordFrame entry link is in (the frame clock's way to the game's graphics device);
// false: `why` says why not.
bool preview_frame_link(char (&why)[160]);
}  // namespace kui

// SPDX-License-Identifier: MIT
// kiln.ui: room for a second view of the world in this process (view_room.cpp over view_reserve.h; since 1.0). What the
// character previews, kiln.render's table and the second view itself use of it.
#pragma once
#include "scene_memory.h"
#include "view_reserve.h"

namespace kui::wview {

// The one count of the renderer's scenes; the character previews take theirs from it too.
Ledger& scenes();
// The renderer is about to be made (preview.rendererInit's entry), after the previews' own raise: `scenes` is what the settings
// say now, `previews` how many of them the previews may hold. Any thread; once per renderer.
void renderer_starts(uintptr_t config, uint32_t scenes_at, uint32_t limit_at, uint32_t scenes, uint32_t previews);
// Whether the character previews watch the renderer's start (they call renderer_starts); without them the reserve does.
bool previews_watch_renderer();

// Create and retire on the renderer's owning thread, serialized with changes of world. See Reserve.
Reserve& reserve();

// Memory for one (scene_memory.cpp). See SceneMemory.
SceneMemory& memory();

bool copy(void* out, const void* from, size_t bytes);  // guarded; false: not readable or not writable

// Once, when kiln.ui is ready: asks the core to be called right before the game's own code runs.
void ready(const KilnApi* api, KilnOwner owner);

KilnResult KILN_CALL query(KilnRenderViews* out);  // kiln.render view_room

}  // namespace kui::wview

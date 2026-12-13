// SPDX-License-Identifier: MIT
// kiln.skills page overflow (kiln#274): expands the client SKILLS page past its 256-node, 512-link, 32-root,
// 8-neighbor, and 256-visited inline caps via sidecar + proxy slots (page_overflow.cpp; pure logic in
// page_overflow_logic.h; sigdb client.d/skills-page.json).
#pragma once

#include <cstdint>
#include <vector>

#include "kiln_api.h"
#include "services/kiln_skills_canvas.h"

namespace kiln::skills::page_overflow {

// kiln_plugin_main: resolves skills.page_overflow on the client and installs its hooks.
void init(const KilnApi* api, KilnOwner owner);

// on_ready: subscribes to client world events so sidecars never outlive their world.
void ready();

// True when skills.page_overflow is active on this client and has not faulted.
bool is_on();

// If an overflow sidecar is active for `tree` (SkillTreePageState*), fills `out` with all N nodes (up to
// KILN_SKILLS_CANVAS_MAX_NODES) and returns true. On false, wait while pending, otherwise read the inline page.
bool snapshot_nodes(uintptr_t tree, std::vector<KilnSkillsCanvasNode>* out, bool* pending);

}  // namespace kiln::skills::page_overflow

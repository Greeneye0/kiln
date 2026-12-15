// SPDX-License-Identifier: MIT
// kiln.skills look (kiln#283, 0.2.0-dev.33.4): the SKILLS page's spec labels (the game's classHints: moved, recoloured,
// given other text or left out; new ones for mod sections) and node colours (a node's glow and hover card in a colour of
// its own, or its section's). Client only: a dedicated server draws no page. look.cpp is the game side (sigdb
// client.d/skills-look.json, features skills.labels and skills.node_colors); look_logic.h the pure part.
#pragma once

#include <cstdint>
#include <string>
#include <unordered_map>
#include <vector>

#include "kiln_api.h"
#include "look_logic.h"
#include "services/kiln_skills_canvas.h"

namespace kiln::skills::look {

// kiln_plugin_main: resolves both features on a client and installs their hooks (they pass through until ready()).
void init(const KilnApi* api, KilnOwner owner);

// on_ready: turns them on.
void ready();

// The labels the mods define, in apply order (mod id, then definition order). Any thread; the page draws them from its
// next frame.
void set_labels(std::vector<LabelDef> defs);

// The colour of every node that has one (look_logic.h node_colors). Any thread.
void set_colors(std::unordered_map<uint32_t, NodeColor> colors);

bool labels_on();
bool colors_on();

// The labels the page draws now (the game's, as the mods changed them, then the mods' own), with their canvas points.
// KILN_ERR_UNAVAILABLE: skills.labels is off here. KILN_ERR_NOT_FOUND: the game's UI is not loaded yet. Any thread.
KilnResult labels(std::vector<KilnSkillsCanvasLabel>* out);

}  // namespace kiln::skills::look

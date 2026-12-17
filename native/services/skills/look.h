// SPDX-License-Identifier: MIT
// kiln.skills look (kiln#283, 0.2.0-dev.33.4): the SKILLS page's spec labels (the game's classHints: moved, recoloured,
// given other text or left out; new ones for mod sections) and node colours (a node's glow and hover card in a colour of
// its own, or its section's). Incoming link tints are separate. Client only. look.cpp is the game side (sigdb
// client.d/skills-look.json, features skills.labels, skills.node_colors and skills.link_colors). Pure logic in look_logic.h.
#pragma once

#include <cstdint>
#include <string>
#include <unordered_map>
#include <vector>

#include "kiln_api.h"
#include "look_logic.h"
#include "tooltip_values.h"
#include "services/kiln_skills_canvas.h"

namespace kiln::skills::look {

// kiln_plugin_main resolves the client features and installs their hooks. They pass through until ready().
void init(const KilnApi* api, KilnOwner owner);

// on_ready: turns them on.
void ready(bool node_texts);

// Kiln's exit callback closes label draws and releases their reservations after the last reader.
void shutdown_labels();

// The labels the mods define, in apply order (mod id, then definition order). Any thread; the page draws them from its
// next frame.
void set_labels(std::vector<LabelDef> defs);

// Node and incoming-link colours by node id, including section defaults. Any thread.
void set_colors(std::unordered_map<uint32_t, NodeColor> colors, LinkColors links);

// Prepared descriptions, replaced whenever a new tree is served or the old one is removed.
void set_descriptions(tooltip::Descriptions descriptions);

bool labels_on();
bool colors_on();

// The labels the page draws now (the game's, as the mods changed them, then the mods' own), with their canvas points.
// KILN_ERR_UNAVAILABLE: skills.labels is off here. KILN_ERR_NOT_FOUND: the game's UI is not loaded yet. Any thread.
KilnResult labels(std::vector<KilnSkillsCanvasLabel>* out);

}  // namespace kiln::skills::look

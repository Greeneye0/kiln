// SPDX-License-Identifier: MIT
// kiln.visuals, the swinging lines of the figure in the inventory, at the barber and in character creation: room for 256
// instead of the game's 32, and nothing is written past the room (client only; capability row visuals.figure_lines).
#pragma once

#include "kiln_api.h"

namespace kfl {

void lines_init(const KilnApi* api, KilnOwner owner);  // in kiln_plugin_main, before the game makes the figure's scene
void lines_ready();                                    // the log's line about lines without a place, when a mod brings files

}  // namespace kfl

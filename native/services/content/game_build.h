// SPDX-License-Identifier: MIT
// kiln.content's messages about a name the running build's game data lacks (b-332), through its core table (g_api):
//   this game build's data has no perk named "Perk_Resistance_Poison_T2" (game build 26430625; a newer or older game build may have it)
// The wording and how the running build is read (Kiln's record of the exe, as the core reads it) are shared:
// services/game_build_name.h. Header-only: the host tests that include the content sources link nothing more.
#pragma once

#include <string>

#include "../game_build_name.h"
#include "content.h"

namespace kc {

using kgb::kUnverifiedGameBuild;

// The running game build's name, read once per core table (the exe does not change while it runs; host tests swap tables).
inline std::string running_game_build() { return kgb::running_game_build(g_api); }

// The one line for a name the running build's game data lacks. what: "perk", "item", "template, sequence or perk", ...
inline std::string no_named(const std::string& what, std::string name) { return kgb::no_named(g_api, what, std::move(name)); }

}  // namespace kc

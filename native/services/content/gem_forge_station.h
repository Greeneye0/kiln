// SPDX-License-Identifier: MIT
// The station "gem-forge" of a recipe definition (since 1.0): the game's Gem Forges. No recipe of the game is crafted at
// one; Kiln owns one workshop for all of them, shared by every mod. nc_define rewrites the name to that workshop before it
// keeps the definition's text, so what a player's game is sent is the "workshop:<guid>" form every Kiln since
// 0.2.0-dev.29 reads. Kiln.Content's GemForgeRecipes has the same constants (Kiln.Blocks.Tests compares the two);
// Kiln.Blocks' GemForgeStation gives the forges the workshop while a recipe names it. Plain logic, host-tested by
// tests/gem_forge_station_test.cpp.
#pragma once
#include <algorithm>
#include <cctype>
#include <string>

namespace kc::gem_forge {

inline constexpr const char* kStation = "gem-forge";
// kiln-game-value: not a game value: Kiln's own workshop (its id is the GUID's FNV-1a, as for a mod's own workshop)
inline constexpr const char* kWorkshop = "workshop:b4846321-52b5-5aa7-b92c-f8874d9f0f55";
// The Workbench's workshop, whose menu's tabs the forge's menu copies, and the game's Gem Forge item, whose name titles it.
inline constexpr const char* kMenu = "0x4da88f73";
inline constexpr const char* kItem = "_Prop_T7_Player_GemForge";

inline bool is_station(std::string s) {
    std::transform(s.begin(), s.end(), s.begin(), [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
    return s == kStation;
}

// Rewrites a recipe definition whose "station" is "gem-forge"; any other is left as it is. False + *error: it also gives a
// key that is the shared workshop's, not one recipe's.
template <class Json>
bool lower(Json& j, std::string* error) {
    const auto at = j.find("station");
    if (at == j.end() || !at->is_string() || !is_station(at->template get<std::string>())) return true;
    for (const char* k : {"menu", "stationItem", "npcWorkshop", "workshopNameTag"})
        if (j.contains(k)) {
            *error = std::string("\"") + k + "\" is not for a recipe at \"gem-forge\": every mod's recipes there share one menu, Kiln's";
            return false;
        }
    j["station"] = kWorkshop;
    j["menu"] = kMenu;
    j["stationItem"] = kItem;
    return true;
}

}  // namespace kc::gem_forge

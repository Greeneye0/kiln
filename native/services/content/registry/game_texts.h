// SPDX-License-Identifier: MIT
#pragma once

#include <cstdint>
#include <map>
#include <string>
#include <vector>

namespace kc {

// Both identifiers come from the same resolved GameStart entry. A numeric match alone is insufficient.
struct GameTextRow {
    std::string registry, id;
    uint32_t num;
    std::string slot;
    std::map<std::string, std::string> texts;
    std::string mods, guid;
};

void nc_registry_game_texts(const std::vector<GameTextRow>& rows, std::map<std::string, std::string>* failed);
bool nc_registry_game_text_slot(const std::string& slot, const std::map<std::string, std::string>& texts, std::string* why);
uint32_t nc_registry_game_text_reason(const std::string& registry, std::string* why);

}  // namespace kc

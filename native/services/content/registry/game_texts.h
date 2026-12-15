// SPDX-License-Identifier: MIT
#pragma once

#include <cstdint>
#include <functional>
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
    uint64_t owner = 0;  // this start's submitting code owner, never a value from IR or the network
    bool broadcast = false;  // server-side mod, subject to ContentSync eligibility
};

using GameTextCatalog = std::map<std::string, std::pair<uint32_t, std::string>>;
void nc_game_text_catalog(GameTextCatalog catalog, std::function<GameTextCatalog()> prepare = {});
void nc_game_text_owner_gone(uint64_t owner);
void nc_registry_game_texts(const std::vector<GameTextRow>& rows, std::map<std::string, std::string>* failed);
bool nc_registry_game_text_slot(const std::string& slot, const std::map<std::string, std::string>& texts, std::string* why);
uint32_t nc_registry_game_text_reason(const std::string& registry, std::string* why);

}  // namespace kc

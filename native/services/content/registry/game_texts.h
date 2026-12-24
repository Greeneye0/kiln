// SPDX-License-Identifier: MIT
#pragma once

#include <cstdint>
#include <functional>
#include <map>
#include <string>
#include <vector>

namespace kc {

// GameStart resolves the item number and object GUID, the perk resource GUID and its hash, or the buffTypeId.
struct GameTextRow {
    std::string registry, id;
    uint32_t num;
    std::string slot;
    std::map<std::string, std::string> texts;
    std::string mods, guid;
    uint64_t owner = 0;  // this start's submitting code owner, never a value from IR or the network
    bool broadcast = false;  // server-side mod, subject to ContentSync eligibility
};

// One lore note: a page of the game's journal, or the note of an object in the world that the journal holds no page for
// (model::lore_notes, the one enumeration; the registry "lore" and the text lookup both use it).
struct LoreNote {
    std::string id;    // "game:lore_<8 hex page id>" | "game:lore_<template name>"
    uint32_t num = 0;  // the page's entryId; a world note: FNV-1a 32 of its template's GUID bytes
    std::string guid;  // a world note's template GUID ("" for a journal page)
    uint32_t title_tag = 0, text_tag = 0;  // the game's loca tags the journal and the note window look up
    bool journal = false;
    uint32_t collection_id = 0, category_id = 0, page_index = 0, collection_tag = 0;  // a journal page's
    bool operator==(const LoreNote&) const = default;
};
// Lists the notes from the game's data as it is now (false + *why: not readable here yet). Set once by the registry stage.
using LoreSource = std::function<bool(std::vector<LoreNote>* out, std::string* why)>;

using GameTextCatalog = std::map<std::string, std::pair<uint32_t, std::string>>;
inline bool is_game_text_registry(const std::string& registry) {
    return registry == "items" || registry == "perks" || registry == "buffs" || registry == "lore";
}
void nc_game_text_catalog(GameTextCatalog catalog, std::function<GameTextCatalog()> prepare = {});
void nc_lore_source(LoreSource source);
void nc_lore_catalog(std::vector<LoreNote> notes);  // host tests: the catalog itself
void nc_game_text_owner_gone(uint64_t owner);
void nc_registry_game_texts(const std::vector<GameTextRow>& rows, std::map<std::string, std::string>* failed);
// The lore texts of the live changes, replacing the last set (a row's num is 0: the note is found by its id). Caller holds
// store_mutex(). A pointer newcontent.cpp sets, so that registry_live.cpp links alone in host tests.
inline void (*nc_live_lore_texts_hook)(const std::vector<GameTextRow>& rows) = nullptr;
bool nc_registry_game_text_slot(const std::string& registry, const std::string& slot, const std::map<std::string, std::string>& texts, std::string* why);
uint32_t nc_registry_game_text_reason(const std::string& registry, std::string* why);

}  // namespace kc

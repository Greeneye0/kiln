// SPDX-License-Identifier: MIT
// The recipes and items a mod registered, for the game's knowledge table (recipes since 0.2.0-dev.32.3, items since
// 0.2.0-dev.33.4). The game marks a recipe "new" in its crafting menus until the player's knowledge has flag 0 on the
// recipe's id (the row's hover sends it), and an item "new" in the backpack until the player's knowledge has flag 2 on the
// item's id and the client's item knowledge has a row for it (docs/re/content.md 8.4b). The server keeps those flags only for
// ids its knowledge table lists, and the table is built at start, before any recipe or item registers (docs/re/quests.md
// "The crafting menu's new mark"). So kiln.content writes down every recipe and item a mod registered, and kiln.knowledge's
// boot build gives each of them the player object the game's own have (and each item its ItemKnowledge row), from the next
// start (native/services/quests/questpack.cpp auto_recipe_knowledge, auto_item_knowledge, auto_item_rows).
//   kiln/data/kiln-quests/native/<mod>.recipes.json:
//       {"format": 1, "comment": "...", "recipes": ["0x<id>", ...], "items": ["0x<id>", ...]}
// "items" is left out while the mod has none, and a reader that does not know it (an older Kiln) skips it.
// The record only grows: a recipe or item a mod no longer has keeps an unused object until the file is deleted (harmless: the
// game's save keeps only flags a player has, and a load drops ids the table does not list).
// The writer is newcontent.cpp (kiln-content.dll), the reader native_pack.cpp (kiln-quests.dll). Both include this header,
// so they agree on the format. Portable: the host tests use it as is.
#pragma once
#include <cstdint>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <set>
#include <string>

#include "nlohmann/json.hpp"

namespace kiln::recipe_knowledge {

constexpr int kFormat = 1;
// At most this many ids are read from each list of one mod's file, and written to the whole file (recipes and items
// together: a damaged or hostile file stays bounded).
constexpr size_t kMaxPerMod = 65536;
// At most this many bytes are read from one file: kMaxPerMod ids as serialize writes them are about 1.2 MB.
constexpr size_t kMaxFileBytes = 2u << 20;
constexpr const char* kComment =
    "the recipes and items this mod registered, written by Kiln (kiln.content) so that the game's crafting menus and backpack clear their "
    "\"new\" mark on them from the next start: docs/kiln/services/content.md \"New marks\". Safe to delete: Kiln writes it again.";

// The file's name beside the quests' code export (kiln/data/kiln-quests/native/).
inline std::string file_name(const std::string& mod) { return mod + ".recipes.json"; }

inline nlohmann::ordered_json id_list(const std::set<uint32_t>& ids) {
    nlohmann::ordered_json list = nlohmann::ordered_json::array();
    for (uint32_t id : ids) {
        char b[16];
        std::snprintf(b, sizeof b, "0x%08x", id);
        list.push_back(b);
    }
    return list;
}

// The record's text: the recipes' list always (an older reader needs it), the items' list when the mod has any.
inline std::string serialize(const std::set<uint32_t>& recipes, const std::set<uint32_t>& items = {}) {
    nlohmann::ordered_json doc = {{"format", kFormat}, {"comment", kComment}, {"recipes", id_list(recipes)}};
    if (!items.empty()) doc["items"] = id_list(items);
    return doc.dump(2) + "\n";
}

// A file's text, at most kMaxFileBytes (read in pieces: a file that grows while it is read stops there). False: it is
// missing, cannot be read, or is bigger.
inline bool read(const std::filesystem::path& file, std::string* text) {
    text->clear();
    std::ifstream in(file, std::ios::binary);
    if (!in) return false;
    char buffer[8192];
    while (in) {
        in.read(buffer, sizeof buffer);
        const size_t n = static_cast<size_t>(in.gcount());
        if (text->size() + n > kMaxFileBytes) {
            text->clear();
            return false;
        }
        text->append(buffer, n);
    }
    if (in.bad()) {
        text->clear();
        return false;
    }
    return true;
}

namespace detail {
// The record's shape read as it streams by, with no document in memory: at the top an object with "format" (the integer 1)
// and "recipes" (an array), and optionally "items" (an array); the strings directly in those arrays are the ids; everything
// else is skipped. The nesting is bounded, and so are the ids kept.
struct Reader : nlohmann::json_sax<nlohmann::json> {
    using json = nlohmann::json;
    static constexpr int kMaxDepth = 16;
    std::set<uint32_t> ids, item_ids;
    std::set<uint32_t>* list = nullptr;  // the top array being read: ids (recipes) or item_ids (items); null: none
    int depth = 0;
    bool top_object = false, format_ok = false, have_recipes = false;
    std::string top_key;  // the last key of the top object

    // a value of the top object's `top_key` that is not what the format wants there
    void other_value() {
        if (depth != 1) return;
        if (top_key == "format") format_ok = false;
        if (top_key == "recipes") have_recipes = false, ids.clear();
        if (top_key == "items") item_ids.clear();
    }
    bool scalar() {
        if (depth == 0) return false;  // the document is no object
        other_value();
        return true;
    }
    bool number(bool one) {
        if (depth == 0) return false;
        if (depth == 1 && top_key == "format") format_ok = one;
        else other_value();
        return true;
    }
    bool null() override { return scalar(); }
    bool boolean(bool) override { return scalar(); }
    bool number_integer(number_integer_t v) override { return number(v == kFormat); }
    bool number_unsigned(number_unsigned_t v) override { return number(v == static_cast<number_unsigned_t>(kFormat)); }
    bool number_float(number_float_t, const string_t&) override { return scalar(); }
    bool binary(binary_t&) override { return scalar(); }
    bool string(string_t& s) override {
        if (depth == 0) return false;
        if (!(list && depth == 2)) return scalar();
        if (list->size() >= kMaxPerMod) return true;
        if (s.size() < 3 || s.size() > 10 || s[0] != '0' || (s[1] != 'x' && s[1] != 'X') ||
            s.find_first_not_of("0123456789abcdefABCDEF", 2) != std::string::npos)
            return true;
        uint32_t id = 0;
        for (size_t i = 2; i < s.size(); ++i) {
            const char c = s[i];
            id = id << 4 | static_cast<uint32_t>(c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10);
        }
        if (id) list->insert(id);
        return true;
    }
    bool start_object(std::size_t) override {
        other_value();
        if (++depth > kMaxDepth) return false;
        if (depth == 1) top_object = true;
        return true;
    }
    bool key(string_t& k) override {
        if (depth == 1) top_key = k;
        return true;
    }
    bool end_object() override {
        --depth;
        return true;
    }
    bool start_array(std::size_t) override {
        if (depth == 0) return false;  // the document is no object
        if (depth == 1 && top_key == "recipes") {
            have_recipes = true;
            list = &ids;
            ids.clear();
        } else if (depth == 1 && top_key == "items") {
            list = &item_ids;
            item_ids.clear();
        } else {
            other_value();
        }
        return ++depth <= kMaxDepth;
    }
    bool end_array() override {
        if (--depth == 1) list = nullptr;
        return true;
    }
    bool parse_error(std::size_t, const std::string&, const nlohmann::detail::exception&) override { return false; }
};
}  // namespace detail

// The ids of a file's text: an id that is not "0x" and 1..8 hex digits, or is 0, is skipped. A text that is not this
// format gives none. Returns false for no usable document (unreadable JSON, another format, over kMaxFileBytes, nested
// deeper than 16). Never throws on the text, and keeps at most kMaxPerMod ids of each list. `out`: the recipes; `items`
// (optional): the items, none when the file has no "items" list (an older file).
inline bool parse(const std::string& text, std::set<uint32_t>* out, std::set<uint32_t>* items = nullptr) {
    if (text.size() > kMaxFileBytes) return false;
    detail::Reader reader;
    bool ok = false;
    try {
        ok = nlohmann::json::sax_parse(text, &reader, nlohmann::json::input_format_t::json, true, true);
    } catch (const std::exception&) {
        return false;
    }
    if (!ok || !reader.top_object || !reader.format_ok || !reader.have_recipes) return false;
    for (const uint32_t id : reader.ids) {
        if (out->size() >= kMaxPerMod) break;
        out->insert(id);
    }
    if (items)
        for (const uint32_t id : reader.item_ids) {
            if (items->size() >= kMaxPerMod) break;
            items->insert(id);
        }
    return true;
}

}  // namespace kiln::recipe_knowledge

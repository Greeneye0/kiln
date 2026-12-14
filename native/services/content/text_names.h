// SPDX-License-Identifier: MIT
// kiln.content's text languages and item names (text_language() / item_name(), since 0.2.0-dev.32.17), the part without
// the game (newcontent.cpp reads the pool and calls the game's lookups; tests/text_test.cpp checks both).
//
// The game's text pool (LocaPool, docs/re/content.md section 8.1) keeps the selected language (the settings' choice) and
// its table in one slot, the fallback language (En_Us, written when the game makes the pool) and its table in another,
// and its lookup searches the selected table first, then the fallback one. A slot whose language has no table (the game
// ships none for it, or it is still loading) has a null table pointer: the player then sees the fallback language. The
// offsets come from sigdb per build (content.loca_tables).
#pragma once
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <string>
#include <unordered_map>

#include "services/kiln_content.h"

namespace kc::textnames {

// What one read of the pool found.
struct PoolRead {
    bool ok = false;                // every field was readable
    uint32_t selected = 0, fallback = 0;
    uint64_t selected_table = 0, fallback_table = 0;  // the slots' table pointers (0: none loaded)
};

// The language the game's texts come in: the selected one while its table is loaded, else the fallback one (the game's
// lookup turns to it next). Language 0 is no language: the fallback one too.
inline uint32_t effective(const PoolRead& r) { return r.selected && r.selected_table ? r.selected : r.fallback; }

inline uint32_t flags_of(const PoolRead& r) {
    return (r.selected_table ? uint32_t{KILN_CONTENT_TEXT_SELECTED_LOADED} : 0u) |
           (r.fallback_table ? uint32_t{KILN_CONTENT_TEXT_FALLBACK_LOADED} : 0u);
}

// The values are the game's languages: `languages` is how many keen::LanguageId has (0: the reflection has none, then
// only "some fallback" is asked for). A pool that fails this is not laid out as sigdb says: nothing is answered.
inline bool sane(const PoolRead& r, size_t languages) {
    if (!r.ok || !r.fallback) return false;
    return !languages || (r.selected < languages && r.fallback < languages);
}

// The tables a copy of item names was made for: a language change or a table loaded or freed makes another.
struct TableKey {
    uint32_t selected = 0, fallback = 0;
    uint64_t selected_table = 0, fallback_table = 0;
    bool operator==(const TableKey&) const = default;
};
inline TableKey key_of(const PoolRead& r) { return {r.selected, r.fallback, r.selected_table, r.fallback_table}; }

// Whether a copy needs its own fallback-language texts: the selected language is another one. Also while the selected
// language has no table: the game's own texts are then the fallback language's, but Kiln's texts of new items still
// follow the selected language (the loca hook answers in the pool's language), so the shown text is not the fallback one.
inline bool wants_fallback_text(const PoolRead& r) { return r.selected != r.fallback; }

// One item's names: the text in the effective language and in the fallback one (the same text when those are one).
struct NameEntry {
    std::string shown, fallback;
    bool has_shown = false, has_fallback = false;
};

// item_name()'s copy: made on the game client's main thread, read from any thread.
struct NameCopy {
    TableKey key;
    uintptr_t world = 0;   // the client world whose registry it lists
    std::unordered_map<uint32_t, NameEntry> names;  // item id -> names (items without a name tag are not in it)
    size_t named = 0;      // entries with a shown name
};

// An item's name from a copy that matches the tables now. KILN_OK with the text; KILN_ERR_NOT_FOUND when the item is not
// in the registry or has no text in that language.
inline KilnResult answer(const NameCopy& c, uint32_t item, uint32_t flags, std::string* out) {
    out->clear();
    const auto it = c.names.find(item);
    if (it == c.names.end()) return KILN_ERR_NOT_FOUND;
    const NameEntry& e = it->second;
    const bool fb = flags & KILN_CONTENT_ITEM_NAME_FALLBACK;
    if (fb ? !e.has_fallback : !e.has_shown) return KILN_ERR_NOT_FOUND;
    *out = fb ? e.fallback : e.shown;
    return KILN_OK;
}

// A text out to a caller's buffer: NUL-terminated, cut at cap (between bytes: the game's own text() does the same),
// *len the whole length. KILN_ERR_BUFFER_TOO_SMALL when it did not fit (no buffer: the length only).
inline KilnResult copy_out(const std::string& text, char* buf, size_t cap, size_t* len) {
    if (len) *len = text.size();
    if (buf && cap) {
        const size_t n = text.size() < cap - 1 ? text.size() : cap - 1;
        std::memcpy(buf, text.data(), n);
        buf[n] = 0;
    }
    return buf && cap > text.size() ? KILN_OK : KILN_ERR_BUFFER_TOO_SMALL;
}

// "en-us" into a fixed field: NUL-terminated, cut to fit.
template <size_t N>
void put_key(char (&dst)[N], const std::string& key) {
    const size_t n = key.size() < N - 1 ? key.size() : N - 1;
    std::memcpy(dst, key.data(), n);
    dst[n] = 0;
}

}  // namespace kc::textnames

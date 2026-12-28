// SPDX-License-Identifier: MIT
// gate: binder saves (the record of one piece of furniture in the world save: bytes in, bytes out; the hooks that hand it the game's records are not here)
#pragma once
#include <algorithm>
#include <array>
#include <cstdint>
#include <cstring>
#include <optional>
#include <span>

// Furniture the game already has that holds items, in the game's world save.
//
// The game writes each placed piece by its template's family. The writer of a cabinet knows no items, so a cabinet that
// holds something is written by the chest's writer, as one of the game's own storage boxes, with the item that placed
// the cabinet kept in it. Whoever opens the world without the mod, or without Kiln, finds a chest with everything in it.
// With the mod the item says which piece it was, and it is that piece again. A piece that holds nothing is written as
// what it is.
namespace ksaves::furniture {

using Guid = std::array<uint8_t, 16>;

inline constexpr uint32_t kPageSlots = 8;      // one inventory entity holds 8 stacks
inline constexpr uint32_t kMaxPages = 16;      // InventorySetup links 16 of them

// Offsets in the game's records, from the signature database, and the chests' family, by its name in the game's types. Two forms: the one it builds for a save ("w") and the one
// it reads out of a file ("r"). The item and the name are at the same place in both.
struct Layout {
    uint8_t chest_family = 0;    // keen::ecs::TemplateFamily, Container
    uint32_t size = 0;           // bytes of a record, the longer of the two
    uint32_t used_item = 0;      // u32 item id, u8 "there is one" at used_item_set
    uint32_t used_item_set = 0;
    uint32_t name = 0;           // u64: its name, as the hash of the text (FNV-1a), and u8 "there is one" at name_set
    uint32_t name_set = 0;
    uint32_t template_ref = 0;   // u16. w: the template's place in the running world + 1. r: its line in the file's table
    uint32_t w_chain = 0;        // w: {first page*, last page*, u64 count}
    uint32_t w_page_next = 0;    // in a page of the chain: the next page*. The last one's isn't read
    uint32_t w_page_stacks = 0;  // in a page of the chain: u8, how many stacks it holds
    uint32_t r_pages = 0;        // r: {u8 pages, u32 first stack at +4, u32 stacks at +8}
    uint32_t stack_size = 0;     // r: one stack in the file's list
    uint32_t stack_slot = 0;     // r: u8, page * 8 + slot
};

template <class T>
inline T load(const uint8_t* p, uint32_t at) {
    T v;
    std::memcpy(&v, p + at, sizeof v);
    return v;
}
template <class T>
inline void store(uint8_t* p, uint32_t at, T v) {
    std::memcpy(p + at, &v, sizeof v);
}

inline constexpr uint32_t pages_for(uint32_t slots) { return (slots + kPageSlots - 1) / kPageSlots; }

// ---- the game's own storage boxes ----

struct Box {
    Guid guid{};
    uint16_t place = 0;  // the template's place in the running world + 1, as a record names it; 0: not in this world
    uint8_t slots = 0;
};

// The smallest box with room for that many slots. With more than the largest has: the largest. The game keeps every
// saved page of a box, also the ones past its own size, so nothing is lost; its window may not show them all.
inline const Box* box_for(std::span<const Box> boxes, uint32_t slots) {
    const Box* fits = nullptr;
    const Box* largest = nullptr;
    for (const auto& b : boxes) {
        if (!b.place || !b.slots) continue;
        if (!largest || b.slots > largest->slots) largest = &b;
        if (b.slots >= slots && (!fits || b.slots < fits->slots)) fits = &b;
    }
    return fits ? fits : largest;
}

// ---- writing ----

struct Contents {
    uint32_t pages = 0, stacks = 0;
    uint64_t name = 0;  // 0: none
    // What a piece's own writer would drop: the items, and the name a player gave it. `titles`, sorted: the names mods give their pieces by themselves. An
    // empty piece with one of those gets it again at the next load, and is written as what it is.
    bool needs_box(std::span<const uint64_t> titles) const { return stacks != 0 || (name && !std::binary_search(titles.begin(), titles.end(), name)); }
};

// What the chest's writer put into a record it built; nothing when the chain isn't one the game makes.
inline std::optional<Contents> contents(const uint8_t* record, const Layout& at) {
    Contents c;
    const auto count = load<uint64_t>(record, at.w_chain + 16);
    if (count > kMaxPages) return std::nullopt;
    const uint8_t* page = nullptr;
    for (; c.pages < count; ++c.pages) {
        page = c.pages ? load<const uint8_t*>(page, at.w_page_next) : load<const uint8_t*>(record, at.w_chain);
        if (!page) return std::nullopt;
        const auto stacks = load<uint8_t>(page, at.w_page_stacks);
        if (stacks > kPageSlots) return std::nullopt;
        c.stacks += stacks;
    }
    if (page != load<const uint8_t*>(record, at.w_chain + 8)) return std::nullopt;
    c.name = load<uint8_t>(record, at.name_set) ? load<uint64_t>(record, at.name) : 0;
    return c;
}

// Makes the record one of the game's boxes. It never leaves the piece's own template in the chest's part of the save:
// without Kiln the game would build the cabinet from it, find no room for items and drop them. False: no box to name.
inline bool write_as_box(uint8_t* record, const Layout& at, std::span<const Box> boxes, uint32_t pages) {
    const Box* box = box_for(boxes, pages * kPageSlots);
    if (!box) return false;
    store<uint16_t>(record, at.template_ref, box->place);
    return true;
}

// One piece's turn in a save. `own` is its family, `chest` the chests'. `game` stands for the game's functions:
//   std::optional<uint8_t> saved()   the family of the record it has now
//   bool due()                       the game would write it (it has none, or it changed)
//   void drop()                      takes that record out, whatever part it is in
//   int write(uint8_t family)        that family's status (0 for success)
//   bool boxed(const R&)             the chest's writer made a record that needs_box() and write_as_box() was done on it
//
// The game never changes a piece's family, so none of its writers looks at what kind of record it finds: the chest's
// writer on a cabinet's record writes past its end. So the old record always goes first, and a piece has one record or
// none, never two.
template <class Game>
auto write_piece(Game& game, uint8_t own, uint8_t chest) {
    auto had = game.saved();
    if (had && *had != own && *had != chest) {
        // A replacement can have the same id and even the same change counter. Only the game's
        // own removal routine knows the old stride. Never ask it to act on a torn handle.
        if (!game.can_remove(*had)) return -1;
        game.drop();
        if (game.saved()) return -1;
        had.reset();
    }
    if (had && !game.due()) return game.write(*had);  // the game sees itself that there is nothing to do
    if (!game.has_room()) {  // no inventory: an empty piece that never got one, and the chest's writer would log an error for it
        if (had && *had != own) game.drop();
        // With no conversion the game's result is already in its output buffer. A failure
        // here is the game's to handle, just as for a prop a mod has never named.
        const int status = game.write(own);
        return status > 0 && (!had || *had == own) ? 0 : status;
    }
    if (had && *had != chest) game.drop();
    auto r = game.write(chest);
    if (r || game.boxed(r)) return r;
    // Only a confirmed empty record can go through the piece's own writer. Never hide a writer error.
    if (game.saved()) game.drop();
    return game.write(own);
}

// ---- reading ----

struct Piece {
    uint32_t item = 0;  // the item that places it
    Guid guid{};        // its template
    uint8_t slots = 0;  // what the mod says it holds
    uint64_t title = 0; // the name the mod gives it until a player does, as a record has it; 0: none
};

struct Back {
    const Piece* piece = nullptr;
    uint8_t pages = 0;   // what the record says from now on
    uint8_t slots = 0;   // InventorySetup.genericSlotCount: never less than the pages, or the game adds pages up to 16
};

// Whether a chest in the file is a piece of furniture that held items: one of the game's boxes, placed by the item of a
// piece a mod gives storage. Anything else, and anything that can't be read, stays the game's: it is a chest then.
// `stacks`: the file's whole list of stacks. Empty pages past what the piece holds go (a 48 slot piece is saved as the 56 slot
// box, which the game fills up to its own size when it runs without the mod); a page with something in it never does.
inline std::optional<Back> comes_back(const uint8_t* record, const Layout& at, const Guid& stored, std::span<const Box> boxes,
                                      std::span<const Piece> pieces, std::span<const uint8_t> stacks) {
    if (std::none_of(boxes.begin(), boxes.end(), [&](const Box& b) { return b.guid == stored; })) return std::nullopt;
    if (!load<uint8_t>(record, at.used_item_set)) return std::nullopt;
    const auto item = load<uint32_t>(record, at.used_item);
    const auto it = std::find_if(pieces.begin(), pieces.end(), [&](const Piece& p) { return item && p.item == item; });
    if (it == pieces.end() || !it->slots || it->slots > kMaxPages * kPageSlots) return std::nullopt;

    const uint32_t pages = load<uint8_t>(record, at.r_pages);
    const uint64_t first = load<uint32_t>(record, at.r_pages + 4), count = load<uint32_t>(record, at.r_pages + 8);
    if (pages > kMaxPages || count > kPageSlots * kMaxPages || at.stack_slot >= at.stack_size ||
        first + count > stacks.size() / at.stack_size) return std::nullopt;
    std::array<bool, kMaxPages * kPageSlots> occupied{};
    uint32_t used = 0;
    for (uint64_t i = first; i < first + count; ++i) {
        const auto slot = stacks[i * at.stack_size + at.stack_slot];
        if (slot >= occupied.size() || occupied[slot]) return std::nullopt;
        occupied[slot] = true;
        used = std::max<uint32_t>(used, slot / kPageSlots + 1);
    }

    Back b;
    b.piece = &*it;
    b.pages = static_cast<uint8_t>(std::max(used, std::min(pages, pages_for(it->slots))));
    b.slots = static_cast<uint8_t>(std::max<uint32_t>(pages_for(it->slots), b.pages) * kPageSlots);
    return b;
}

inline void set_pages(uint8_t* record, const Layout& at, uint8_t pages) { store<uint8_t>(record, at.r_pages, pages); }

}  // namespace ksaves::furniture

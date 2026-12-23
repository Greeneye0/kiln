// SPDX-License-Identifier: MIT
// gate: binder definitions (gives a world a larger template table before its first template and puts the game's own back before the world is torn down)
// kiln.content: the template room (0.2.0-dev.33.29; docs/kiln/services/gamedata.md "Template room"). A world's template table
// holds 13,000 places, the game uses about 12,450 of them, and the GUID map beside it has the same limit and cannot grow
// (docs/re/gamedata.md "Templates"). Before a world's first template, and only when this start needs it, Kiln points the table
// at a zeroed block of its own with 16,384 places and raises the map's limit with it. Before the world is torn down the game's
// own table goes back: with more than 13,000 places the game would free the block through an allocator that is not there.
// Saves hold GUIDs, never a place in this table, so a world made with the larger table loads without Kiln.
// This file is the whole mechanism over a guarded reader and writer (portable, host-tested); gamedata_template_room.cpp is its
// use and gamedata_span_arena.cpp's two hooks call it (RegisterTemplateInfo and DestroyTemplateStorage; no hook of its own).
#pragma once

#include <algorithm>
#include <array>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <map>
#include <mutex>
#include <set>
#include <string>
#include <vector>

#include "gamedata_span_arena.h"  // MemoryOps, SlabAllocator and their guarded defaults

namespace kc::gd::template_room {

using Guid = std::array<uint8_t, 16>;

// kiln-game-value: not a game value: Kiln's own table size (16,384 x 0xA8 bytes, 2.6 MiB a world)
inline constexpr uint64_t kPlaces = 16384;
// kiln-game-value: not a game value: Kiln's own margin, fewer free places than this in the game's table and the larger one is used
// (not fewer than gamedata_clones.cpp keeps free of stand-ins for missing mods: else those would be refused in a table that
// never becomes the larger one)
inline constexpr uint64_t kSpare = 64;
// kiln-game-value: not a game value: Kiln's own bound on the blocks it keeps (two worlds live at once when hosting)
inline constexpr size_t kMaxBlocks = 8;

// Offsets and sizes of the running build, all from sigdb (feature gamedata.template_table_layout). `storage` below is the
// world's template storage (what the holder RegisterTemplateInfo is given points to); the table header is at storage +
// tmpl_array: {data, count, capacity, grow, allocator} then the game's own inline block. The GUID map is at storage + map:
// {allocator, bits, slots, ..., keys, values, limit u32, count u32}.
struct Layout {
    int64_t tmpl_array = -1;  // gamedata/tmpl.array
    int64_t map = -1;         // gamedata/tmap.map
    int64_t count = -1;       // gamedata/tarr.count
    int64_t cap = -1;         // gamedata/tarr.cap
    int64_t grow = -1;        // gamedata/tarr.grow
    int64_t alloc = -1;       // gamedata/tarr.alloc
    int64_t inline_buf = -1;  // gamedata/tarr.inline_buf
    int64_t slots = -1;       // gamedata/tmap.slots
    int64_t limit = -1;       // gamedata/tmap.limit
    int64_t map_count = -1;   // gamedata/tmap.count
    int64_t slots_abs = -1;   // gamedata/tmap.slots_abs: map + slots, as RegisterTemplateInfo reads it
    int64_t count_abs = -1;   // gamedata/tmap.count_abs: map + count, as RegisterTemplateInfo counts it
    int64_t inline_cap = -1;  // gamedata/tmpl.inline_cap: the game's own places
    int64_t record = -1;      // gamedata/tinfo.size: bytes of one TemplateInfo, its GUID first

    bool valid() const {
        constexpr int64_t kWord = 8, kFar = int64_t{1} << 28;
        if (tmpl_array <= 0 || tmpl_array > kFar || tmpl_array % kWord) return false;
        // the header's five words, then the inline block
        if (count != kWord || cap != 2 * kWord || grow != 3 * kWord || alloc != 4 * kWord || inline_buf != 5 * kWord) return false;
        if (inline_cap < 16 || static_cast<uint64_t>(inline_cap) >= kPlaces) return false;
        if (record < static_cast<int64_t>(sizeof(Guid)) || record > 0x1000 || record % kWord) return false;
        // the map behind the table's own block, its limit and count one aligned word
        if (map % kWord || map < tmpl_array + inline_buf + inline_cap * record || map > kFar) return false;
        if (slots <= 0 || slots > 0x100 || slots % kWord || limit <= 0 || limit > 0x100 || limit % kWord || map_count != limit + 4)
            return false;
        return slots_abs == map + slots && count_abs == map + map_count;
    }
};

enum class Decision : uint8_t {
    Game,    // the game's own table: it holds what this start needs
    Larger,  // the table is Kiln's block now (or already was)
    Refused,  // the larger table is needed and cannot be used: `why`
};
struct Outcome {
    Decision decision = Decision::Game;
    std::string why;  // Refused only
};

// One per process. Worlds are on their own threads (two when hosting): the blocks are kept under a lock, a world's own words
// are only written on the thread that builds or destroys it. A block is kept for the next world instead of being freed, so a
// late read of a destroyed world's table never hits freed memory.
class Manager {
   public:
    Manager(const Layout& layout, span_arena::MemoryOps mem = span_arena::default_memory_ops(),
            span_arena::SlabAllocator alloc = span_arena::default_slab_allocator())
        : l_(layout), mem_(mem), alloc_(alloc) {}
    Manager(const Manager&) = delete;
    Manager& operator=(const Manager&) = delete;

    const Layout& layout() const { return l_; }

    // Before a world's first template (its count is 0). `need`: the templates this start asks the world to hold; `off`: why
    // the larger table may not be used (empty: it may). Every check comes before the first write; a failed write is undone.
    Outcome first_template(uintptr_t storage, uint64_t need, const std::string& off) {
        const uintptr_t table = storage + static_cast<uintptr_t>(l_.tmpl_array);
        Header h;
        if (!l_.valid() || !storage) return refuse(need, "the template table layout is not verified");
        if (!read_header(table, &h)) return refuse(need, "the world's template table cannot be read");
        if (ours(h.data)) return {Decision::Larger, {}};
        if (!needed(need)) return {};
        if (!off.empty()) return {Decision::Refused, off};
        const uintptr_t game_data = table + static_cast<uintptr_t>(l_.inline_buf);
        const uint64_t own = static_cast<uint64_t>(l_.inline_cap);
        const char* odd = h.count != 0       ? "it already holds templates"
                          : h.data != game_data ? "its data is not the game's own block"
                          : h.cap != own        ? "its capacity is not the game's"
                          : h.alloc != 0        ? "it has an allocator"
                                                : nullptr;
        const uintptr_t map = storage + static_cast<uintptr_t>(l_.map);
        uint64_t limit_word = 0, slots = 0;
        if (!odd && (!read_word(map + static_cast<uintptr_t>(l_.limit), &limit_word) ||
                     !read_word(map + static_cast<uintptr_t>(l_.slots), &slots)))
            odd = "its GUID map cannot be read";
        // the limit in the low half, the count in the high half: the game's limit and no entry yet
        if (!odd && limit_word != own) odd = "its GUID map's limit is not the game's, or the map already holds entries";
        // kiln-game-value: not a game value: the game's own load factor, at least twice as many slots as Kiln's places
        if (!odd && slots != 2 * kPlaces) odd = "its GUID map does not have the slots the larger table needs";
        if (odd) return {Decision::Refused, std::string("the game's table is not as Kiln expects it (another loader?): ") + odd};

        void* block = acquire(storage);
        if (!block) return {Decision::Refused, "no memory for the larger table"};
        // data, then the map's limit, then the capacity: the table never says it holds more than its block or its map do
        const uintptr_t data_at = table, limit_at = map + static_cast<uintptr_t>(l_.limit),
                        cap_at = table + static_cast<uintptr_t>(l_.cap);
        const uint64_t raised = kPlaces;  // limit 16,384, count 0
        if (!write_word(data_at, reinterpret_cast<uint64_t>(block)) || !write_word(limit_at, raised) || !write_word(cap_at, kPlaces)) {
            const bool cap_back = restore(cap_at, own);
            const bool limit_back = restore(limit_at, limit_word);
            const bool data_back = restore(data_at, game_data);
            if (data_back && cap_back) release(block);  // else the world may still point at it: it stays busy
            return {Decision::Refused, std::string("the game's table could not be written") +
                                           (cap_back && limit_back && data_back ? "" : ", and not all of it undone")};
        }
        return {Decision::Larger, {}};
    }

    bool needed(uint64_t need) const { return need + kSpare > static_cast<uint64_t>(l_.inline_cap); }

    // Before a template is registered. true: the table is at its limit (the game's or the larger one) and `guid` is not in it
    // yet, so the game's function must not run: it would read address 0 (the GUID map has no place left).
    bool full_for(uintptr_t storage, const Guid& guid) {
        const uintptr_t table = storage + static_cast<uintptr_t>(l_.tmpl_array);
        Header h;
        if (!l_.valid() || !storage || !read_header(table, &h) || h.count < h.cap) return false;
        const bool game_table = h.data == table + static_cast<uintptr_t>(l_.inline_buf) && h.cap == static_cast<uint64_t>(l_.inline_cap);
        if (!game_table && !(ours(h.data) && h.cap == kPlaces)) return false;  // somebody else's table: not Kiln's to judge
        return !in_table(storage, h, guid);
    }

    // Whether the world's table already holds the template `guid`.
    bool holds(uintptr_t storage, const Guid& guid) {
        const uintptr_t table = storage + static_cast<uintptr_t>(l_.tmpl_array);
        Header h;
        return l_.valid() && storage && read_header(table, &h) && h.count <= h.cap && h.cap <= kPlaces && in_table(storage, h, guid);
    }

    // Before DestroyTemplateStorage(table) runs: the game's own table back. false: the capacity could not be written back, so
    // the destructor must not run (the game would free Kiln's block through a null allocator); what it would free is leaked.
    bool before_destroy(uintptr_t table) {
        if (!l_.valid() || table < static_cast<uintptr_t>(l_.tmpl_array)) return true;
        forget(table - static_cast<uintptr_t>(l_.tmpl_array));
        uint64_t data = 0;
        if (!read_word(table, &data) || !ours(data)) return true;
        const uint64_t own = static_cast<uint64_t>(l_.inline_cap);
        // the capacity first: at or under the game's own the destructor frees nothing
        if (!restore(table + static_cast<uintptr_t>(l_.cap), own)) return false;
        restore(table + static_cast<uintptr_t>(l_.count), 0);
        restore(table, table + static_cast<uintptr_t>(l_.inline_buf));
        release(reinterpret_cast<void*>(data));
        return true;
    }

    // Whether the world's table is Kiln's larger one.
    bool larger(uintptr_t storage) {
        Header h;
        return l_.valid() && storage && read_header(storage + static_cast<uintptr_t>(l_.tmpl_array), &h) && ours(h.data) &&
               h.cap == kPlaces;
    }

    size_t blocks() const {
        std::lock_guard lock(mu_);
        return blocks_.size();
    }
    size_t blocks_busy() const {
        std::lock_guard lock(mu_);
        size_t n = 0;
        for (const Block& b : blocks_) n += b.busy ? 1 : 0;
        return n;
    }

   private:
    struct Header {
        uint64_t data = 0, count = 0, cap = 0, grow = 0, alloc = 0;
    };
    struct Block {
        void* ptr = nullptr;
        uintptr_t storage = 0;
        bool busy = false;
    };

    Outcome refuse(uint64_t need, const char* why) const {
        if (l_.inline_cap > 0 && !needed(need)) return {};
        return {Decision::Refused, why};
    }

    bool read_word(uintptr_t at, uint64_t* out) { return mem_.read(at, out, sizeof *out, mem_.user); }
    bool write_word(uintptr_t at, uint64_t v) { return mem_.write(at, &v, sizeof v, mem_.user); }
    bool read_header(uintptr_t table, Header* h) {
        return read_word(table, &h->data) && read_word(table + static_cast<uintptr_t>(l_.count), &h->count) &&
               read_word(table + static_cast<uintptr_t>(l_.cap), &h->cap) && read_word(table + static_cast<uintptr_t>(l_.grow), &h->grow) &&
               read_word(table + static_cast<uintptr_t>(l_.alloc), &h->alloc);
    }
    // A guarded write can report failure although its word landed: what is there afterwards is what counts.
    bool restore(uintptr_t at, uint64_t value) {
        uint64_t seen = 0;
        if (read_word(at, &seen) && seen == value) return true;
        write_word(at, value);
        return read_word(at, &seen) && seen == value;
    }

    bool ours(uint64_t data) const {
        std::lock_guard lock(mu_);
        for (const Block& b : blocks_)
            if (reinterpret_cast<uint64_t>(b.ptr) == data) return true;
        return false;
    }
    // A free block, or a new one. A block still booked to this storage address is that of a world that is gone: a new one is
    // built there now. Zeroed either way.
    void* acquire(uintptr_t storage) {
        const size_t bytes = static_cast<size_t>(kPlaces) * static_cast<size_t>(l_.record);
        std::lock_guard lock(mu_);
        Block* pick = nullptr;
        for (Block& b : blocks_)
            if (b.busy && b.storage == storage) pick = &b;
        for (Block& b : blocks_)
            if (!pick && !b.busy) pick = &b;
        if (pick) {
            std::memset(pick->ptr, 0, bytes);
        } else {
            if (blocks_.size() >= kMaxBlocks) return nullptr;
            blocks_.reserve(blocks_.size() + 1);
            void* p = alloc_.alloc(bytes, alignof(std::max_align_t), alloc_.user);
            if (!p) return nullptr;
            std::memset(p, 0, bytes);
            blocks_.push_back({p, 0, false});
            pick = &blocks_.back();
        }
        pick->busy = true;
        pick->storage = storage;
        return pick->ptr;
    }
    void release(void* ptr) {
        std::lock_guard lock(mu_);
        for (Block& b : blocks_)
            if (b.ptr == ptr) b.busy = false, b.storage = 0;
    }

    // The GUIDs of a table, read once while its count stands (only looked at when the table is full).
    bool in_table(uintptr_t storage, const Header& h, const Guid& guid) {
        std::lock_guard lock(seen_mu_);
        Seen& s = seen_[storage];
        if (s.count != h.count || s.data != h.data) {
            s.guids.clear();
            const size_t step = static_cast<size_t>(l_.record);
            std::vector<uint8_t> chunk;
            for (uint64_t i = 0; i < h.count;) {
                const uint64_t n = std::min<uint64_t>(h.count - i, 256);
                chunk.resize(static_cast<size_t>(n - 1) * step + sizeof(Guid));
                if (!mem_.read(static_cast<uintptr_t>(h.data) + static_cast<size_t>(i) * step, chunk.data(), chunk.size(), mem_.user)) {
                    s = {};
                    return true;  // unreadable: nothing is held back over a guess
                }
                for (uint64_t k = 0; k < n; ++k) {
                    Guid g;
                    std::memcpy(g.data(), chunk.data() + static_cast<size_t>(k) * step, g.size());
                    s.guids.insert(g);
                }
                i += n;
            }
            s.count = h.count, s.data = h.data;
        }
        return s.guids.count(guid) != 0;
    }
    void forget(uintptr_t storage) {
        std::lock_guard lock(seen_mu_);
        seen_.erase(storage);
    }

    struct Seen {
        uint64_t count = UINT64_MAX, data = 0;
        std::set<Guid> guids;
    };

    Layout l_;
    span_arena::MemoryOps mem_;
    span_arena::SlabAllocator alloc_;
    mutable std::mutex mu_;  // blocks_
    std::vector<Block> blocks_;
    std::mutex seen_mu_;  // seen_
    std::map<uintptr_t, Seen> seen_;
};

// ---- the need kept for the next start (kiln/data/content/template-room.json) ------------------------------------------------
// The most templates mods asked for, and which mods those were (a fingerprint of their folders; empty: no record).
struct Kept {
    std::string mods;
    uint64_t templates = 0;
};
// After a start with the mods `now` that asked for `need`: whether the record changes, and to what. `room`: the places the
// game's own table leaves mods (0: not known). No record is made while the mods fit. With the same mods the number only
// rises: a session that needed less (a world of one's own after a big server) does not make the next one short, and a table
// too large costs memory where one too small costs creatures. With other mods this start's own number replaces it.
inline bool keep(Kept* kept, const std::string& now, uint64_t need, uint64_t room) {
    const bool first = kept->mods.empty(), same = !first && kept->mods == now;
    if (first && (!room || need + kSpare <= room)) return false;
    const uint64_t n = std::min(same ? std::max(kept->templates, need) : need, kPlaces);
    if (same && n == kept->templates) return false;
    *kept = {now, n};
    return true;
}

// ---- what the rest of kiln.content asks (null-safe: host tests that compile one file link nothing of this) -----------------
struct Bridge {
    // gamedata_span_arena.cpp's hooks. before_register: true = the game's function must not run (the table is full).
    // before_destroy: false = the destructor must not run.
    std::atomic<bool (*)(uintptr_t holder, uintptr_t guid)> before_register{nullptr};
    std::atomic<bool (*)(uintptr_t table)> before_destroy{nullptr};
    // gamedata_clones.cpp
    std::atomic<bool (*)(uintptr_t storage, const uint8_t* guid)> holds{nullptr};
    std::atomic<std::string (*)(uintptr_t storage)> full_reason{nullptr};  // what a refusal of a full table adds
    std::atomic<void (*)(const std::string& mod)> held_back{nullptr};     // a clone that was not served: the table is full
    std::atomic<void (*)()> world_registered{nullptr};                    // the definitions were all tried (and every full pass)
    // gamedata_creature_room.cpp: whether the world's table is Kiln's larger one
    std::atomic<bool (*)(uintptr_t storage)> larger{nullptr};
};
inline Bridge& bridge() noexcept {
    static Bridge b;
    return b;
}

// The player's switch, "expandedRoom" in kiln/config/content.json: false keeps the game's own table (and is what other
// parts of the creature room read to keep theirs).
inline std::atomic<bool> g_expanded_room{true};
inline bool expanded_room() noexcept { return g_expanded_room.load(std::memory_order_acquire); }

// Arms the template room over gamedata_span_arena.cpp's hooks (content.cpp's registry_ready, after span_arena::arm and before
// any world loads). Defined in gamedata_template_room.cpp.
void arm(const KilnApi* api, KilnOwner owner);

}  // namespace kc::gd::template_room

// SPDX-License-Identifier: MIT
// The second tree's own allocator and the second try for the renderer's full memory after Town Portals 2.0.14,
// Copyright (c) 2026 GreeneyeDS.
//
// kiln.ui: memory for a second view of the world (since 1.0). Pure: the game's memory and links come through MemoryHost; host
// test tests/scene_memory_test.cpp. scene_memory.cpp is the glue.
//
// The renderer has one pool of memory of a fixed size for everything it makes, and the game's own two scenes nearly fill it.
// A second view runs into that twice:
//   its terrain   each scene of the world has a tree of terrain bricks of its own. The pool has no room for a second one: the
//                 game gives up on it and the view would show the player's, coarse everywhere but around the player. So while
//                 a second view's scene is made, and only for the one tree made then, the game gets another allocator: whole
//                 pages from Windows, counted, given back by the game itself when it destroys the tree (TreeMemory).
//   the rest      what a full pool cannot give comes from the game's general memory, unless the caller said "it may fail":
//                 those come back empty, and cloth, effects and flames are missing, in the player's own view too. While a
//                 second view is there the game gets one fallible request directly on its fallback pool (SceneMemory::pool_allocate).
// Both only from the first preparation of a second view until the game has given back the last of it. A mod that asked for room
// at the start (limits.sceneViews) and shows nothing has no link of this in the game.
#pragma once
#include <algorithm>
#include <array>
#include <atomic>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <string_view>
#include <thread>
#include <utility>

#include "services/kiln_render.h"

namespace kui::wview {

// The word a request for memory carries (client 27410447, build/TlsfAllocatorAllocInternal).
inline constexpr uint8_t kNoGeneral = 2;  // kiln-game-value: kept: read in client 27410447, 0x8c3041: from this pool only
inline constexpr uint8_t kMayFail = 4;    // kiln-game-value: kept: read in client 27410447, 0x8c302c: answer empty instead of taking general memory
inline constexpr uint64_t kMostRequest = 64ull << 20;  // one request that is made again; larger ones stay the game's answer
inline constexpr uint64_t kMostSpilled = 1ull << 30;   // what the pool may have in general memory before a request is made again
inline constexpr uint64_t kKeepFree = 512ull << 20;    // advisory commit headroom, never a guarantee of memory
inline constexpr std::string_view kRenderPool = "Game_Render";  // kiln-game-value: kept: read in client 27410447, the name of the renderer's pool

// ---- what a second view costs ----
// The rows of the second view's own quality block that take memory. The defaults are the second view's, never the player's.
struct ViewBlock {
    uint32_t width = 1360, height = 768;
    uint32_t shadow_maps = 3, shadow_size = 512;
    uint32_t fog_tile = 12, fog_slices = 64;  // the game's Low
};
// An estimate: the picture and its depth are the formats a view is made with, 4 bytes for a shadow's point and 8 for a cell of
// fog are taken from what such images usually are. The terrain's tree is counted when it is there (TreeMemory).
struct ViewBytes {
    uint64_t picture = 0, shadows = 0, fog = 0;
    constexpr uint64_t total() const {
        return shadows > UINT64_MAX - picture || fog > UINT64_MAX - picture - shadows ? UINT64_MAX : picture + shadows + fog;
    }
};
constexpr ViewBytes bytes_of(const ViewBlock& b) {
    const auto tiles = [&](uint32_t side) { return b.fog_tile ? (uint64_t(side) + b.fog_tile - 1) / b.fog_tile : 0; };
    const auto multiply = [](uint64_t a, uint64_t b) { return b && a > UINT64_MAX / b ? UINT64_MAX : a * b; };
    return {multiply(uint64_t(b.width) * b.height, 8), multiply(uint64_t(b.shadow_size) * b.shadow_size, uint64_t(b.shadow_maps) * 4),
            multiply(tiles(b.width) * tiles(b.height), uint64_t(b.fog_slices) * 8)};
}

// ---- the tree's memory ----
// What the game takes for one of its allocators: an object whose first word is a table of five functions. The game keeps its
// address in the tree and calls it, on any thread, until the tree is gone, so there is one for the life of the process and
// nothing ever takes it down. Nothing in here waits, logs or calls Kiln.
class TreeMemory {
public:
    using Take = void* (*)(size_t bytes);  // zeroed and aligned to kAligned; null: none left
    using Give = void (*)(void* at);
    static constexpr uint64_t kAligned = 64 << 10, kMostBlock = 4ull << 30;
    static constexpr uint32_t kRows = 1024;  // a tree is a few dozen blocks

    struct Counts {
        uint64_t bytes = 0;    // in the game's hands now
        uint32_t blocks = 0;   // the same, in blocks
        uint32_t taken = 0, given = 0;
        uint32_t refused = 0;  // no memory, or a request no tree makes
        uint32_t foreign = 0;  // given back, and not ours or given back before: left alone
    };

    constexpr TreeMemory(Take take, Give give) : take_(take), give_(give) {}
    TreeMemory(const TreeMemory&) = delete;
    TreeMemory& operator=(const TreeMemory&) = delete;

    void* allocator() { return this; }  // table_ is the first word
    Counts counts() const {
        Counts c;
        c.bytes = bytes_.load(std::memory_order_relaxed);
        c.given = given_.load(std::memory_order_acquire);
        c.taken = taken_.load(std::memory_order_acquire);
        c.blocks = c.taken - c.given;
        c.refused = refused_.load(std::memory_order_relaxed);
        c.foreign = foreign_.load(std::memory_order_relaxed);
        return c;
    }
    bool owns(const void* at) const {
        const auto n = std::min(rows_used_.load(std::memory_order_acquire), kRows);
        for (uint32_t i = 0; at && i != n; ++i)
            if (rows_[i].at.load(std::memory_order_acquire) == uintptr_t(at)) return true;
        return false;
    }

private:
    // kiln-game-value: kept: read in client 27410447, the table of the game's pool allocator (0x14013e8): five functions and no more
    struct Table {
        void* (*destroy)(TreeMemory*, uint32_t);
        void* (*allocate)(TreeMemory*, uint64_t bytes, uint64_t alignment, uint8_t flags, uint8_t extra);
        void (*release)(TreeMemory*, void* at, uint8_t flags);
        uint8_t* (*option)(TreeMemory*, uint8_t* out);
        uint8_t* (*flags)(TreeMemory*, uint8_t* out);
    };
    static constexpr uintptr_t kFree = 0, kBusy = 1;
    struct Row {
        std::atomic<uintptr_t> at{kFree};
        void* base = nullptr;  // the holder of kBusy writes these two
        uint64_t bytes = 0;
    };

    static void* destroy(TreeMemory* self, uint32_t) { return self; }  // the game never made it, so it never ends it
    static void* allocate(TreeMemory* self, uint64_t bytes, uint64_t alignment, uint8_t, uint8_t) { return self->take(bytes, alignment); }
    static void release(TreeMemory* self, void* at, uint8_t) { self->give(at); }
    static uint8_t* option(TreeMemory*, uint8_t* out) { return *out = 0, out; }
    static uint8_t* flags(TreeMemory*, uint8_t* out) { return *out = 0, out; }
    static constexpr Table kTable{&destroy, &allocate, &release, &option, &flags};

    const Table* table_ = &kTable;  // must stay the first member
    Take take_;
    Give give_;
    std::array<Row, kRows> rows_{};
    std::atomic<uint32_t> rows_used_{0}, taken_{0}, given_{0}, refused_{0}, foreign_{0};
    std::atomic<uint64_t> bytes_{0};

    Row* row() {
        for (uint32_t i = 0; i != kRows; ++i) {
            uintptr_t none = kFree;
            if (rows_[i].at.load(std::memory_order_relaxed) != kFree || !rows_[i].at.compare_exchange_strong(none, kBusy, std::memory_order_acquire)) continue;
            uint32_t used = rows_used_.load(std::memory_order_relaxed);
            while (used <= i && !rows_used_.compare_exchange_weak(used, i + 1, std::memory_order_release)) {}
            return &rows_[i];
        }
        return nullptr;
    }
    void* take(uint64_t bytes, uint64_t alignment) {
        bytes = std::max<uint64_t>(bytes, 1);  // as the game's own
        const uint64_t extra = alignment > kAligned ? alignment : 0;
        const bool fits = bytes <= kMostBlock && alignment <= kMostBlock && !(alignment & (alignment - 1));
        Row* r = fits ? row() : nullptr;
        void* base = r ? take_(size_t(bytes + extra)) : nullptr;
        if (!base) {
            if (r) r->at.store(kFree, std::memory_order_release);
            refused_.fetch_add(1, std::memory_order_relaxed);
            return nullptr;
        }
        const uintptr_t at = extra ? (uintptr_t(base) + extra - 1) & ~uintptr_t(extra - 1) : uintptr_t(base);
        r->base = base;
        r->bytes = bytes;
        bytes_.fetch_add(bytes, std::memory_order_relaxed);
        taken_.fetch_add(1, std::memory_order_release);
        r->at.store(at, std::memory_order_release);
        return reinterpret_cast<void*>(at);
    }
    void give(void* at) {
        if (!at) return;
        const auto n = std::min(rows_used_.load(std::memory_order_acquire), kRows);
        for (uint32_t i = 0; i != n; ++i) {
            uintptr_t mine = uintptr_t(at);
            if (rows_[i].at.load(std::memory_order_relaxed) != mine || !rows_[i].at.compare_exchange_strong(mine, kBusy, std::memory_order_acquire)) continue;
            void* base = rows_[i].base;
            bytes_.fetch_sub(rows_[i].bytes, std::memory_order_relaxed);
            given_.fetch_add(1, std::memory_order_release);
            rows_[i].at.store(kFree, std::memory_order_release);  // before Windows can hand out the same address again
            return give_(base);
        }
        foreign_.fetch_add(1, std::memory_order_relaxed);
    }
};

// ---- the game's side ----
// Where the numbers lie on this build (sigdb render-view.json, build.json).
struct MemoryLayout {
    uint32_t pool_name = 0, pool_name_length = 0;  // text and length
    uint32_t pool_flags = 0;                       // u8, the words of a request that hold for all of them
    uint32_t pool_spilled = 0;                     // u64, bytes of this pool in general memory now
    uint32_t scene_tree = 0;                       // the scene's own terrain
    uint32_t spin = 0, frozen = 0;
    uintptr_t general = 0;                        // same pool pointer in the game's allocation and free paths
};
enum class MemoryLink : unsigned { pool_allocate, tree_create, count };

struct MemoryHost {
    virtual bool read(void* out, uintptr_t at, size_t bytes) = 0;  // guarded; false: not readable
    virtual bool layout(MemoryLayout& out) = 0;                    // false: not all of it is known on this build
    virtual uint64_t left() = 0;                                   // bytes Windows can still give this process
    virtual bool attach(MemoryLink) = 0;
    virtual void detach(MemoryLink) = 0;
    virtual void log(int level, const char* line) = 0;
    virtual ~MemoryHost() = default;
};

enum class Tree {
    own,      // the scene has a tree of its own, in TreeMemory
    absent,   // the game made none for this scene (its description did not ask for one)
    failed,   // the game gave up on it and has cleared away what there was of it
    foreign,  // the scene shows another tree than the one made for it: never draw it
};

class SceneMemory {
public:
    SceneMemory(MemoryHost& host, TreeMemory& tree) : host_(host), tree_(tree) {}

    // One of these for each second view, from before the first thing is made for it until the game has given back the last
    // (the scene destroyed and its trees gone). Serialize creation and retirement on the renderer's owning thread.
    class Hold {
    public:
        Hold() = default;
        Hold(Hold&& o) noexcept : of_(std::exchange(o.of_, nullptr)), reason_(o.reason_) {}
        Hold& operator=(Hold&& o) noexcept {
            if (this != &o) end(), of_ = std::exchange(o.of_, nullptr), reason_ = o.reason_;
            return *this;
        }
        ~Hold() { end(); }
        explicit operator bool() const { return of_ != nullptr; }
        uint32_t reason() const { return reason_; }  // KILN_RENDER_VIEWS_*, why there is none
        void end() {
            if (of_) std::exchange(of_, nullptr)->drop();
        }

    private:
        friend class SceneMemory;
        SceneMemory* of_ = nullptr;
        uint32_t reason_ = KILN_RENDER_VIEWS_OK;
    };
    // `root`: the renderer the view is made in; `bytes`: what it will take (bytes_of). Refused: nothing is held, no link is in.
    Hold hold(uintptr_t root, uint64_t bytes) {
        Hold h;
        h.reason_ = take(root, bytes);
        if (h.reason_ == KILN_RENDER_VIEWS_OK) h.of_ = this;
        return h;
    }
    uint32_t held() const { return held_.load(std::memory_order_relaxed); }
    // Check the same headroom for a replacement set of images while the old one is still live.
    bool fits(uint64_t bytes) const { return bytes <= UINT64_MAX - kKeepFree && host_.left() >= bytes + kKeepFree; }
    bool creating() const { return maker_.load(std::memory_order_acquire) == std::this_thread::get_id(); }

    // Around the one call that makes a second view, on the thread that calls it. The first tree the game makes on this thread
    // meanwhile is the view's and gets its own memory; every other tree, and every other thread's, is made as always.
    class OwnTree {
    public:
        explicit OwnTree(SceneMemory& m) : m_(m) {
            std::thread::id nobody{};
            open_ = m.held() && m.maker_.compare_exchange_strong(nobody, std::this_thread::get_id());
            if (open_) m.called_ = false, m.made_ = 0;
        }
        ~OwnTree() {
            if (open_) m_.maker_.store(std::thread::id{}, std::memory_order_release);
        }
        OwnTree(const OwnTree&) = delete;
        OwnTree& operator=(const OwnTree&) = delete;
        explicit operator bool() const { return open_; }  // false: no hold, or another view is being made
        // Right after the call: what came of it, read back from the scene the game made.
        Tree result(uintptr_t scene) const {
            uintptr_t now = 0;
            if (!open_ || !scene || !m_.host_.read(&now, scene + m_.at_.scene_tree, sizeof now)) return Tree::foreign;
            if (!m_.called_) return now ? Tree::foreign : Tree::absent;
            if (!m_.made_) return now ? Tree::foreign : Tree::failed;
            return now == m_.made_ ? Tree::own : Tree::foreign;
        }

    private:
        SceneMemory& m_;
        bool open_ = false;
    };

    // ---- the game's calls, any thread ----
    // `answer` is three words, the address first. The strict way in (render/MemoryAllocateStrict) ends here too, so a request is
    // made again once, whichever way it came. Never clear AllowNull. Even a fresh memory estimate can be out of date.
    template <class Next>
    void* pool_allocate(void* self, void* answer, uint64_t bytes, uint64_t alignment, uint8_t flags, uint8_t extra, Next next) {
        const uintptr_t pool = uintptr_t(self);
        if ((flags & (kMayFail | kNoGeneral)) != kMayFail || !bytes || !answer || !pool || pool != pool_.load(std::memory_order_acquire))
            return next(self, answer, bytes, alignment, flags, extra);
        const auto period = period_.load(std::memory_order_acquire);
        void* out = next(self, answer, bytes, alignment, flags, extra);
        if (out != answer || got(answer) || !current(pool, period)) return out;
        if (retry(pool, period, answer, bytes, alignment, flags, extra, next)) {
            helped_.fetch_add(1, std::memory_order_relaxed);
            helped_bytes_.fetch_add(bytes, std::memory_order_relaxed);
        } else {
            empty_.fetch_add(1, std::memory_order_relaxed);
        }
        return out;
    }
    template <class Next> void* tree_create(void* allocator, void* description, Next next) {
        if (!creating() || called_) return next(allocator, description);
        called_ = true;
        void* tree = next(tree_.allocator(), description);
        made_ = uintptr_t(tree);
        return tree;
    }

    // Into kiln.render's view_room, after the reserve's part.
    void read(KilnRenderViews& out) {
        const auto t = tree_.counts();
        out.terrain_bytes = t.bytes;
        out.terrain_blocks = t.blocks;
        out.moved_bytes = helped_bytes_.load(std::memory_order_relaxed);
        out.moved = helped_.load(std::memory_order_relaxed);
        out.empty = empty_.load(std::memory_order_relaxed);
        out.holds = held();
        if (out.state != KILN_RENDER_VIEWS_READY || out.views || host_.left() >= bytes_of({}).total() + kKeepFree) return;
        out.state = KILN_RENDER_VIEWS_OFF;
        out.reason = KILN_RENDER_VIEWS_MEMORY;
        out.room = 0;
        std::snprintf(out.detail, sizeof out.detail, "%s", kNoMemory);
    }

    static constexpr const char* kNoMemory = "this PC has too little free memory for a second view now";

private:
    MemoryHost& host_;
    TreeMemory& tree_;
    MemoryLayout at_{};
    uintptr_t root_ = 0;
    std::atomic<uint32_t> held_{0};
    std::atomic<uintptr_t> pool_{0};  // the renderer's pool while something is held
    std::atomic<uint64_t> period_{0}; // a later view may have the same pool, even the same renderer
    bool current(uintptr_t pool, uint64_t period) const {
        return pool == pool_.load(std::memory_order_acquire) && period == period_.load(std::memory_order_acquire);
    }
    std::atomic<std::thread::id> maker_{};
    bool called_ = false;  // these two belong to the thread in maker_
    uintptr_t made_ = 0;
    std::atomic<uint32_t> helped_{0}, empty_{0};
    std::atomic<uint64_t> helped_bytes_{0};
    uint32_t said_helped_ = 0, said_empty_ = 0;
    uint64_t said_bytes_ = 0;

    static bool got(const void* answer) {
        uintptr_t at = 0;
        std::memcpy(&at, answer, sizeof at);
        return at != 0;
    }
    uint32_t take(uintptr_t root, uint64_t bytes) {
        if (!root) return KILN_RENDER_VIEWS_NO_WORLD;
        if (held()) {
            if (root != root_) return KILN_RENDER_VIEWS_LAYOUT;  // the renderer was made anew under a view of the old one
        } else {
            MemoryLayout layout{};
            if (!host_.layout(layout)) return KILN_RENDER_VIEWS_UNSUPPORTED;
            // A callback from the previous hold may still be returning. Never rewrite its layout.
            if (!at_.general) at_ = layout;
            else if (at_.general != layout.general) return KILN_RENDER_VIEWS_LAYOUT;
        }
        uintptr_t pool = 0;
        if (!host_.read(&pool, root, sizeof pool) || !named(pool)) return KILN_RENDER_VIEWS_LAYOUT;  // its first word
        if (!fits(bytes)) return KILN_RENDER_VIEWS_MEMORY;
        if (!held()) {
            for (unsigned i = 0; i != unsigned(MemoryLink::count); ++i) {
                if (host_.attach(MemoryLink(i))) continue;
                while (i-- > 0) host_.detach(MemoryLink(i));
                return KILN_RENDER_VIEWS_UNSUPPORTED;
            }
            root_ = root;
            pool_.store(pool, std::memory_order_release);
        }
        held_.fetch_add(1);
        return KILN_RENDER_VIEWS_OK;
    }
    void drop() {
        if (held_.fetch_sub(1) != 1) return;
        pool_.store(0, std::memory_order_release);
        period_.fetch_add(1, std::memory_order_release);
        root_ = 0;
        for (unsigned i = unsigned(MemoryLink::count); i-- > 0;) host_.detach(MemoryLink(i));
        const uint32_t helped = helped_.load(), empty = empty_.load();
        const uint64_t bytes = helped_bytes_.load();
        if (helped == said_helped_ && empty == said_empty_) return;
        char line[256];
        std::snprintf(line, sizeof line,
                      "render: the game's render memory was full while a second view of the world was there: %u request(s), %llu KB, came from "
                      "general memory instead, %u stayed empty",
                      helped - said_helped_, static_cast<unsigned long long>((bytes - said_bytes_) >> 10), empty - said_empty_);
        said_helped_ = helped, said_empty_ = empty, said_bytes_ = bytes;
        host_.log(empty ? 1 : 0, line);
    }
    // The pool says its own name: whatever else lies there is not the renderer's memory.
    bool named(uintptr_t pool) {
        uintptr_t text = 0;
        uint64_t length = 0;
        std::array<char, kRenderPool.size()> name{};
        return pool && host_.read(&text, pool + at_.pool_name, sizeof text) && host_.read(&length, pool + at_.pool_name_length, sizeof length) &&
               length == name.size() && host_.read(name.data(), text, name.size()) && std::string_view(name.data(), name.size()) == kRenderPool;
    }
    // Mirror only the four counters at 8c30c2. Free (8c63cf) subtracts the actual block size even after the last hold.
    // Try once, never wait. No call into the game or Kiln while holding its lock.
    struct Spill { uint64_t bytes, peak_bytes; uint32_t count, peak_count; };
    bool charge(uintptr_t pool, uint64_t period, uint64_t actual) {
        if (!current(pool, period)) return false;
        // kiln-game-value: kept: TLSF spinlock, client 27410447 8bf3c0, also used by voxel_store_dynamic.h
        constexpr uint32_t locked = 0x80000000u;
        std::atomic_ref<uint32_t> lock(*reinterpret_cast<uint32_t*>(pool + at_.spin));
        uint32_t free = 0;
        if (!lock.compare_exchange_strong(free, locked, std::memory_order_acquire)) return false;
        auto* address = reinterpret_cast<void*>(pool + at_.pool_spilled);
        Spill s;
        std::memcpy(&s, address, sizeof s);
        const bool fits = actual && actual <= kMostSpilled && s.bytes <= kMostSpilled - actual && s.count < UINT32_MAX &&
                          current(pool, period) && !*reinterpret_cast<uint8_t*>(pool + at_.frozen);
        if (fits) {
            s.bytes += actual;
            ++s.count;
            s.peak_bytes = std::max(s.peak_bytes, s.bytes);
            s.peak_count = std::max(s.peak_count, s.count);
            std::memcpy(address, &s, sizeof s);
        }
        lock.exchange(0, std::memory_order_release);
        return fits;
    }
    template<class T> bool get(uintptr_t address, T& value) { return host_.read(&value, address, sizeof value); }
    template<class Next>
    bool retry(uintptr_t pool, uint64_t period, void* answer, uint64_t bytes, uint64_t alignment, uint8_t flags, uint8_t extra, Next& next) {
        uintptr_t general = 0, table = 0;
        uint8_t always = 0, frozen = 0;
        // kiln-game-value: kept: allocator table slot 2, client 27410447 14013e8, as for TreeMemory.
        void (*give)(void*, void*, uint8_t) = nullptr;
        if (bytes > kMostRequest || !get(pool + at_.pool_flags, always) || (always & (kMayFail | kNoGeneral)) ||
            !get(at_.general, general) || !general || general == pool || !get(general + at_.frozen, frozen) || frozen ||
            !get(general, table) || !table || !get(table + 2 * sizeof(void*), give) || !give ||
            host_.left() < 2 * bytes + kKeepFree || !current(pool, period)) return false;
        // As at 8c308e the fallback only inherits zero-fill. Keep AllowNull too. The original three words stay
        // untouched until we can return the block through the render pool's normal free path.
        struct Answer { uintptr_t at, size, third; } block{};
        void* source = reinterpret_cast<void*>(general);
        auto* result = next(source, &block, bytes, alignment, uint8_t((flags & 8) | kMayFail), extra);
        if (!block.at) return false;
        if (result != &block || block.size < bytes || !charge(pool, period, block.size)) {
            give(source, reinterpret_cast<void*>(block.at), 0);
            return false;
        }
        std::memcpy(answer, &block, sizeof block);
        return true;
    }
};

}  // namespace kui::wview

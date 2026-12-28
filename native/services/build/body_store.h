// SPDX-License-Identifier: MIT
// gate: binder none (the pure half of kiln.build's room for animated bodies; body_store.cpp has the game's half)
// Every body the game animates (a player, a creature, a villager) takes its poses, its nodes' data and its node map from one
// TLSF heap of a fixed size a world: "AnimationGraph_Server" (44 MiB, a server's or a hosting player's), "AnimationGraph_Client"
// (25 MiB, what a player sees) and "AnimationGraph_Prediction" (16 MiB, 8 bodies). When it is full the game stops animating
// the body that asked, or ends when a small list cannot grow. Since 1.0 (docs/re/build.md "The heap of animated bodies"):
//   - growth on demand: the heap is a grown heap of the shared registry (store_growth.h). Nothing is reserved ahead: the
//     first piece comes when the game's own memory is full.
//   - one small emergency piece across all body heaps for calls that may need the memory even when normal growth stops.
//   - the number of places (2,048 a world) can be raised at the store's creation, when a value asks for it.
//   - what is in it: the bodies by animation graph, with what each takes, read from the game's records.
// All of it only when a mod's states or graphs or a limits value ask (body_store.cpp): else no hook, and no byte of the game's
// memory is another one.
#pragma once

#include <algorithm>
#include <array>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <map>
#include <mutex>
#include <string>
#include <string_view>
#include <vector>

#include "voxel_store_dynamic.h"
#include "water_store_dynamic.h"  // route_free: which pool a pointer is from

namespace kb::bodies {

namespace vd = kb::vstore_dyn;

inline constexpr std::string_view kServerHeap = "AnimationGraph_Server";
inline constexpr std::string_view kClientHeap = "AnimationGraph_Client";
inline constexpr std::string_view kPredictionHeap = "AnimationGraph_Prediction";

// Whose bodies: the values are KILN_WORLD_SERVER, _PREDICTION and _CLIENT.
enum class World : uint8_t { Server = 0, Prediction = 1, Client = 2 };
inline constexpr size_t kWorlds = 3;

// The type byte of the store's parameters (0 server, 1 client, 2 editor, 3 prediction).
inline bool world_of(uint8_t type, World& out) noexcept {
    switch (type) {
        case 0: out = World::Server; return true;
        case 1: out = World::Client; return true;
        case 3: out = World::Prediction; return true;
        default: return false;
    }
}
inline std::string_view heap_name(World w) noexcept {
    return w == World::Server ? kServerHeap : w == World::Client ? kClientHeap : kPredictionHeap;
}
inline const char* world_label(World w) noexcept {
    return w == World::Server ? "server world" : w == World::Client ? "display" : "prediction";
}

// The free list ends at 0xffff. With that many places the final index is 0xfffe.
inline constexpr uint32_t kMaxPlaces = UINT16_MAX;
inline constexpr uint64_t kLastPieceBytes = 4ULL * vd::kMiB;  // the piece out of the reserve for a caller that cannot take null
inline constexpr uint32_t kNearlyFullPercent = 85;

struct Offsets {  // sigdb build/bodies.*
    int64_t params_type = -1, params_count = -1;
    int64_t records = -1, records_data = -1, records_count = -1, records_slots = -1;
    int64_t record_size = -1, record_graph = -1;
    int64_t count = -1;  // the game's own number of places
    std::array<int64_t, kWorlds> heap{-1, -1, -1};  // the game's own size of each heap

    bool valid(bool client) const noexcept {
        return params_type >= 0 && params_count >= 0 && params_count % 8 == 0 && records >= 0 && records % 8 == 0 &&
               records_data >= 0 && records_data % 8 == 0 && records_slots >= 0 && records_slots % 8 == 0 && records_count >= 0 &&
               records_count % 2 == 0 && record_size >= 64 && record_size <= 0x10000 && record_size % 8 == 0 && record_graph >= 0 &&
               record_graph + 16 <= record_size && count > 0 && count < kMaxPlaces && heap[0] > 0 && (!client || (heap[1] > 0 && heap[2] > 0));
    }
};

// ---- what asks ----

// What the limits registry asks for in this process (0: nothing).
struct Ask {
    uint64_t bytes = 0;
    uint32_t places = 0;
};

// The first piece Kiln adds to a heap of `stock` bytes: up to the asked room in one piece, else the engine's own first step.
inline uint64_t first_step(uint64_t asked, uint64_t stock) noexcept {
    const uint64_t more = asked > stock ? asked - stock : 0;
    return std::clamp<uint64_t>(vd::round_up_64k(more), vd::kMinStepBytes, vd::kMaxStepBytes);
}

// The number of places a store is made with. The prediction store keeps its own (it holds the player's own bodies only), a
// store with another number than the game's is left alone, and nothing is raised that the machine has no memory for: the
// records are one piece of the heap, and a store without them is broken.
inline uint64_t places_for(World w, uint64_t now, uint64_t game_count, uint32_t asked, uint64_t record_size,
                           uint64_t safe_headroom) noexcept {
    if (w == World::Prediction || now != game_count || asked <= now) return now;
    const uint64_t want = std::min<uint64_t>(asked, kMaxPlaces);
    const uint64_t bytes = want * record_size;
    return safe_headroom >= 2 * bytes + vd::kMinStepBytes ? want : now;
}

// The number of places in the creation's parameters, raised for the call and put back after it (the game makes its prediction
// store from the same parameters). Nothing is written when nothing is raised.
struct Raised {
    uint8_t* at = nullptr;
    uint64_t was = 0;
};
inline Raised raise_places(void* params, const Offsets& o, World w, const Ask& ask, uint64_t safe_headroom) noexcept {
    Raised r;
    if (!params || !ask.places) return r;
    uint8_t* at = static_cast<uint8_t*>(params) + o.params_count;
    uint64_t now = 0;
    std::memcpy(&now, at, sizeof now);
    const uint64_t places = places_for(w, now, static_cast<uint64_t>(o.count), ask.places, static_cast<uint64_t>(o.record_size), safe_headroom);
    if (places == now) return r;
    std::memcpy(at, &places, sizeof places);
    r = {at, now};
    return r;
}
inline void put_back(Raised& r) noexcept {
    if (r.at) std::memcpy(r.at, &r.was, sizeof r.was);
    r = {};
}

// ---- alloc and free ----

struct AllocOutcome {
    vd::ExpandOutcome engine{};
    void* ptr = nullptr;
    bool from_reserve = false;  // served by the small piece out of the machine's reserve
    bool still = false;         // null on an AllowNull request. Its caller decides what to do.
    bool game_answered = false; // the game's own call with the caller's flags
};

// Only one emergency piece across the process, including concurrent growth and worlds that overlap.
// The claim survives a failed allocation retry if the pool was already linked. Return it only after unmapping.
inline std::atomic<vd::InstanceSlot*> reserve_owner{nullptr};
inline std::mutex mapping_mu;  // serialize the last headroom check and commit across body heaps
inline void release_reserve(vd::InstanceSlot& st) noexcept {
    auto* expected = &st;
    reserve_owner.compare_exchange_strong(expected, nullptr);
}

template <typename Ops>
struct BodyOps {
    Ops& ops;
    vd::InstanceSlot* emergency = nullptr;
    void (*yield_thread)() noexcept = ops.yield_thread;
    vd::OsMemBudget query_os_budget() noexcept {
        vd::OsMemBudget b = ops.query_os_budget();
        b.safe_headroom = emergency ? std::min(b.avail_commit, kLastPieceBytes) : std::min(b.safe_headroom, vd::kMaxStepBytes);
        return b;
    }
    void* virtual_alloc(uint64_t bytes) noexcept {
        std::lock_guard lock(mapping_mu);
        if (bytes > query_os_budget().safe_headroom) return nullptr;
        if (!emergency) return ops.virtual_alloc(bytes);
        vd::InstanceSlot* empty = nullptr;
        if (bytes > kLastPieceBytes || !reserve_owner.compare_exchange_strong(empty, emergency)) return nullptr;
        void* p = ops.virtual_alloc(bytes);
        if (!p) release_reserve(*emergency);
        return p;
    }
    void virtual_free(void* p) noexcept {
        ops.virtual_free(p);
        if (emergency) release_reserve(*emergency);
    }
    void* tlsf_add_pool(void* c, void* m, uint64_t n) noexcept { return ops.tlsf_add_pool(c, m, n); }
    bool tlsf_free(void* c, void* p) noexcept { return ops.tlsf_free(c, p); }
};

template <typename Ops>
inline AllocOutcome alloc(vd::InstanceSlot& st, void* self, size_t size, size_t align, uint8_t flags, uint8_t tag,
                          const vd::Offsets& off, Ops& ops) noexcept {
    AllocOutcome out{};
    const vd::Config cfg{};
    if (!size) {  // the game rounds zero up to one. Never retry it with different flags.
        out.game_answered = true;
        out.ptr = st.orig_vt.alloc(self, size, align, flags, tag);
        return out;
    }
    BodyOps<Ops> normal{ops};
    out.engine = vd::dynamic_alloc_impl(st, self, size, align, flags, tag, off, cfg, normal);
    out.ptr = out.engine.ptr;
    if (out.ptr) return out;
    const bool can_grow = out.engine.deny != vd::PoolDeny::FrozenOrDestroying;
    // AllowNull alone does not guarantee a caller handles failure. In particular the two auxiliary arrays in
    // body setup use it and setup can still return success. The zeroed, optional pose and node buffers check null.
    const bool optional = (flags & vd::kFlagAllowNull) && (flags & 8);
    if (can_grow && !optional && size < kLastPieceBytes && out.engine.deny != vd::PoolDeny::RequestTooLarge &&
        !reserve_owner.load(std::memory_order_relaxed)) {
        BodyOps<Ops> last{ops, &st};
        const vd::ExpandOutcome r = vd::dynamic_alloc_impl(st, self, size, align, flags, tag, off, cfg, last);
        if (r.expanded) out.engine = r;
        out.ptr = r.ptr;
        out.from_reserve = r.expanded;
        if (r.ptr) return out;
    }
    if (can_grow && (flags & vd::kFlagAllowNull)) {
        out.still = true;
        return out;
    }
    out.game_answered = true;
    out.ptr = st.orig_vt.alloc(self, size, align, flags, tag);
    return out;
}

template <typename Ops>
inline void free(vd::InstanceSlot& st, void* self, void* ptr, uint8_t tag, const vd::Offsets& off, Ops& ops) noexcept {
    (void)wstore_dyn::water_free_impl(st, self, ptr, tag, off, ops);
}

inline bool nearly_full(uint64_t used, uint64_t capacity) noexcept {
    return capacity > 0 && used * 100 >= capacity * kNearlyFullPercent;
}

// ---- what is in it ----

using Guid = std::array<uint8_t, 16>;

struct Kind {  // the bodies on one animation graph
    Guid graph{};
    uint32_t count = 0;
    uint64_t bytes = 0;    // all of them
    uint64_t largest = 0;  // the largest one
};

struct Range {
    uintptr_t base = 0;
    uint64_t size = 0;
};
// The heap's pieces, copied under its lock (the list only gains nodes while the slot is pinned).
struct Ranges {
    std::vector<Range> at;
    const Range* of(uintptr_t p) const noexcept {
        for (const auto& range : at)
            if (p >= range.base && p - range.base < range.size) return &range;
        return nullptr;
    }
    bool contains(uintptr_t p, uint64_t bytes) const noexcept {
        const auto* r = of(p);
        return r && bytes <= r->size - (p - r->base);
    }
};
inline Ranges ranges_of(vd::InstanceSlot& st, void* self, const vd::Offsets& off, void (*yield)() noexcept) {
    Ranges r;
    r.at.push_back({st.primary_base, st.primary_size});
    auto* word = reinterpret_cast<uint32_t*>(static_cast<uint8_t*>(self) + off.tlsf_spinlock);
    vd::acquire_tlsf_spinlock(word, yield);
    const vd::ExtraPoolNode* head = st.extra_pools_head;
    vd::release_tlsf_spinlock(word);
    // Links after the published head are immutable until the last pin leaves.
    for (const auto* p = head; p; p = p->next) r.at.push_back({reinterpret_cast<uintptr_t>(p->base), p->size});
    return r;
}

// The size of the heap's block that begins at p, 0 when none does: its header says used, its end lies in the piece, and the
// next block's header agrees that the one before it is used.
template <typename Read>
inline uint64_t block_at(uintptr_t p, const Ranges& heap, Read& read) noexcept {
    const Range* r = heap.of(p);
    if (!r || (p & 7u) || p - r->base < vd::kTlsfAllocOverhead) return 0;
    uint64_t head = 0, next = 0;
    if (!read(p - vd::kTlsfAllocOverhead, &head, sizeof head)) return 0;
    const uint64_t size = head & ~3ULL, left = r->size - (p - r->base);
    if ((head & 1u) || size < 24 || (size & 7u) || size > left || left - size < sizeof next) return 0;
    if (!read(p + size, &next, sizeof next) || (next & 2u)) return 0;
    return size;
}

struct Contents {
    bool ok = false;
    uint32_t places = 0, bodies = 0;
    std::vector<Kind> kinds;  // the largest share first
};

// Reads the store's records: which places are taken, each body's graph, and the heap blocks its record points at. No lock of
// the game is taken: a body that comes or goes during the read may be missed or counted. `read` copies guarded memory.
template <typename Read>
inline Contents contents(uintptr_t system, const Offsets& o, const Ranges& heap, Read&& read, uint32_t sample = UINT32_MAX) {
    Contents c;
    const uintptr_t pool = system + static_cast<uintptr_t>(o.records);
    uintptr_t data = 0, slots = 0;
    uint16_t count = 0;
    if (!system || !heap.contains(system, o.records + std::max({o.records_data, o.records_slots, o.records_count}) + 8) ||
        !read(pool + static_cast<uintptr_t>(o.records_data), &data, sizeof data) ||
        !read(pool + static_cast<uintptr_t>(o.records_slots), &slots, sizeof slots) ||
        !read(pool + static_cast<uintptr_t>(o.records_count), &count, sizeof count) || !count ||
        !heap.contains(data, static_cast<uint64_t>(o.record_size) * count) || !heap.contains(slots, count * 4u))
        return c;
    std::vector<uint16_t> list(static_cast<size_t>(count) * 2);
    if (!read(slots, list.data(), list.size() * sizeof(uint16_t))) return c;
    const auto size = static_cast<uintptr_t>(o.record_size);
    const uintptr_t data_end = data + size * count;
    std::vector<uint64_t> record(size / sizeof(uint64_t));
    std::vector<uintptr_t> seen;
    std::map<Guid, size_t> by_graph;
    for (uint32_t i = 0; i < count; ++i) {
        if (list[i * 2 + 1] != i) continue;  // a free place names the next free one, a taken one itself
        ++c.bodies;
        if (c.bodies > sample) continue;
        if (!read(data + size * i, record.data(), size)) continue;
        Guid graph;
        std::memcpy(graph.data(), reinterpret_cast<const uint8_t*>(record.data()) + o.record_graph, graph.size());
        if (graph == Guid{}) continue;  // taken a moment ago: the game writes its graph in the next frame
        uint64_t bytes = 0;
        seen.clear();
        for (const uint64_t word : record) {
            const auto p = static_cast<uintptr_t>(word);
            if (!p || p == system || p == slots || (p >= data && p < data_end) || !heap.of(p)) continue;
            if (std::find(seen.begin(), seen.end(), p) != seen.end()) continue;
            const uint64_t block = block_at(p, heap, read);
            if (!block) continue;
            seen.push_back(p);
            bytes += block;
        }
        const auto [it, added] = by_graph.try_emplace(graph, c.kinds.size());
        if (added) c.kinds.push_back(Kind{graph, 0, 0, 0});
        Kind& kind = c.kinds[it->second];
        ++kind.count;
        kind.bytes += bytes;
        kind.largest = std::max(kind.largest, bytes);
    }
    std::sort(c.kinds.begin(), c.kinds.end(),
              [](const Kind& a, const Kind& b) { return a.bytes != b.bytes ? a.bytes > b.bytes : a.graph < b.graph; });
    c.places = count;
    c.ok = true;
    return c;
}

// ---- who brought what ----

struct Source {  // a mod's states or graph, for the log lines and the reads
    std::string mod, what;
    Guid graph{};
    bool operator==(const Source&) const = default;
};

// One entry a mod and graph: the newest words count, empty words take it out. False: nothing changed.
inline bool set_source(std::vector<Source>& all, const Source& s) {
    const auto it = std::find_if(all.begin(), all.end(), [&](const Source& o) { return o.mod == s.mod && o.graph == s.graph; });
    if (s.what.empty()) {
        if (it == all.end()) return false;
        all.erase(it);
        return true;
    }
    if (it == all.end()) {
        all.push_back(s);
        return true;
    }
    if (it->what == s.what) return false;
    it->what = s.what;
    return true;
}

inline std::string guid_text(const Guid& g) {  // the .NET text form (the game's byte order is .NET's)
    static constexpr int order[16] = {3, 2, 1, 0, 5, 4, 7, 6, 8, 9, 10, 11, 12, 13, 14, 15};
    static constexpr char hex[] = "0123456789abcdef";
    std::string s;
    for (int i = 0; i < 16; ++i) {
        if (i == 4 || i == 6 || i == 8 || i == 10) s += '-';
        s += hex[g[static_cast<size_t>(order[i])] >> 4];
        s += hex[g[static_cast<size_t>(order[i])] & 15];
    }
    return s;
}

inline std::string tenths_of_mib(uint64_t bytes) {
    const uint64_t t = (bytes * 10 + vd::kMiB / 2) / vd::kMiB;
    return std::to_string(t / 10) + "." + std::to_string(t % 10);
}

// "12 on graph 21319e83-... 640 KiB each (player states of mod-a), 3 on ...": at most `most` kinds, the rest counted.
inline std::string kinds_text(const std::vector<Kind>& kinds, const std::vector<Source>& sources, size_t most = 4) {
    std::string s;
    uint32_t rest = 0;
    for (size_t i = 0; i < kinds.size(); ++i) {
        const Kind& k = kinds[i];
        if (i >= most) {
            rest += k.count;
            continue;
        }
        if (!s.empty()) s += "; ";
        s += std::to_string(k.count) + " on graph " + guid_text(k.graph) + ", about " +
             std::to_string((k.count ? k.bytes / k.count : 0) >> 10) + " KiB each";
        std::string from;
        for (const Source& src : sources)
            if (src.graph == k.graph) from += (from.empty() ? "" : ", ") + src.what + " of " + src.mod;
        if (!from.empty()) s += " (" + from + ")";
    }
    if (rest) s += "; " + std::to_string(rest) + " on other graphs";
    return s;
}

inline std::string sources_text(const std::vector<Source>& sources, const Ask& ask) {
    std::string s;
    for (const Source& src : sources) s += (s.empty() ? "" : ", ") + src.what + " of " + src.mod;
    if (ask.bytes || ask.places) s += std::string(s.empty() ? "" : ", ") + "the limits registry";
    return s;
}

}  // namespace kb::bodies

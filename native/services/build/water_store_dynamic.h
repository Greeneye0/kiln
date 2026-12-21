// SPDX-License-Identifier: MIT
// gate: binder worldState (pure policy and the testable alloc/free routing for growing the water heaps: the world's and a player's display)
// The server's water simulation lives in one fixed TLSF heap, "WaterData_Server" (190 MiB on every pinned build, made by
// build/WaterHeapCreate; docs/re/world.md "The water store"). The World Capacity "Water" row is that heap's fill. Each
// player's game (a joined player's, and the host's own in a hosted game) keeps the water the server sends it in its own
// fixed TLSF heap, "WaterData_Client" (40 MiB on every pinned client build, made by build/WaterDisplayCreate). Kiln grows
// both with the same add-pool engine, registry and dispatch vtable as the Solid and Fog VoxelStores
// (voxel_store_dynamic.h, store_growth.h; StoreKind::Water, the side telling them apart: Server for the world's heap,
// Client for a display heap), with two differences this header holds:
//   - The water heap is made with allocator flags 0 (no AllowNull), so the game's own answer to a full heap is a choice
//     per call: its Fallback heap, null for a caller that passed AllowNull, or its own fatal out-of-memory error. When
//     Kiln cannot grow, the call goes back to the game unchanged (water_alloc_impl), so a full heap behaves exactly
//     as without Kiln.
//   - A pointer that is in neither the primary heap nor a Kiln pool came from the game's Fallback heap: its free goes
//     back to the game (route_free), never dropped.
// Header-only and free of Windows and game dependencies: the host tests run it under ASan/UBSan and TSan.
#pragma once

#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <string_view>

#include "voxel_store_dynamic.h"

namespace kb::wstore_dyn {

using vstore_dyn::kMiB;

// kiln-game-value: kept: the water heap's TLSF name ("WaterData_Server", 16 bytes, S:0x8a093a / C:0x1138d7a on
// 27410843 / 27410447).
inline constexpr std::string_view kServerHeapName = "WaterData_Server";

// kiln-game-value: kept: a player's water display heap's TLSF name ("WaterData_Client", 16 bytes, C:0x1e14518 on
// 27410447). build/WaterDisplayCreate (C:0x1137570 on 27410447) makes it when the game connects to a world, hosting or
// not: the display object's own TlsfAllocator at +0, build/water.display_size (40 MiB on all six pinned client builds),
// allocator flags 0, with the game's 6 MiB buffer for water messages and its message queue carved out of it. The server
// sends a player every water chunk it holds, nearest first (docs/re/world.md "Which water a player is sent"), so a server
// whose water heap grew can send more than 40 MiB holds. Without growth a full display heap answers per call (docs/re/world.md
// "A player's water display memory"): a flowing chunk's columns (its bulk) and the chunk map's growth ask with AllowNull,
// get null, and the game drops that chunk with its own line (that water does not show); the small fixed-size chunk records
// ask with flags 8 (zero-fill, no AllowNull) and take the game's Fallback heap, then its fatal out-of-memory error.
// Since 0.2.0-dev.33.17 Kiln grows it as it grows the world's.
inline constexpr std::string_view kDisplayHeapName = "WaterData_Client";

// kiln-game-value: kept: the game's own log lines when a player's water display memory, its message buffer or its
// message queue is full (the same text on all six pinned client builds, through the game's logger; C: addresses on
// 27410447). A full display heap reaches two "[client][water]" lines, both on AllowNull calls: a flowing chunk's columns
// (0x1e14610) and the chunk map's growth (0x1e14670). The flowing chunk's record line (0x1e145b0, matched by the same
// prefix) and "Failed to allocate new Client Chunk" (0x1e14740) sit on the null branches of flags-8 calls: kept in case a
// game update adds AllowNull there. The message lines are 0x1e14550 (the 6 MiB buffer) and 0x1e14700 (the queue of 1,024
// waiting messages).
inline constexpr std::string_view kClientChunkFullLine = "[Client][Water] Failed to allocate new Client Chunk";
inline constexpr std::string_view kClientFlowChunkFullLine = "[client][water] Cannot allocate WaterflowChunk";
inline constexpr std::string_view kClientChunkMapFullLine = "[client][water] Cannot insert WaterflowChunk into Map";
inline constexpr std::string_view kClientMessageFullLine = "[Client][Water] Declined Message. Message data allocator is full";
inline constexpr std::string_view kClientQueueFullLine = "[Client][Water] Declined Message. Message queue is full";

enum class ClientWaterFull : uint8_t {
    None = 0,
    Chunk = 1,    // the display heap refused water: a chunk, its columns, or the chunk map's growth
    Message = 2,  // the fixed 6 MiB buffer for water messages waiting to be applied (carved out of it) refused one
    Queue = 3,    // the fixed queue of those messages (1,024 entries) refused one
};

// Which of the game's lines a game log line is (kiln.log's one-time client warning).
inline ClientWaterFull client_water_full(std::string_view line) noexcept {
    if (line.find(kClientFlowChunkFullLine) != std::string_view::npos ||
        line.find(kClientChunkMapFullLine) != std::string_view::npos ||
        line.find(kClientChunkFullLine) != std::string_view::npos)
        return ClientWaterFull::Chunk;
    if (line.find(kClientMessageFullLine) != std::string_view::npos) return ClientWaterFull::Message;
    if (line.find(kClientQueueFullLine) != std::string_view::npos) return ClientWaterFull::Queue;
    return ClientWaterFull::None;
}

struct WaterConfig {
    bool enabled = true;          // kiln/config/build.json "waterStoreDynamic" (default true)
    uint64_t max_bytes = 0;       // "waterStoreMaxMiB": 0 = uncapped (the OS headroom guard only); else at least the stock heap
    bool cap_for_vanilla = false; // "waterStoreCapForVanilla" (default false): hold the server heap at stock while a non-Kiln player is in the world
};

// "waterStoreMaxMiB" as written in build.json (a JSON number) to whole MiB: a fraction is cut off; 0, a negative number,
// NaN and anything from 1e12 MiB up mean no cap (0). normalize_water_config then raises a cap below the stock heap to it.
inline uint64_t max_mib_from_json(double raw) noexcept {
    if (!(raw > 0.0 && raw < 1e12)) return 0;
    return static_cast<uint64_t>(raw);
}

// Normalises the build.json fields; a non-zero cap below the stock heap is raised to it (a cap never shrinks it).
inline WaterConfig normalize_water_config(bool enabled, uint64_t max_mib, uint64_t stock_bytes,
                                          bool cap_for_vanilla = false) noexcept {
    WaterConfig cfg{};
    cfg.enabled = enabled;
    cfg.cap_for_vanilla = cap_for_vanilla;
    if (max_mib == 0) return cfg;
    constexpr uint64_t kMaxSafeMiB = UINT64_MAX >> 20;
    if (max_mib >= kMaxSafeMiB) return cfg;  // effectively uncapped
    cfg.max_bytes = std::max<uint64_t>(max_mib * kMiB, stock_bytes);
    return cfg;
}

// The engine's Config for a water heap (the engine reads enabled and max_bytes only).
inline vstore_dyn::Config engine_config(const WaterConfig& w) noexcept {
    vstore_dyn::Config c{};
    c.enabled = w.enabled;
    c.max_bytes = w.max_bytes;
    return c;
}

// The engine's Config for the world's water heap with the optional vanilla-player cap applied: while cap_for_vanilla is
// on and at least one non-Kiln player is in the world, growth stops at the stock heap size (190 MiB). Never used for a
// player's display heap (display_engine_config).
inline vstore_dyn::Config effective_world_config(const WaterConfig& w, uint64_t stock_bytes,
                                                 bool vanilla_in_world) noexcept {
    vstore_dyn::Config c = engine_config(w);
    if (w.cap_for_vanilla && vanilla_in_world && stock_bytes > 0) c.max_bytes = stock_bytes;
    return c;
}

// ---- non-Kiln (vanilla) player detection (mirrors kiln_net.h constants so this header stays game/ABI-free) ----
inline constexpr uint32_t kPeerNone = 0u;
inline constexpr uint32_t kPeerServer = 0xFFFFFFFFu;
inline constexpr uint32_t kPeerLabBit = 0x80000000u;
inline constexpr uint32_t kPeerTransportGame = 1u;
inline constexpr uint32_t kPeerHasPlayer = 0x01u;
inline constexpr uint32_t kPeerProved = 0x04u;
inline constexpr uint32_t kPeerHeld = 0x08u;
inline constexpr uint32_t kPeerRefused = 0x20u;
inline constexpr uint32_t kPeerEnding = 0x40u;
inline constexpr uint32_t kPeerBlocked = 0x80u;
inline constexpr uint32_t kPeerStateInGame = 3u;  // game activates water replication slot only at player record state 3

struct PeerSnapshot {
    uint32_t peer = 0;
    uint32_t transport = 0;
    uint32_t flags = 0;
    uint32_t record_state = 0;
};

// True when this peer is a remote player without Kiln currently in the world (receiving water replication). Excludes
// proved Kiln peers, the local machine (host's own client, peer & 0x7F == 0), KILN_NET_PEER_SERVER, lab peers, peers
// still loading/waiting or leaving (record_state != 3), and peers held/refused/ending/blocked by the gate.
inline bool is_vanilla_in_world(const PeerSnapshot& p) noexcept {
    if (p.peer == kPeerNone || p.peer == kPeerServer) return false;
    if ((p.peer & kPeerLabBit) != 0) return false;
    if (p.transport != kPeerTransportGame) return false;
    if ((p.peer & 0x7Fu) == 0) return false;
    if ((p.flags & kPeerHasPlayer) == 0) return false;
    if ((p.flags & kPeerProved) != 0) return false;
    if ((p.flags & (kPeerHeld | kPeerRefused | kPeerEnding | kPeerBlocked)) != 0) return false;
    return p.record_state == kPeerStateInGame;
}

inline uint32_t count_vanilla_in_world(const PeerSnapshot* peers, size_t count) noexcept {
    if (!peers) return 0;
    uint32_t n = 0;
    for (size_t i = 0; i < count; ++i) {
        if (is_vanilla_in_world(peers[i])) ++n;
    }
    return n;
}

// The engine's Config for a player's display heap: the same switch ("waterStoreDynamic"), the same steps and OS headroom
// guard, and no cap. The display holds what the server sends: a cap there would only bring back the game's own answer to
// a full heap (its Fallback heap, then its out-of-memory error). "waterStoreMaxMiB" caps the world's heap, which is what
// the server sends from.
inline vstore_dyn::Config display_engine_config(const WaterConfig& w) noexcept {
    vstore_dyn::Config c{};
    c.enabled = w.enabled;
    c.max_bytes = 0;
    return c;
}

// Is this TLSF the water simulation's own heap? Its primary is the stock size the create call passed (build/water.heap_size)
// and its name is "WaterData_Server". Anything else (the client's display heap, a changed game) is left alone.
inline bool is_server_water_heap(uint64_t primary_size, uint64_t stock_size, std::string_view name) noexcept {
    return stock_size != 0 && primary_size == stock_size && name == kServerHeapName;
}

// Is this TLSF a player's water display heap? Its primary is build/water.display_size and its name "WaterData_Client".
inline bool is_display_water_heap(uint64_t primary_size, uint64_t stock_size, std::string_view name) noexcept {
    return stock_size != 0 && primary_size == stock_size && name == kDisplayHeapName;
}

// ---- a player's display heap: when kiln.log says the game's "full" line once ----

// The display growth's state in this game (set at install, then by each attach).
enum class DisplayGrowth : uint8_t {
    On = 0,           // the last display heap was attached: Kiln grows it
    OffByConfig = 1,  // "waterStoreDynamic": false
    Unmapped = 2,     // this game build: build.water_display_dynamic, its size or its gate function did not resolve
    Unavailable = 3,  // the shared registry, the hook or the last attach failed (its own line said why)
};

// What kiln.log says once when the game logs one of its lines (or nothing). A chunk line (ClientWaterFull::Chunk) comes only
// when the display heap gave a null, so with growth on it means Kiln could not grow it; the message buffer is a fixed 6 MiB
// block inside the heap that Kiln never grows. Either way the line is said only where growth did not help.
enum class DisplayNote : uint8_t {
    None = 0,
    GrowthOff = 1,       // the chunk line, growth off by kiln/config/build.json
    Unmapped = 2,        // the chunk line on a game build Kiln cannot grow it on
    ReserveReached = 3,  // the chunk line after Kiln stopped at the OS free-memory reserve
    CouldNotGrow = 4,    // the chunk line, growth on but this heap could not be grown (attach or pool failure)
    MessageBuffer = 5,   // the message line: the game's fixed buffer for water messages was full
    MessageQueue = 6,    // the queue line: the game's fixed queue of water messages was full
};

inline DisplayNote display_full_note(ClientWaterFull what, DisplayGrowth growth, bool reserve_reached) noexcept {
    switch (what) {
        case ClientWaterFull::None: return DisplayNote::None;
        case ClientWaterFull::Message: return DisplayNote::MessageBuffer;
        case ClientWaterFull::Queue: return DisplayNote::MessageQueue;
        case ClientWaterFull::Chunk: break;
    }
    if (growth == DisplayGrowth::OffByConfig) return DisplayNote::GrowthOff;
    if (growth == DisplayGrowth::Unmapped) return DisplayNote::Unmapped;
    if (growth == DisplayGrowth::On && reserve_reached) return DisplayNote::ReserveReached;
    return DisplayNote::CouldNotGrow;
}

// The game's Water fraction (build/WaterUsedBudget): (used(heap) - capacity(sub)) / (capacity(heap) - capacity(sub)), the
// sub-heap being a TLSF carved out of the heap whole. Kiln's: the same numerator over the room the heap can still reach,
// its capacity plus the OS headroom (or up to the configured cap), as building memory's meter since 0.2.0-dev.33.10.
// 0..1; 1 when nothing is left.
inline float water_meter_ratio(uint64_t used_bytes, uint64_t capacity_bytes, uint64_t sub_capacity_bytes,
                               uint64_t os_safe_headroom, uint64_t configured_max_bytes) noexcept {
    uint64_t budget = capacity_bytes > UINT64_MAX - os_safe_headroom ? UINT64_MAX : capacity_bytes + os_safe_headroom;
    if (configured_max_bytes > 0) budget = std::min(budget, std::max(capacity_bytes, configured_max_bytes));
    const uint64_t num = used_bytes > sub_capacity_bytes ? used_bytes - sub_capacity_bytes : 0;
    const uint64_t den = budget > sub_capacity_bytes ? budget - sub_capacity_bytes : 0;
    if (den == 0) return 1.0f;
    const double r = static_cast<double>(num) / static_cast<double>(den);
    if (!(r >= 0.0)) return 0.0f;
    return r >= 1.0 ? 1.0f : static_cast<float>(r);
}

// The game's own fraction for the same numbers (what a server without the growth reports), for logs and tests.
inline double game_water_ratio(uint64_t used_bytes, uint64_t capacity_bytes, uint64_t sub_capacity_bytes) noexcept {
    const uint64_t num = used_bytes > sub_capacity_bytes ? used_bytes - sub_capacity_bytes : 0;
    const uint64_t den = capacity_bytes > sub_capacity_bytes ? capacity_bytes - sub_capacity_bytes : 0;
    return den ? static_cast<double>(num) / static_cast<double>(den) : 1.0;
}

// The meter ratio returned to WaterUsedBudget: normal grown-heap ratio unless vanilla_cap_active is true, in which case
// the ratio is computed against the stock heap size (190 MiB) with 0 headroom — even if pools were added earlier — so
// the game's 90% trim packs far active chunks back toward the stock limit while a player without Kiln is in the world.
inline float effective_water_meter_ratio(uint64_t used_bytes, uint64_t capacity_bytes, uint64_t sub_capacity_bytes,
                                         uint64_t os_safe_headroom, uint64_t configured_max_bytes, uint64_t stock_bytes,
                                         bool vanilla_cap_active) noexcept {
    if (vanilla_cap_active && stock_bytes > 0)
        return water_meter_ratio(used_bytes, stock_bytes, sub_capacity_bytes, 0, stock_bytes);
    return water_meter_ratio(used_bytes, capacity_bytes, sub_capacity_bytes, os_safe_headroom, configured_max_bytes);
}

// Offsets of the water handle and simulation (sigdb build/water.*; synthetic in host tests).
struct WaterOffsets {
    int64_t heap_alloc = -1;   // handle + heap_alloc: the TlsfAllocator "WaterData_Server"
    int64_t heap_size = -1;    // the stock heap size WaterHeapCreate passes (0xbe00000, 190 MiB, on every pinned build)
    int64_t sim_heap = -1;     // [sim + sim_heap]: the heap's TlsfAllocator
    int64_t sim_subheap = -1;  // sim + sim_subheap: the sub-heap TlsfAllocator carved out of the heap
    int64_t sim_world = -1;    // lab only, may stay -1: [sim + sim_world] + trim_radius is the trim radius
    int64_t trim_radius = -1;

    bool valid() const noexcept {
        return heap_alloc >= 0 && heap_alloc % static_cast<int64_t>(alignof(void*)) == 0 && heap_size > 0 &&
               sim_heap >= 0 && sim_heap % static_cast<int64_t>(alignof(void*)) == 0 && sim_subheap > sim_heap;
    }
};

// ---- allocation routing ----

struct WaterAllocOutcome {
    vstore_dyn::ExpandOutcome engine{};  // what the add-pool engine did (grew, denied, ...)
    void* ptr = nullptr;
    bool game_answered = false;  // the heap could not grow: the game's own full-heap answer (Fallback heap, null or fatal)
};

// alloc for the water heap: the engine's (primary, then Kiln's pools, growing in steps; always with AllowNull so the game
// never falls back while Kiln can still grow), then, when nothing could be had, the game's own call with the caller's
// flags: exactly what a full heap does without Kiln.
template <typename Ops>
inline WaterAllocOutcome water_alloc_impl(vstore_dyn::InstanceSlot& st, void* self, size_t size, size_t align, uint8_t flags,
                                          uint8_t tag, const vstore_dyn::Offsets& off, const vstore_dyn::Config& cfg,
                                          Ops& ops) noexcept {
    WaterAllocOutcome out{};
    out.engine = vstore_dyn::dynamic_alloc_impl(st, self, size, align, flags, tag, off, cfg, ops);
    out.ptr = out.engine.ptr;
    if (!out.ptr) {
        out.game_answered = true;
        // Said before the game's answer, which can be its fatal out-of-memory error.
        if constexpr (requires { ops.cannot_grow(st, out.engine, size); }) ops.cannot_grow(st, out.engine, size);
        out.ptr = st.orig_vt.alloc(self, size, align, flags, tag);
    }
    return out;
}

enum class FreeRoute : uint8_t {
    Primary = 0,  // the stock heap: the game's own free
    KilnPool = 1, // one of Kiln's pools: tlsf_free on the shared control (the engine's checked path)
    Game = 2,     // neither: the game's Fallback heap (its free forwards it there) or a pointer the game must judge
};

// Where a pointer's free belongs. extra_head is read under the allocator's spinlock (the list only ever gains nodes at
// its head while the slot is open). A Kiln pool holds [base + 8, base + size): the engine's own membership rule.
inline FreeRoute route_free(uintptr_t addr, uintptr_t primary_base, uint64_t primary_size,
                            const vstore_dyn::ExtraPoolNode* extra_head) noexcept {
    if (addr >= primary_base && addr - primary_base < primary_size) return FreeRoute::Primary;
    for (const vstore_dyn::ExtraPoolNode* ep = extra_head; ep; ep = ep->next) {
        const uintptr_t pbase = reinterpret_cast<uintptr_t>(ep->base);
        if (addr >= pbase + vstore_dyn::kTlsfAllocOverhead && addr - pbase < ep->size) return FreeRoute::KilnPool;
    }
    return FreeRoute::Game;
}

template <typename Ops>
inline FreeRoute water_free_impl(vstore_dyn::InstanceSlot& st, void* self, void* ptr, uint8_t tag,
                                 const vstore_dyn::Offsets& off, Ops& ops) noexcept {
    if (!ptr) return FreeRoute::Game;
    const uintptr_t addr = reinterpret_cast<uintptr_t>(ptr);
    FreeRoute route = FreeRoute::Primary;
    if (!(addr >= st.primary_base && addr - st.primary_base < st.primary_size)) {
        auto* word = reinterpret_cast<uint32_t*>(static_cast<uint8_t*>(self) + off.tlsf_spinlock);
        vstore_dyn::acquire_tlsf_spinlock(word, ops.yield_thread);
        route = route_free(addr, st.primary_base, st.primary_size, st.extra_pools_head);
        vstore_dyn::release_tlsf_spinlock(word);
    }
    switch (route) {
        case FreeRoute::KilnPool:
            vstore_dyn::dynamic_free_impl(st, self, ptr, tag, off, ops);  // checks the block header again under the lock
            break;
        case FreeRoute::Primary:
        case FreeRoute::Game:
            st.orig_vt.free(self, ptr, tag);
            break;
    }
    return route;
}

}  // namespace kb::wstore_dyn

// SPDX-License-Identifier: MIT
// gate: binder worldState (pure policy and the testable alloc/free routing for growing the water simulation's TLSF heap)
// The server's water simulation lives in one fixed TLSF heap, "WaterData_Server" (190 MiB on every pinned build, made by
// build/WaterHeapCreate; docs/re/world.md "The water store"). The World Capacity "Water" row is that heap's fill. Kiln
// grows it with the same add-pool engine, registry and dispatch vtable as the Solid and Fog VoxelStores
// (voxel_store_dynamic.h, store_growth.h; StoreKind::Water), with two differences this header holds:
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
// 27410843 / 27410447). A player's game makes a separate fixed 40 MiB "WaterData_Client" display heap (C:0x1137570 on
// 27410447, not through WaterHeapCreate) for the water chunks the server sends it; Kiln does not grow that one (see
// client_water_full below).
inline constexpr std::string_view kServerHeapName = "WaterData_Server";

// kiln-game-value: kept: the game's own log lines when a player's water display memory is full (the same text on all six
// pinned client builds; C:0x1e14740 / 0x1e14550 on 27410447, both through the game's logger). The server sends a player
// every water chunk it holds, nearest first (docs/re/world.md "Which water a player is sent"), so a server whose water
// heap grew can send more than that fixed heap holds: the player's game then skips those chunks and that water does not
// show for that player. The server's water is not touched.
inline constexpr std::string_view kClientChunkFullLine = "[Client][Water] Failed to allocate new Client Chunk";
inline constexpr std::string_view kClientMessageFullLine = "[Client][Water] Declined Message. Message data allocator is full";

enum class ClientWaterFull : uint8_t {
    None = 0,
    Chunk = 1,    // the 40 MiB display heap refused a new chunk
    Message = 2,  // the message buffer carved out of it refused a chunk message
};

// Which of the two lines a game log line is (kiln.log's one-time client warning).
inline ClientWaterFull client_water_full(std::string_view line) noexcept {
    if (line.find(kClientChunkFullLine) != std::string_view::npos) return ClientWaterFull::Chunk;
    if (line.find(kClientMessageFullLine) != std::string_view::npos) return ClientWaterFull::Message;
    return ClientWaterFull::None;
}

struct WaterConfig {
    bool enabled = true;     // kiln/config/build.json "waterStoreDynamic" (default true)
    uint64_t max_bytes = 0;  // "waterStoreMaxMiB": 0 = uncapped (the OS headroom guard only); else at least the stock heap
};

// "waterStoreMaxMiB" as written in build.json (a JSON number) to whole MiB: a fraction is cut off; 0, a negative number,
// NaN and anything from 1e12 MiB up mean no cap (0). normalize_water_config then raises a cap below the stock heap to it.
inline uint64_t max_mib_from_json(double raw) noexcept {
    if (!(raw > 0.0 && raw < 1e12)) return 0;
    return static_cast<uint64_t>(raw);
}

// Normalises the two build.json fields; a non-zero cap below the stock heap is raised to it (a cap never shrinks it).
inline WaterConfig normalize_water_config(bool enabled, uint64_t max_mib, uint64_t stock_bytes) noexcept {
    WaterConfig cfg{};
    cfg.enabled = enabled;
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

// Is this TLSF the water simulation's own heap? Its primary is the stock size the create call passed (build/water.heap_size)
// and its name is "WaterData_Server". Anything else (the client's display heap, a changed game) is left alone.
inline bool is_server_water_heap(uint64_t primary_size, uint64_t stock_size, std::string_view name) noexcept {
    return stock_size != 0 && primary_size == stock_size && name == kServerHeapName;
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

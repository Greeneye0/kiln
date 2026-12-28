// SPDX-License-Identifier: MIT
// gate: binder worldState (pure policy/math and testable multi-pool TLSF engine core for dynamic Solid and Fog VoxelStores and the water heap)
// Header-only portable core with zero Windows or game-binary dependencies so host unit tests run directly under
// ASan/UBSan against a real TLSF 3.1 mock while kiln-build.dll executes the exact same logic in production.
#pragma once

#include <algorithm>
#include <array>
#include <atomic>
#include <bit>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <new>

#if defined(__x86_64__) || defined(_M_X64) || defined(__i386__) || defined(_M_IX86)
#include <immintrin.h>
#endif

namespace kb::vstore_dyn {

// ---- Policy & TLSF 3.1 algorithm constants ----
inline constexpr uint64_t kMiB = 1ULL << 20;
inline constexpr uint64_t kGranularity = 64ULL << 10;          // 64 KiB Windows VirtualAlloc allocation granularity
// kiln-game-value: kept: stock Solid VoxelStore primary terraformingSize (38 MiB = 0x2600000; Fog is 20 MiB = 0x1400000), verified 11/11 builds (docs/re/build.md §18)
inline constexpr uint64_t kVanillaSolidSize = 38ULL * kMiB;
// kiln-game-value: kept: stock Fog VoxelStore primary terraformingSize (20 MiB = 0x1400000), the second VoxelWorld the world
// state makes (S:0x7b575d on 27410843; docs/re/build.md §19). 0.2.0-dev.33.17 (KR-TC92): clearing the Shroud writes here, and
// a world with many large Flame Altar areas fills it; the same add-pool grows it.
inline constexpr uint64_t kVanillaFogSize = 20ULL * kMiB;
inline constexpr uint64_t kMinMaxMiB = 38ULL;                  // non-zero voxelStoreMaxMiB clamps >= primary 38 MiB
inline constexpr uint64_t kMinStepBytes = 32ULL * kMiB;        // initial dynamic expansion slab (32 MiB)
inline constexpr uint64_t kMaxStepBytes = 256ULL * kMiB;       // doubling schedule cap: 32 -> 64 -> 128 -> 256 MiB
// kiln-game-value: not a game value: TLSF 3.1 single-pool upper bound (4 GiB - 64 KiB, aligned to 64 KiB granularity)
inline constexpr uint64_t kTlsfSinglePoolMax = 0xFFFF0000ULL;
// kiln-game-value: not a game value: TLSF 3.1 control_t, pool sentinel, and per-block header sizes
inline constexpr uint64_t kTlsfControlBytes = 0x1988ULL;
inline constexpr uint64_t kTlsfPoolOverhead = 0x10ULL;
inline constexpr uint64_t kTlsfAllocOverhead = 8ULL;
inline constexpr uint64_t kPoolHeadroomExtra = 64ULL << 10;    // 64 KiB alignment/header slack per slab
inline constexpr uint64_t kMinReserveBytes = 512ULL * kMiB;    // adaptive OS safety reserve lower bound (4 GB VPS)
inline constexpr uint64_t kMaxReserveBytes = 2048ULL * kMiB;   // adaptive OS safety reserve upper bound (16 GB+ PC/server)
inline constexpr uint64_t kPhysCushionBytes = 512ULL * kMiB;   // physical RAM burst cushion (never thrash into swap)

// kiln-game-value: kept: TlsfAllocator spinlock bit (0x80000000), AllowNull/NoFallback flag (0x04), DebugPoison flag (0x10) and fill word (0x7f800bad) verified 11/11 builds
inline constexpr uint32_t kSpinlockLocked = 0x80000000u;
inline constexpr uint8_t kFlagAllowNull = 0x04u;
inline constexpr uint8_t kFlagDebugPoison = 0x10u;
inline constexpr uint32_t kDebugPoisonWord = 0x7f800badu;

// Mip-aware vanilla client compatibility envelope (VOXELSTORE-DYNAMIC.md §4 + SMEAR-RE.md §4)
inline constexpr uint32_t kVanillaEnvelopeChunks = 30000u;
inline constexpr uint32_t kVanillaEnvelopeEarlyChunks = 25000u;
inline constexpr uint64_t kVanillaEnvelopePhysicalBytes = 32ULL * kMiB;

// A hosted game holds up to nine tracked stores at once (server and client, Solid and Fog, plus since 0.2.0-dev.33.17 the
// server's water heap and the host's own water display heap; since 1.0 up to three heaps of animated bodies when a mod
// needs them), and a world switch can hold the next world's nine before the last world's close frees theirs. A store past this many is left at its stock size, so keep room to spare: a lookup
// stops at its own slot (taken lowest first), so unused slots cost the hot path nothing.
inline constexpr size_t kMaxTrackedInstances = 20;

// Which grown heap an allocator is. Solid and Fog are the world state's two VoxelStores, told apart by their stock
// terraformingSize (store_kind_for, stock_size). Water is the water simulation's own TLSF heap "WaterData_Server"
// (0.2.0-dev.33.17, water_store_dynamic.h): not a VoxelStore; its stock size comes from sigdb (build/water.heap_size), and
// its alloc, free, meter and log lines are water_store_dynamic.cpp's. Bodies is a world's heap of animated bodies (since
// 1.0, body_store.h), the same way with body_store.cpp. The HUD Voxels meter, the stats API and the
// vanilla-client envelope read Solid only.
enum class StoreKind : uint8_t {
    Solid = 0,
    Fog = 1,
    Water = 2,
    Bodies = 3,
};

// The kind's name in kiln.log lines.
inline const char* store_kind_label(StoreKind kind) noexcept {
    return kind == StoreKind::Bodies ? "Bodies" : kind == StoreKind::Water ? "Water" : kind == StoreKind::Fog ? "Fog" : "Solid";
}

// The kind of a VoxelStore made with this terraformingSize; false for any other store (left alone).
inline bool store_kind_for(uint64_t terraforming_size, StoreKind& out) noexcept {
    if (terraforming_size == kVanillaSolidSize) {
        out = StoreKind::Solid;
        return true;
    }
    if (terraforming_size == kVanillaFogSize) {
        out = StoreKind::Fog;
        return true;
    }
    return false;
}

// A VoxelStore kind's stock size; 0 for Water and Bodies (sigdb has theirs).
inline uint64_t stock_size(StoreKind kind) noexcept {
    return kind == StoreKind::Fog ? kVanillaFogSize : kind == StoreKind::Solid ? kVanillaSolidSize : 0ULL;
}

enum class StoreSide : uint8_t {
    Unknown = 0,
    Server = 1,
    Client = 2,
};

inline const char* side_label(StoreSide side) noexcept {
    switch (side) {
        case StoreSide::Server: return "server";
        case StoreSide::Client: return "client";
        default: return "unknown";
    }
}

struct Config {
    bool enabled = true;
    bool fog = true;         // the Fog store grows too (needs enabled)
    uint64_t max_bytes = 0;  // 0 = uncapped (bounded only by OS headroom); a ceiling per store
};

// Normalize raw config fields from kiln/config/build.json ("voxelStoreDynamic", "voxelStoreMaxMiB", "fogStoreDynamic").
inline Config normalize_config(bool enabled, uint64_t max_mib, bool fog = true) noexcept {
    Config cfg{};
    cfg.enabled = enabled;
    cfg.fog = enabled && fog;
    if (max_mib == 0) {
        cfg.max_bytes = 0;
    } else {
        const uint64_t clamped_mib = std::max<uint64_t>(max_mib, kMinMaxMiB);
        constexpr uint64_t kMaxSafeMiB = UINT64_MAX >> 20;
        cfg.max_bytes = (clamped_mib >= kMaxSafeMiB) ? 0ULL : (clamped_mib * kMiB);
    }
    return cfg;
}

inline uint64_t round_up_64k(uint64_t bytes) noexcept {
    if (bytes > UINT64_MAX - (kGranularity - 1ULL)) return UINT64_MAX & ~(kGranularity - 1ULL);
    return (bytes + (kGranularity - 1ULL)) & ~(kGranularity - 1ULL);
}

inline uint64_t round_down_64k(uint64_t bytes) noexcept {
    return bytes & ~(kGranularity - 1ULL);
}

struct OsMemBudget {
    uint64_t total_phys = 0;
    uint64_t avail_phys = 0;
    uint64_t avail_commit = 0;
    uint64_t reserve = 0;
    uint64_t safe_headroom = 0;
};

// Computes safe additional commit headroom from GlobalMemoryStatusEx inputs.
// Adaptive reserve: clamp(totalPhys / 8, 512 MiB, 2 GiB); respects both OS commit limit and physical RAM + 512 MiB.
inline OsMemBudget compute_os_budget(uint64_t total_phys, uint64_t avail_phys, uint64_t avail_commit) noexcept {
    if (total_phys == 0) return {};
    const uint64_t reserve = std::clamp<uint64_t>(total_phys / 8ULL, kMinReserveBytes, kMaxReserveBytes);
    const uint64_t phys_plus_cushion = (avail_phys > UINT64_MAX - kPhysCushionBytes)
                                           ? UINT64_MAX
                                           : (avail_phys + kPhysCushionBytes);
    const uint64_t effective_avail = std::min<uint64_t>(avail_commit, phys_plus_cushion);
    const uint64_t safe_headroom = (effective_avail > reserve) ? (effective_avail - reserve) : 0ULL;
    return {total_phys, avail_phys, avail_commit, reserve, safe_headroom};
}

enum class PoolDeny : uint8_t {
    None = 0,
    RequestTooLarge = 1,
    CapReached = 2,
    OsHeadroomExhausted = 3,
    FrozenOrDestroying = 4,
};

struct PoolPlan {
    uint64_t pool_bytes = 0;
    uint64_t next_step_after = kMinStepBytes;
    PoolDeny deny = PoolDeny::None;
    uint64_t minimum_bytes = 0;
};

// Computes the next dynamic TLSF slab size given a failed allocation request, current state, OS headroom, and optional cap.
// Doubling schedule: 32 -> 64 -> 128 -> 256 MiB, floored at 2*req + align + 64 KiB, clamped to tight-RAM/cap headroom,
// hard-capped per individual pool at < 4 GiB (TLSF 3.1 single-pool max).
inline PoolPlan plan_next_pool(uint64_t req_size, uint64_t req_align, uint64_t current_capacity,
                               uint64_t next_step, uint64_t os_safe_headroom,
                               uint64_t configured_max_bytes) noexcept {
    const uint64_t clamped_step = std::clamp<uint64_t>(next_step, kMinStepBytes, kMaxStepBytes);
    const uint64_t align_pad = std::max<uint64_t>(req_align, 16ULL);
    if (req_size == 0 || req_size > kTlsfSinglePoolMax || align_pad > kTlsfSinglePoolMax ||
        (req_align > 8 && !std::has_single_bit(req_align)) ||
        req_size > kTlsfSinglePoolMax - align_pad ||
        (req_size + align_pad) > kTlsfSinglePoolMax - kPoolHeadroomExtra) {
        return {0ULL, clamped_step, PoolDeny::RequestTooLarge};
    }

    // TLSF memalign searches for adjust(adjust(req,8) + alignment + sizeof(block_header), alignment).
    // The segregated-list search then rounds *up* to one of 32 classes per power of two.
    // A smaller empty pool cannot satisfy that search even if the payload fits byte-for-byte.
    uint64_t block = std::max<uint64_t>(24, (req_size + 7) & ~7ULL);
    if (req_align > 8) block = (block + 32 + req_align * 2 - 1) & ~(req_align - 1);
    const uint64_t quantum = block < 256 ? 8 : (1ULL << (std::bit_width(block) - 6));
    const uint64_t searchable = (block + quantum - 1) & ~(quantum - 1);
    const uint64_t min_pool = round_up_64k(std::max<uint64_t>(req_size + align_pad + kPoolHeadroomExtra,
                                                              searchable + kTlsfPoolOverhead));
    if (min_pool > kTlsfSinglePoolMax) {
        return {0ULL, clamped_step, PoolDeny::RequestTooLarge};
    }

    uint64_t cap_headroom = UINT64_MAX - current_capacity;
    if (configured_max_bytes > 0) {
        cap_headroom = (configured_max_bytes > current_capacity) ? (configured_max_bytes - current_capacity) : 0ULL;
    }

    const uint64_t allowed = round_down_64k(std::min<uint64_t>(os_safe_headroom, cap_headroom));
    if (allowed < min_pool) {
        const bool cap_limited = (configured_max_bytes > 0) && (round_down_64k(cap_headroom) < min_pool);
        return {0ULL, clamped_step, cap_limited ? PoolDeny::CapReached : PoolDeny::OsHeadroomExhausted};
    }

    uint64_t doubled_req = kTlsfSinglePoolMax;
    if (req_size <= (kTlsfSinglePoolMax - align_pad - kPoolHeadroomExtra) / 2ULL) {
        doubled_req = req_size * 2ULL + align_pad + kPoolHeadroomExtra;
    }
    const uint64_t desired = std::min<uint64_t>(std::max<uint64_t>(clamped_step, round_up_64k(doubled_req)),
                                                kTlsfSinglePoolMax);
    const uint64_t pool_bytes = std::min<uint64_t>(std::max(desired, min_pool), allowed);
    const uint64_t next_after = std::min<uint64_t>(clamped_step * 2ULL, kMaxStepBytes);
    return {pool_bytes, next_after, PoolDeny::None, min_pool};
}

// Physical arena occupancy including TLSF 3.1 per-block headers, control structure, and per-pool sentinels.
inline uint64_t compute_true_physical(uint64_t used_bytes, uint32_t live_alloc_count, uint32_t pool_count) noexcept {
    uint64_t total = used_bytes;
    const uint64_t block_headers = static_cast<uint64_t>(live_alloc_count) * kTlsfAllocOverhead;
    total = (total > UINT64_MAX - block_headers) ? UINT64_MAX : (total + block_headers);
    total = (total > UINT64_MAX - kTlsfControlBytes) ? UINT64_MAX : (total + kTlsfControlBytes);
    const uint64_t pool_overhead = static_cast<uint64_t>(pool_count) * kTlsfPoolOverhead;
    total = (total > UINT64_MAX - pool_overhead) ? UINT64_MAX : (total + pool_overhead);
    return total;
}

// OS-headroom-relative HUD ratio for VoxelWorld::getUsedTerraformingBudget (yellow at 0.90, red at 1.00).
inline float compute_hud_ratio(uint64_t true_physical, uint64_t total_capacity_bytes,
                               uint64_t os_safe_headroom, uint64_t configured_max_bytes) noexcept {
    uint64_t effective_budget = (total_capacity_bytes > UINT64_MAX - os_safe_headroom)
                                    ? UINT64_MAX
                                    : (total_capacity_bytes + os_safe_headroom);
    if (configured_max_bytes > 0) {
        const uint64_t ceiling = std::max<uint64_t>(total_capacity_bytes, configured_max_bytes);
        effective_budget = std::min<uint64_t>(effective_budget, ceiling);
    }
    if (effective_budget == 0) return 1.0f;
    const double r = static_cast<double>(true_physical) / static_cast<double>(effective_budget);
    if (!(r >= 0.0)) return 0.0f;
    if (r >= 1.0) return 1.0f;
    return static_cast<float>(r);
}

// Mip-aware vanilla client compatibility threshold (includes early L6+pending-mip guard before updateMips drains).
inline bool is_over_vanilla_envelope(uint32_t pool_count, uint32_t chunks,
                                     uint64_t true_physical, uint32_t pending_mips) noexcept {
    return (pool_count > 1u) ||
           (chunks >= kVanillaEnvelopeChunks) ||
           (true_physical >= kVanillaEnvelopePhysicalBytes) ||
           (pending_mips > 0u && chunks >= kVanillaEnvelopeEarlyChunks);
}

// Exact 88-byte AllocatorStats snapshot layout copied by Allocator::getStats.
// Verified at boot against sigdb captures (tlsf.stats_used/live_count and heap.*).
struct AllocatorStatsSnapshot {
    uint64_t used_bytes = 0;
    uint64_t peak_used_bytes = 0;
    uint32_t live_alloc_count = 0;
    uint32_t peak_alloc_count = 0;
    uint64_t fallback_used_bytes = 0;
    uint64_t fallback_peak_used_bytes = 0;
    uint32_t fallback_live_count = 0;
    uint32_t fallback_peak_count = 0;
    uint32_t pool_count = 0;
    uint32_t peak_pool_count = 0;
    uint64_t committed_pool_bytes = 0;
    uint64_t peak_committed_bytes = 0;
    uint64_t total_alloc_calls = 0;
    uint64_t total_capacity_bytes = 0;
};
// kiln-game-value: sigdb build/AllocatorGetStats 88-byte SSE copy (11 x u64, cross-checked against sigdb stats offsets at boot)
static_assert(sizeof(AllocatorStatsSnapshot) == 88);

// Runtime-populated TlsfAllocator/VoxelStore field offsets (100% sigdb-captured in production; synthetic in host tests).
struct Offsets {
    int64_t world_store = -1;
    int64_t vstore_alloc = -1;
    int64_t vstore_params_terraforming_size = -1;
    int64_t vstore_chunk_map = -1;
    int64_t hmap_count = -1;
    int64_t vstore_mip_set = -1;
    int64_t mip_set_count = -1;
    int64_t tlsf_heap = -1;
    int64_t tlsf_parent_alloc = -1;
    int64_t tlsf_spinlock = -1;
    int64_t tlsf_primary_ptr = -1;
    int64_t tlsf_primary_size = -1;
    int64_t tlsf_control = -1;
    int64_t tlsf_stats_live_count = -1;
    int64_t tlsf_stats_used = -1;
    int64_t tlsf_is_frozen = -1;
    int64_t tlsf_flags = -1;
    int64_t heap_name_ptr = -1;
    int64_t heap_name_len = -1;
    int64_t heap_pool_count = -1;
    int64_t heap_peak_pools = -1;
    int64_t heap_committed = -1;
    int64_t heap_peak_committed = -1;
    int64_t heap_capacity = -1;

    // Cross-checks that all required offsets resolved cleanly and agree with AllocatorStatsSnapshot's layout.
    bool valid() const noexcept {
        if (world_store < 0 || vstore_alloc < 0 || vstore_params_terraforming_size < 0 || vstore_chunk_map < 0 ||
            hmap_count < 0 || vstore_mip_set < 0 || mip_set_count < 0 || tlsf_heap < 0 || tlsf_parent_alloc < 0 ||
            tlsf_spinlock < 0 || tlsf_primary_ptr < 0 || tlsf_primary_size < 0 || tlsf_control < 0 ||
            tlsf_stats_live_count < 0 || tlsf_stats_used < 0 || tlsf_is_frozen < 0 || tlsf_flags < 0 ||
            heap_name_ptr < 0 || heap_name_len < 0 || heap_pool_count < 0 || heap_peak_pools < 0 ||
            heap_committed < 0 || heap_peak_committed < 0 || heap_capacity < 0) {
            return false;
        }
        // Cross-check the embedded heap and the boundaries of the stats copy before using
        // captured offsets for interlocked operations or writes into the allocator.
        if (vstore_alloc != sizeof(void*) || tlsf_heap != sizeof(void*) || tlsf_control != tlsf_heap ||
            tlsf_primary_ptr % alignof(void*) || tlsf_primary_ptr <= tlsf_flags ||
            tlsf_primary_size - tlsf_primary_ptr != sizeof(void*) || tlsf_stats_used <= tlsf_primary_size ||
            tlsf_stats_used % alignof(AllocatorStatsSnapshot) ||
            tlsf_spinlock - tlsf_stats_used != sizeof(AllocatorStatsSnapshot) ||
            tlsf_parent_alloc - tlsf_spinlock != sizeof(void*) || tlsf_is_frozen - tlsf_parent_alloc != sizeof(void*) ||
            vstore_chunk_map - vstore_alloc <= tlsf_is_frozen || hmap_count >= vstore_mip_set - vstore_chunk_map)
            return false;
        // Verify AllocatorStatsSnapshot fields match sigdb-captured offsets relative to tlsf_stats_used.
        return tlsf_stats_live_count == tlsf_stats_used + static_cast<int64_t>(offsetof(AllocatorStatsSnapshot, live_alloc_count)) &&
               (tlsf_heap + heap_pool_count) == tlsf_stats_used + static_cast<int64_t>(offsetof(AllocatorStatsSnapshot, pool_count)) &&
               (tlsf_heap + heap_peak_pools) == tlsf_stats_used + static_cast<int64_t>(offsetof(AllocatorStatsSnapshot, peak_pool_count)) &&
               (tlsf_heap + heap_committed) == tlsf_stats_used + static_cast<int64_t>(offsetof(AllocatorStatsSnapshot, committed_pool_bytes)) &&
               (tlsf_heap + heap_peak_committed) == tlsf_stats_used + static_cast<int64_t>(offsetof(AllocatorStatsSnapshot, peak_committed_bytes)) &&
               (tlsf_heap + heap_capacity) == tlsf_stats_used + static_cast<int64_t>(offsetof(AllocatorStatsSnapshot, total_capacity_bytes));
    }

    // The TlsfAllocator part alone (every grown heap's, the water heap's included): valid()'s checks minus the
    // VoxelStore's own fields.
    bool tlsf_valid() const noexcept {
        if (tlsf_heap < 0 || tlsf_parent_alloc < 0 || tlsf_spinlock < 0 || tlsf_primary_ptr < 0 || tlsf_primary_size < 0 ||
            tlsf_control < 0 || tlsf_stats_live_count < 0 || tlsf_stats_used < 0 || tlsf_is_frozen < 0 ||
            tlsf_flags < 0 || heap_name_ptr < 0 || heap_name_len < 0 || heap_pool_count < 0 || heap_peak_pools < 0 ||
            heap_committed < 0 || heap_peak_committed < 0 || heap_capacity < 0)
            return false;
        if (tlsf_heap != sizeof(void*) || tlsf_control != tlsf_heap || tlsf_primary_ptr % alignof(void*) ||
            tlsf_primary_ptr <= tlsf_flags || tlsf_primary_size - tlsf_primary_ptr != sizeof(void*) ||
            tlsf_stats_used <= tlsf_primary_size || tlsf_stats_used % alignof(AllocatorStatsSnapshot) ||
            tlsf_spinlock - tlsf_stats_used != sizeof(AllocatorStatsSnapshot) ||
            tlsf_parent_alloc - tlsf_spinlock != sizeof(void*) || tlsf_is_frozen - tlsf_parent_alloc != sizeof(void*))
            return false;
        return tlsf_stats_live_count == tlsf_stats_used + static_cast<int64_t>(offsetof(AllocatorStatsSnapshot, live_alloc_count)) &&
               (tlsf_heap + heap_pool_count) == tlsf_stats_used + static_cast<int64_t>(offsetof(AllocatorStatsSnapshot, pool_count)) &&
               (tlsf_heap + heap_peak_pools) == tlsf_stats_used + static_cast<int64_t>(offsetof(AllocatorStatsSnapshot, peak_pool_count)) &&
               (tlsf_heap + heap_committed) == tlsf_stats_used + static_cast<int64_t>(offsetof(AllocatorStatsSnapshot, committed_pool_bytes)) &&
               (tlsf_heap + heap_peak_committed) == tlsf_stats_used + static_cast<int64_t>(offsetof(AllocatorStatsSnapshot, peak_committed_bytes)) &&
               (tlsf_heap + heap_capacity) == tlsf_stats_used + static_cast<int64_t>(offsetof(AllocatorStatsSnapshot, total_capacity_bytes));
    }

    int64_t abs_pool_count() const noexcept { return tlsf_heap + heap_pool_count; }
    int64_t abs_peak_pools() const noexcept { return tlsf_heap + heap_peak_pools; }
    int64_t abs_committed() const noexcept { return tlsf_heap + heap_committed; }
    int64_t abs_peak_committed() const noexcept { return tlsf_heap + heap_peak_committed; }
    int64_t abs_capacity() const noexcept { return tlsf_heap + heap_capacity; }
};

// Calling convention for TlsfAllocator virtual methods (x64 Windows ABI on Windows; native C ABI on Linux host tests).
#if defined(_WIN32)
#define KILN_VSTORE_VCALL __fastcall
#else
#define KILN_VSTORE_VCALL
#endif

// Exact 5-slot Allocator vtable layout (verified at C:0x14013e8 across 11/11 builds).
struct TlsfVtable {
    void*(KILN_VSTORE_VCALL* dtor)(void* self, uint32_t flags);
    void*(KILN_VSTORE_VCALL* alloc)(void* self, size_t size, size_t align, uint8_t flags, uint8_t tag);
    void(KILN_VSTORE_VCALL* free)(void* self, void* ptr, uint8_t tag);
    void*(KILN_VSTORE_VCALL* slot3)(void* self, void* out);
    void*(KILN_VSTORE_VCALL* get_flags)(void* self, void* out);
};

// kiln-game-value: kept: exact 5-slot Allocator vtable layout verified across 11/11 builds (docs/re/build.md §18)
static_assert(sizeof(TlsfVtable) == 5 * sizeof(void*) && offsetof(TlsfVtable, alloc) == sizeof(void*) &&
              offsetof(TlsfVtable, free) == 2 * sizeof(void*));

inline void cpu_pause() noexcept {
#if defined(__x86_64__) || defined(_M_X64) || defined(__i386__) || defined(_M_IX86)
    _mm_pause();
#endif
}

inline void acquire_tlsf_spinlock(uint32_t* lock_word, void (*yield_fn)() noexcept) noexcept {
    std::atomic_ref<uint32_t> lock(*lock_word);
    for (;;) {
        for (int spin = 0; spin < 128; ++spin) {
            uint32_t expected = 0u;
            if (lock.load(std::memory_order_relaxed) == 0u &&
                lock.compare_exchange_weak(expected, kSpinlockLocked,
                                           std::memory_order_acquire, std::memory_order_relaxed)) {
                return;
            }
            cpu_pause();
        }
        if (yield_fn) yield_fn();
    }
}

inline void release_tlsf_spinlock(uint32_t* lock_word) noexcept {
    std::atomic_ref<uint32_t> lock(*lock_word);
    lock.exchange(0u, std::memory_order_seq_cst);
}

// The engine's getStats is an unlocked sequence of six loads. Copy the same verified 88 bytes
// while holding its spinlock so a reader cannot combine a new live count with an old byte total.
inline AllocatorStatsSnapshot snapshot_stats(void* self, const Offsets& off, void (*yield_fn)() noexcept) noexcept {
    auto* base = static_cast<uint8_t*>(self);
    auto* word = reinterpret_cast<uint32_t*>(base + off.tlsf_spinlock);
    AllocatorStatsSnapshot stats;
    acquire_tlsf_spinlock(word, yield_fn);
    std::memcpy(&stats, base + off.tlsf_stats_used, sizeof(stats));
    release_tlsf_spinlock(word);
    return stats;
}

struct ExtraPoolNode {
    void* base = nullptr;
    uint64_t size = 0;
    void* pool_handle = nullptr;
    ExtraPoolNode* next = nullptr;
};

// Portable per-instance state + lock-ordered multi-pool TLSF operations.
// Strict total lock order across the entire module: registry_mu -> slot.grow_mu -> [self + tlsf_spinlock].
struct InstanceSlot {
    // High 32 bits identify a publication, low 31 count callers. Closing prevents new pins
    // before teardown waits for existing alloc/free/HUD/stats callbacks, including their fast paths.
    static constexpr uint64_t closed = 1ULL << 31;
    static constexpr uint64_t generation = 1ULL << 32;
    std::atomic<uint64_t> lifetime{closed};
    std::atomic<void*> alloc_ptr{nullptr};

    void publish(void* alloc) noexcept {
        alloc_ptr.store(alloc, std::memory_order_release);
        const auto next = (lifetime.load(std::memory_order_relaxed) & ~(generation - 1)) + generation;
        lifetime.store(next, std::memory_order_release);
    }

    void close_and_drain(void (*yield_fn)() noexcept) noexcept {
        lifetime.fetch_or(closed, std::memory_order_acq_rel);
        while ((lifetime.load(std::memory_order_acquire) & (closed - 1)) != 0) {
            if (yield_fn) yield_fn();
            else cpu_pause();
        }
    }

    std::atomic<void*> store_ptr{nullptr};
    TlsfVtable orig_vt{};
    uintptr_t primary_base = 0;
    uint64_t primary_size = 0;
    std::atomic<StoreSide> side{StoreSide::Unknown};
    StoreKind kind = StoreKind::Solid;  // written before publish(), read only by pinned callers

    // Protected by grow_mu + [self + tlsf_spinlock]:
    //   - Writes prepend a pre-allocated ExtraPoolNode under BOTH grow_mu and [self + tlsf_spinlock]
    //     (node is allocated OUTSIDE the spinlock, never invalidates existing nodes -> zero UAF / zero alloc under spinlock).
    //   - Reads in dynamic_free_impl walk extra_pools_head under [self + tlsf_spinlock] only.
    std::mutex grow_mu;
    std::atomic<bool> growing{false};
    uint64_t next_step = kMinStepBytes;
    ExtraPoolNode* extra_pools_head = nullptr;
    size_t extra_pools_len = 0;

    // Lock-free telemetry & rate-limit state
    std::atomic<uint32_t> extra_pool_count{0};
    std::atomic<uint64_t> extra_pool_bytes{0};
    std::atomic<bool> logged_vanilla_exceeded{false};
    uint64_t last_exhausted_log_ms = 0;

    ~InstanceSlot() noexcept {
        ExtraPoolNode* cur = extra_pools_head;
        extra_pools_head = nullptr;
        extra_pools_len = 0;
        while (cur) {
            ExtraPoolNode* next = cur->next;
            delete cur;
            cur = next;
        }
    }
};

class SlotPin {
    InstanceSlot* slot_ = nullptr;

public:
    SlotPin() = default;
    SlotPin(const SlotPin&) = delete;
    SlotPin& operator=(const SlotPin&) = delete;
    ~SlotPin() {
        if (slot_) slot_->lifetime.fetch_sub(1, std::memory_order_release);
    }

    bool acquire(InstanceSlot& slot, void* self) noexcept {
        uint64_t state = slot.lifetime.load(std::memory_order_acquire);
        if (slot_ || !self || (state & InstanceSlot::closed) ||
            slot.alloc_ptr.load(std::memory_order_acquire) != self) return false;
        const uint64_t epoch = state >> 32;
        do {
            if ((state >> 32) != epoch || (state & InstanceSlot::closed)) return false;
        } while (!slot.lifetime.compare_exchange_weak(state, state + 1, std::memory_order_acquire,
                                                       std::memory_order_relaxed));
        slot_ = &slot;
        return true;
    }
};

struct ExpandOutcome {
    void* ptr = nullptr;
    bool expanded = false;
    uint64_t added_bytes = 0;
    uint32_t new_pool_count = 0;
    uint64_t new_capacity_bytes = 0;
    uint64_t os_avail_phys = 0;
    PoolDeny deny = PoolDeny::None;
    bool virtual_alloc_failed = false;
    bool tlsf_add_pool_failed = false;
};

struct DestroyOutcome {
    size_t released_pools = 0;
    uint64_t released_bytes = 0;
    uint64_t primary_bytes = 0;    // the heap's stock size
    uint64_t peak_used_bytes = 0;  // the most it ever held (the game's own AllocatorStats peak, its Fallback heap not in it)
    StoreSide side = StoreSide::Unknown;
    StoreKind kind = StoreKind::Solid;
};

// This thread is inside a grown heap's growth (it holds that slot's grow_mu). One flag for every kind and every Ops type
// (the Solid and Fog stores' and the water heap's are separate instantiations of dynamic_alloc_impl), so a call that
// nests into any grown heap while another one grows is answered without taking a second growth lock.
inline thread_local bool t_expanding = false;

// Portable core algorithm shared verbatim between production Windows runtime and Linux ASan/UBSan host tests.
template <typename Ops>
inline ExpandOutcome dynamic_alloc_impl(InstanceSlot& st, void* self, size_t size, size_t align,
                                        uint8_t flags, uint8_t tag, const Offsets& off,
                                        const Config& cfg, Ops& ops) noexcept {
    ExpandOutcome out{};
    const uint8_t safe_flags = static_cast<uint8_t>(flags | kFlagAllowNull);

    // Keen takes the fatal frozen path even when the caller sets AllowNull.
    auto* base = static_cast<uint8_t*>(self);
    std::atomic_ref<uint8_t> frozen(*(base + off.tlsf_is_frozen));
    if (frozen.load(std::memory_order_relaxed) != 0) {
        out.deny = PoolDeny::FrozenOrDestroying;
        return out;
    }
    if (size > kTlsfSinglePoolMax || align > kTlsfSinglePoolMax ||
        (align > 8 && !std::has_single_bit(align))) {
        // The exhaustion logger also takes grow_mu. Suppress it for nested failures.
        out.deny = t_expanding ? PoolDeny::FrozenOrDestroying : PoolDeny::RequestTooLarge;
        return out;
    }

    // Keep newcomers out of a newly attached pool until the growing thread has retried its request.
    if (!st.growing.load(std::memory_order_acquire)) {
        if (void* p = st.orig_vt.alloc(self, size, align, safe_flags, tag)) {
            out.ptr = p;
            return out;
        }
    }
    if (size == 0) return out;

    // OS/allocation callbacks can nest. Don't wait for a growth lock already owned by this thread,
    // or take a second allocator's growth lock while holding the first.
    if (t_expanding) {
        out.deny = PoolDeny::FrozenOrDestroying; // the outer callback owns grow_mu, including its log throttle
        return out;
    }
    std::lock_guard<std::mutex> grow_lock(st.grow_mu);
    const auto stopped = [&]() noexcept {
        return frozen.load(std::memory_order_relaxed) != 0 ||
               (st.lifetime.load(std::memory_order_acquire) & InstanceSlot::closed) != 0;
    };
    if (stopped()) {
        out.deny = PoolDeny::FrozenOrDestroying;
        return out;
    }
    struct GrowthScope {
        InstanceSlot& slot;
        explicit GrowthScope(InstanceSlot& s) : slot(s) {
            t_expanding = true;
            slot.growing.store(true, std::memory_order_release);
        }
        ~GrowthScope() {
            slot.growing.store(false, std::memory_order_release);
            t_expanding = false;
        }
    } scope(st);

    // Re-check allocation in case another thread expanded while we waited on grow_mu.
    if (void* p = st.orig_vt.alloc(self, size, align, safe_flags, tag)) {
        out.ptr = p;
        return out;
    }

    // Attempt up to 2 expansions in case a racing allocator thread consumes space between add_pool and retry.
    for (int attempt = 0; attempt < 2; ++attempt) {
        const OsMemBudget os = ops.query_os_budget();
        out.os_avail_phys = os.avail_phys;

        auto* cap_ptr = reinterpret_cast<uint64_t*>(base + off.abs_capacity());
        const uint64_t current_capacity = *cap_ptr;
        PoolPlan plan = plan_next_pool(size, align, current_capacity, st.next_step, os.safe_headroom, cfg.max_bytes);
        if (plan.pool_bytes == 0) {
            out.deny = plan.deny;
            return out;
        }

        // Pre-allocate list node OUTSIDE the TLSF spinlock (zero C++ heap alloc under spinlock, zero reallocation UAF!).
        auto* node = new (std::nothrow) ExtraPoolNode{nullptr, plan.pool_bytes, nullptr, nullptr};
        if (!node) {
            out.virtual_alloc_failed = true;
            return out;
        }

        // VirtualAlloc runs strictly OUTSIDE the TLSF spinlock.
        void* mem = ops.virtual_alloc(plan.pool_bytes);
        // A large speculative step can fail while the minimum viable mapping still succeeds.
        if (!mem && plan.pool_bytes > plan.minimum_bytes) {
            plan.pool_bytes = plan.minimum_bytes;
            mem = ops.virtual_alloc(plan.pool_bytes);
        }
        if (!mem) {
            delete node;
            out.virtual_alloc_failed = true;
            return out;
        }

        auto* spinlock_word = reinterpret_cast<uint32_t*>(base + off.tlsf_spinlock);
        acquire_tlsf_spinlock(spinlock_word, ops.yield_thread);

        // The OS calls can block while a world is being frozen or closed.
        if (stopped()) {
            release_tlsf_spinlock(spinlock_word);
            delete node;
            ops.virtual_free(mem);
            out.deny = PoolDeny::FrozenOrDestroying;
            return out;
        }
        void* control = *reinterpret_cast<void* const*>(base + off.tlsf_control);
        void* pool_handle = control ? ops.tlsf_add_pool(control, mem, plan.pool_bytes) : nullptr;
        if (!pool_handle) {
            release_tlsf_spinlock(spinlock_word);
            delete node;
            ops.virtual_free(mem);
            out.tlsf_add_pool_failed = true;
            return out;
        }

        auto* pool_count_ptr = reinterpret_cast<uint32_t*>(base + off.abs_pool_count());
        auto* peak_pools_ptr = reinterpret_cast<uint32_t*>(base + off.abs_peak_pools());
        auto* committed_ptr = reinterpret_cast<uint64_t*>(base + off.abs_committed());
        auto* peak_committed_ptr = reinterpret_cast<uint64_t*>(base + off.abs_peak_committed());

        const uint32_t new_pools = ++(*pool_count_ptr);
        if (new_pools > *peak_pools_ptr) *peak_pools_ptr = new_pools;
        const uint64_t new_committed = (*committed_ptr += plan.pool_bytes);
        if (new_committed > *peak_committed_ptr) *peak_committed_ptr = new_committed;
        const uint64_t new_capacity = (*cap_ptr += plan.pool_bytes);

        node->base = mem;
        node->size = plan.pool_bytes;
        node->pool_handle = pool_handle;
        node->next = st.extra_pools_head;
        st.extra_pools_head = node;
        ++st.extra_pools_len;
        st.next_step = plan.next_step_after;
        st.extra_pool_count.store(static_cast<uint32_t>(st.extra_pools_len), std::memory_order_release);
        st.extra_pool_bytes.fetch_add(plan.pool_bytes, std::memory_order_release);

        release_tlsf_spinlock(spinlock_word);

        out.expanded = true;
        out.added_bytes += plan.pool_bytes;
        out.new_pool_count = new_pools;
        out.new_capacity_bytes = new_capacity;

        if (stopped()) {
            out.deny = PoolDeny::FrozenOrDestroying;
            return out;
        }
        if (void* p = st.orig_vt.alloc(self, size, align, safe_flags, tag)) {
            out.ptr = p;
            return out;
        }
    }

    return out;
}

template <typename Ops>
inline void dynamic_free_impl(InstanceSlot& st, void* self, void* ptr, uint8_t tag,
                              const Offsets& off, Ops& ops) noexcept {
    if (!ptr) return;
    const uintptr_t addr = reinterpret_cast<uintptr_t>(ptr);
    if (addr >= st.primary_base && (addr - st.primary_base) < st.primary_size) {
        st.orig_vt.free(self, ptr, tag);
        return;
    }

    auto* base = static_cast<uint8_t*>(self);
    auto* spinlock_word = reinterpret_cast<uint32_t*>(base + off.tlsf_spinlock);
    acquire_tlsf_spinlock(spinlock_word, ops.yield_thread);

    // Wild-pointer safety guard (fail-closed): only call tlsf_free on pointers inside our own extraPools.
    uint64_t remaining = 0;
    for (const ExtraPoolNode* ep = st.extra_pools_head; ep != nullptr; ep = ep->next) {
        const uintptr_t pbase = reinterpret_cast<uintptr_t>(ep->base);
        if (addr >= pbase + kTlsfAllocOverhead && (addr - pbase) < ep->size) {
            remaining = ep->size - (addr - pbase);
            break;
        }
    }
    // Never forward a non-primary address to freeInternal: on the fixed heap that path aborts.
    if (remaining < kTlsfAllocOverhead || (addr & 7u) != 0) {
        release_tlsf_spinlock(spinlock_word);
        return;
    }

    // Exact tlsf_block_size(ptr) formula verified in C:0x4c2040 / S:0x24dc10: (*(uint64_t*)(ptr - 8)) & ~3ULL.
    uint64_t raw_header = 0;
    std::memcpy(&raw_header, reinterpret_cast<const uint8_t*>(addr - kTlsfAllocOverhead), sizeof(raw_header));
    const uint64_t blk_size = raw_header & ~3ULL;

    if ((raw_header & 1u) || blk_size < 24 || (blk_size & 7u) || blk_size > remaining - kTlsfAllocOverhead) {
        release_tlsf_spinlock(spinlock_word);
        return;
    }
    const uint8_t alloc_flags = *(base + off.tlsf_flags);
    if ((alloc_flags & kFlagDebugPoison) != 0 && blk_size >= sizeof(uint32_t)) {
        auto* dst = static_cast<uint32_t*>(ptr);
        const size_t words = static_cast<size_t>(blk_size / sizeof(uint32_t));
        for (size_t i = 0; i < words; ++i) dst[i] = kDebugPoisonWord;
    }

    void* control = *reinterpret_cast<void* const*>(base + off.tlsf_control);
    if (!control || !ops.tlsf_free(control, ptr)) {
        release_tlsf_spinlock(spinlock_word);
        return;
    }

    auto* live_count = reinterpret_cast<uint32_t*>(base + off.tlsf_stats_live_count);
    auto* used_bytes = reinterpret_cast<uint64_t*>(base + off.tlsf_stats_used);
    if (*live_count > 0) --(*live_count);
    *used_bytes = (*used_bytes >= blk_size) ? (*used_bytes - blk_size) : 0ULL;

    release_tlsf_spinlock(spinlock_word);
}

// Leave the closed dispatch installed until the engine has retired the TLSF control.
// The control's free lists still point into these slabs throughout the Before hook.
template <typename Ops>
inline DestroyOutcome dynamic_destroy_impl(InstanceSlot& st, void* self, const Offsets& off, Ops& ops) noexcept {
    DestroyOutcome out{};
    st.close_and_drain(ops.yield_thread);
    out.side = st.side.load(std::memory_order_acquire);
    out.kind = st.kind;
    out.primary_bytes = st.primary_size;

    ExtraPoolNode* to_free = nullptr;
    {
        std::lock_guard<std::mutex> grow_lock(st.grow_mu);
        auto* base = static_cast<uint8_t*>(self);
        auto* spinlock_word = reinterpret_cast<uint32_t*>(base + off.tlsf_spinlock);
        acquire_tlsf_spinlock(spinlock_word, ops.yield_thread);

        std::memcpy(&out.peak_used_bytes,
                    base + off.tlsf_stats_used + offsetof(AllocatorStatsSnapshot, peak_used_bytes), sizeof(uint64_t));
        to_free = st.extra_pools_head;
        st.extra_pools_head = nullptr;
        out.released_pools = st.extra_pools_len;
        st.extra_pools_len = 0;

        auto* pool_count_ptr = reinterpret_cast<uint32_t*>(base + off.abs_pool_count());
        auto* committed_ptr = reinterpret_cast<uint64_t*>(base + off.abs_committed());
        auto* capacity_ptr = reinterpret_cast<uint64_t*>(base + off.abs_capacity());

        for (const ExtraPoolNode* ep = to_free; ep != nullptr; ep = ep->next) {
            if (*pool_count_ptr > 1u) --(*pool_count_ptr);
            *committed_ptr = (*committed_ptr >= ep->size) ? (*committed_ptr - ep->size) : 0ULL;
            *capacity_ptr = (*capacity_ptr >= ep->size) ? (*capacity_ptr - ep->size) : 0ULL;
            out.released_bytes += ep->size;
        }
        st.extra_pool_count.store(0u, std::memory_order_release);
        st.extra_pool_bytes.store(0ULL, std::memory_order_release);

        release_tlsf_spinlock(spinlock_word);
    }

    while (to_free) {
        ExtraPoolNode* next = to_free->next;
        if (to_free->base) ops.virtual_free(to_free->base);
        delete to_free;
        to_free = next;
    }
    return out;
}

// TlsfAllocator::destroy returns the primary slice to its parent, leaving the embedded
// object alive until the caller destroys the VoxelStore. Only undo our own override.
inline void restore_after_destroy(void* self, void* dynamic_vtable, void* original_vtable) noexcept {
    if (!self || !original_vtable) return;
    std::atomic_ref<void*> vtable(*static_cast<void**>(self));
    if (vtable.load(std::memory_order_acquire) == dynamic_vtable)
        vtable.compare_exchange_strong(dynamic_vtable, original_vtable, std::memory_order_acq_rel);
}

}  // namespace kb::vstore_dyn

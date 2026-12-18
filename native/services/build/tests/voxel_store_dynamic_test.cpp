// SPDX-License-Identifier: MIT
// Host unit tests for dynamic uncapped Solid VoxelStore expansion (voxel_store_dynamic.h):
//   1. Pure policy & sizing math (doubling curve, 2*req floor, tight-RAM clamping, 4 GiB single-alloc guard,
//      voxelStoreMaxMiB ceiling, OS reserve across 4/8/16/32/128 GB profiles, truePhysical & HUD ratio,
//      mip-aware vanilla envelope predicate).
//   2. Synthetic multi-pool TLSF 3.1 allocator + 5-slot TlsfVtable + real spinlock protocol + concurrent
//      multi-threaded OOM stress + primary/extra free + debug poison + wild-pointer safety guard + is_frozen +
//      world-reload destroy leak check (0 leaked mappings, liveAllocCount == 0, usedBytes == 0).
#include "../voxel_store_dynamic.h"

#include <sys/mman.h>

#include <atomic>
#include <cassert>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <thread>
#include <unordered_map>
#include <vector>

using namespace kb::vstore_dyn;

namespace {

std::atomic<int> g_checks{0};

#define CHECK(cond)                                                                                   \
    do {                                                                                              \
        g_checks.fetch_add(1, std::memory_order_relaxed);                                             \
        if (!(cond)) {                                                                                \
            std::fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond);                      \
            std::exit(1);                                                                             \
        }                                                                                             \
    } while (0)

}  // namespace

#include "tlsf_mock.h"

namespace {
using namespace kb_tlsf_mock;

// =========================================================================
// Part 1: Pure Policy & Math Tests
// =========================================================================

void test_config_normalization() {
    const Config def = normalize_config(true, 0);
    CHECK(def.enabled);
    CHECK(def.max_bytes == 0);

    const Config off = normalize_config(false, 256);
    CHECK(!off.enabled);
    CHECK(off.max_bytes == 256ULL * kMiB);

    // Non-zero maxMiB below 38 clamps up to primary 38 MiB.
    const Config low = normalize_config(true, 10);
    CHECK(low.enabled);
    CHECK(low.max_bytes == 38ULL * kMiB);

    const Config exact38 = normalize_config(true, 38);
    CHECK(exact38.max_bytes == 38ULL * kMiB);

    const Config cap512 = normalize_config(true, 512);
    CHECK(cap512.max_bytes == 512ULL * kMiB);

    // 0.2.0-dev.33.17: the Fog store grows too, unless "fogStoreDynamic" is false or the expansion is off.
    CHECK(def.fog && cap512.fog);
    CHECK(!normalize_config(true, 0, false).fog && normalize_config(true, 0, false).enabled);
    CHECK(!off.fog && !normalize_config(false, 0, true).fog);
}

// The world state's two VoxelStores by their stock terraformingSize (S:0x7b5702 Solid 0x2600000, S:0x7b575d Fog 0x1400000).
void test_store_kinds() {
    CHECK(kVanillaSolidSize == 0x2600000ULL && kVanillaFogSize == 0x1400000ULL);
    StoreKind k = StoreKind::Fog;
    CHECK(store_kind_for(0x2600000ULL, k) && k == StoreKind::Solid);
    CHECK(store_kind_for(0x1400000ULL, k) && k == StoreKind::Fog);
    for (uint64_t other : {uint64_t{0}, uint64_t{0x1400001}, uint64_t{0x13FFFFF}, uint64_t{0x4000000}, 64 * kMiB, uint64_t{UINT64_MAX}}) {
        k = StoreKind::Solid;
        CHECK(!store_kind_for(other, k) && k == StoreKind::Solid);
    }
    CHECK(stock_size(StoreKind::Solid) == kVanillaSolidSize && stock_size(StoreKind::Fog) == kVanillaFogSize);
    CHECK(std::strcmp(store_kind_label(StoreKind::Solid), "Solid") == 0 && std::strcmp(store_kind_label(StoreKind::Fog), "Fog") == 0);
    // 0.2.0-dev.33.17: the water heap is a third kind, never a VoxelStore's (its stock size is sigdb's)
    CHECK(std::strcmp(store_kind_label(StoreKind::Water), "Water") == 0 && stock_size(StoreKind::Water) == 0);
    for (uint64_t size : {0xbe00000ULL, 0x2800000ULL}) {
        k = StoreKind::Solid;
        CHECK(!store_kind_for(size, k) && k == StoreKind::Solid);
    }
    // a hosted game's six stores (Solid and Fog both sides, the server's water heap, the host's water display heap),
    // twice over a world switch, fit with room to spare
    static_assert(kMaxTrackedInstances >= 2 * 6 + 4);
}

void test_os_budget_profiles() {
    // 4 GB Linux Docker VPS: 1.2 GiB free phys, 1.5 GiB commit -> reserve = 512 MiB,
    // effectiveAvail = min(1536 MiB, 1228+512 = 1740 MiB) = 1536 MiB -> safeHeadroom = 1024 MiB.
    {
        const auto b = compute_os_budget(4ULL << 30, 1228ULL << 20, 1536ULL << 20);
        CHECK(b.reserve == 512ULL << 20);
        CHECK(b.safe_headroom == 1024ULL << 20);
    }
    // 8 GB Windows PC (pagefile OFF): 2.5 GiB commit & phys free -> reserve = 1 GiB -> safeHeadroom = 1.5 GiB.
    {
        const auto b = compute_os_budget(8ULL << 30, 2560ULL << 20, 2560ULL << 20);
        CHECK(b.reserve == 1024ULL << 20);
        CHECK(b.safe_headroom == 1536ULL << 20);
    }
    // 16 GB Steam Deck (Proton 11): 6 GiB free -> reserve = 2 GiB -> safeHeadroom = 4.5 GiB (capped by commit if 6 GiB).
    {
        const auto b = compute_os_budget(16ULL << 30, 6ULL << 30, 6ULL << 30);
        CHECK(b.reserve == 2048ULL << 20);
        CHECK(b.safe_headroom == 4ULL << 30);
    }
    // 32 GB Gaming PC: 20 GiB free phys, 24 GiB commit -> reserve = 2 GiB (clamped from 4 GiB) -> safeHeadroom = 18.5 GiB.
    {
        const auto b = compute_os_budget(32ULL << 30, 20ULL << 30, 24ULL << 30);
        CHECK(b.reserve == 2048ULL << 20);
        CHECK(b.safe_headroom == (20ULL << 30) + (512ULL << 20) - (2048ULL << 20));
    }
    // 128 GB Dedicated Server: 96 GiB free -> reserve = 2 GiB -> safeHeadroom = 94.5 GiB (capped by commit).
    {
        const auto b = compute_os_budget(128ULL << 30, 96ULL << 30, 120ULL << 30);
        CHECK(b.reserve == 2048ULL << 20);
        CHECK(b.safe_headroom == (96ULL << 30) + (512ULL << 20) - (2048ULL << 20));
    }
    // Near-exhaustion: avail below reserve -> 0 headroom (never underflows).
    {
        const auto b = compute_os_budget(16ULL << 30, 256ULL << 20, 400ULL << 20);
        CHECK(b.reserve == 2048ULL << 20);
        CHECK(b.safe_headroom == 0);
    }
    // Zero total phys (GlobalMemoryStatusEx failed) -> 0 headroom.
    {
        const auto b = compute_os_budget(0, 10ULL << 30, 10ULL << 30);
        CHECK(b.safe_headroom == 0);
    }
}

void test_pool_sizing_curve_and_clamps() {
    const uint64_t plenty = 16ULL << 30;
    uint64_t cap = kVanillaSolidSize;
    uint64_t step = kMinStepBytes;

    // Doubling schedule: 32 -> 64 -> 128 -> 256 -> 256 MiB
    const uint64_t expected_steps[] = {32ULL * kMiB, 64ULL * kMiB, 128ULL * kMiB, 256ULL * kMiB, 256ULL * kMiB};
    for (uint64_t exp : expected_steps) {
        const auto p = plan_next_pool(4ULL * kMiB, 16, cap, step, plenty, 0);
        CHECK(p.deny == PoolDeny::None);
        CHECK(p.pool_bytes == exp);
        CHECK((p.pool_bytes % kGranularity) == 0);
        cap += p.pool_bytes;
        step = p.next_step_after;
    }

    // Large-request 2*req floor: e.g. 32 MiB HashMap keys grow -> roundUp64k(64 MiB + 16 + 64 KiB) = 64 MiB + 128 KiB.
    {
        const auto p = plan_next_pool(32ULL * kMiB, 16, kVanillaSolidSize, kMinStepBytes, plenty, 0);
        CHECK(p.deny == PoolDeny::None);
        CHECK(p.pool_bytes == (64ULL * kMiB) + 2ULL * kGranularity);
    }
    // Extreme-world 256 MiB request -> roundUp64k(512 MiB + 16 + 64 KiB) = 512 MiB + 128 KiB (< 4 GiB single-pool max).
    {
        const auto p = plan_next_pool(256ULL * kMiB, 16, 2ULL << 30, kMaxStepBytes, plenty, 0);
        CHECK(p.deny == PoolDeny::None);
        CHECK(p.pool_bytes == (512ULL * kMiB) + 2ULL * kGranularity);
    }

    // Tight-RAM clamping: desired step 128 MiB, OS headroom 48 MiB + 12345 B -> clamps to exact 48 MiB!
    {
        const auto p = plan_next_pool(4ULL * kMiB, 16, 102ULL * kMiB, 128ULL * kMiB, (48ULL * kMiB) + 12345ULL, 0);
        CHECK(p.deny == PoolDeny::None);
        CHECK(p.pool_bytes == 48ULL * kMiB);
    }
    // Tight-RAM below minPoolForReq (req 4 MiB, only 3 MiB left) -> OsHeadroomExhausted.
    {
        const auto p = plan_next_pool(4ULL * kMiB, 16, 102ULL * kMiB, 128ULL * kMiB, 3ULL * kMiB, 0);
        CHECK(p.pool_bytes == 0);
        CHECK(p.deny == PoolDeny::OsHeadroomExhausted);
    }

    // voxelStoreMaxMiB ceiling enforcement: cap = 100 MiB, current = 70 MiB -> clamps 64 MiB step down to 30 MiB.
    {
        const auto p = plan_next_pool(4ULL * kMiB, 16, 70ULL * kMiB, 64ULL * kMiB, plenty, 100ULL * kMiB);
        CHECK(p.deny == PoolDeny::None);
        CHECK(p.pool_bytes == 30ULL * kMiB);
    }
    // Cap reached (current == cap) -> CapReached.
    {
        const auto p = plan_next_pool(4ULL * kMiB, 16, 100ULL * kMiB, 64ULL * kMiB, plenty, 100ULL * kMiB);
        CHECK(p.pool_bytes == 0);
        CHECK(p.deny == PoolDeny::CapReached);
    }

    // A 32 MiB aligned table needs the next TLSF search class. A 32 MiB + 128 KiB
    // pool is large enough in raw bytes, but TLSF cannot select it even when empty.
    const auto too_small = plan_next_pool(32 * kMiB, 16, kVanillaSolidSize, kMinStepBytes,
                                          32 * kMiB + 2 * kGranularity, 0);
    CHECK(too_small.deny == PoolDeny::OsHeadroomExhausted);
    CHECK(plan_next_pool(32 * kMiB, 16, kVanillaSolidSize, kMinStepBytes,
                         33 * kMiB + kGranularity, 0).deny == PoolDeny::None);
    CHECK(plan_next_pool(256, 3 * kMiB, 0, kMinStepBytes, plenty, 0).pool_bytes == 0);
    CHECK(plan_next_pool(1024, 16, UINT64_MAX - 256, kMinStepBytes, plenty, 0).pool_bytes == 0);
    CHECK(plan_next_pool(kTlsfSinglePoolMax - kMiB, 16, 0, kMinStepBytes, plenty, 0).pool_bytes == 0);

    // > 4 GiB single-allocation guard -> RequestTooLarge (and overflow-safe).
    {
        const auto p1 = plan_next_pool(kTlsfSinglePoolMax, 16, kVanillaSolidSize, kMinStepBytes, 32ULL << 30, 0);
        CHECK(p1.pool_bytes == 0);
        CHECK(p1.deny == PoolDeny::RequestTooLarge);
        const auto p2 = plan_next_pool(UINT64_MAX, 16, kVanillaSolidSize, kMinStepBytes, 32ULL << 30, 0);
        CHECK(p2.pool_bytes == 0);
        CHECK(p2.deny == PoolDeny::RequestTooLarge);
        const auto p3 = plan_next_pool(0, 16, kVanillaSolidSize, kMinStepBytes, 32ULL << 30, 0);
        CHECK(p3.pool_bytes == 0);
        CHECK(p3.deny == PoolDeny::RequestTooLarge);
    }
}

void test_hud_ratio_and_vanilla_envelope() {
    // True physical adds liveAllocCount * 8 + 0x1988 + poolCount * 0x10.
    const uint64_t tp = compute_true_physical(30ULL * kMiB, 50000u, 2u);
    CHECK(tp == (30ULL * kMiB) + (50000ULL * 8ULL) + 0x1988ULL + 0x20ULL);

    // Plentiful RAM (18 GiB headroom): 200 MiB world displays ~1% (no sawtooth yellow/red alarm!).
    const float plenty_ratio = compute_hud_ratio(200ULL * kMiB, 262ULL * kMiB, 18ULL << 30, 0);
    CHECK(plenty_ratio > 0.005f && plenty_ratio < 0.02f);

    // Approaching OS headroom exhaustion: 240 MiB used, 262 MiB capacity, 0 headroom -> 0.916 (>= 0.90 yellow!).
    const float tight_ratio = compute_hud_ratio(240ULL * kMiB, 262ULL * kMiB, 0, 0);
    CHECK(tight_ratio >= 0.90f && tight_ratio < 1.0f);

    // Capped via voxelStoreMaxMiB (256 MiB): 240 MiB used with 18 GiB OS RAM -> 240/256 = 0.9375 (>= 0.90 yellow!).
    const float cap_ratio = compute_hud_ratio(240ULL * kMiB, 256ULL * kMiB, 18ULL << 30, 256ULL * kMiB);
    CHECK(std::fabs(cap_ratio - (240.0f / 256.0f)) < 1e-4f);

    // Over 100% clamps cleanly to 1.0f.
    CHECK(compute_hud_ratio(300ULL * kMiB, 256ULL * kMiB, 0, 256ULL * kMiB) == 1.0f);

    CHECK(compute_hud_ratio(0, 0, 0, 0) == 1.0f);
    CHECK(compute_hud_ratio(UINT64_MAX, UINT64_MAX - 1, 2, 0) == 1.0f);
    CHECK(compute_true_physical(UINT64_MAX - 1, UINT32_MAX, UINT32_MAX) == UINT64_MAX);

    // Mip-aware vanilla envelope checks:
    CHECK(!is_over_vanilla_envelope(1u, 20000u, 22ULL * kMiB, 0u));
    CHECK(!is_over_vanilla_envelope(1u, 24999u, 28ULL * kMiB, 500u));
    CHECK(!is_over_vanilla_envelope(1u, 29999u, (32ULL * kMiB) - 1ULL, 0u));
    // Trigger 1: pool_count > 1
    CHECK(is_over_vanilla_envelope(2u, 10000u, 10ULL * kMiB, 0u));
    // Trigger 2: chunks >= 30,000
    CHECK(is_over_vanilla_envelope(1u, 30000u, 20ULL * kMiB, 0u));
    // Trigger 3: true_physical >= 32 MiB
    CHECK(is_over_vanilla_envelope(1u, 10000u, 32ULL * kMiB, 0u));
    // Trigger 4: early pending-mip guard (pending_mips > 0 && chunks >= 25,000)
    CHECK(is_over_vanilla_envelope(1u, 25000u, 25ULL * kMiB, 1u));
}

// =========================================================================
// Part 2: Real Multi-Pool TLSF-Header Mock + Fake 5-Slot Vtable + Stress
// =========================================================================

std::atomic<int> g_wild_free_forwarded{0};
std::atomic<int> g_slot3_calls{0};
std::atomic<int> g_dtor_calls{0};

void* mock_dtor(void* self, uint32_t) {
    ++g_dtor_calls;
    return self;
}

void* mock_orig_alloc(void* self, size_t size, size_t align, uint8_t flags, uint8_t) {
    auto* a = static_cast<FakeTlsfAllocator*>(self);
    // Verify our wrapper ALWAYS sets AllowNull (bit 2).
    CHECK((flags & kFlagAllowNull) != 0);
    if (size == 0) return nullptr;
    acquire_tlsf_spinlock(&a->spinlock, &mock_yield);
    ++a->stats.total_alloc_calls;
    void* ptr = a->control->alloc(size, align);
    if (ptr) {
        CHECK(align == 0 || reinterpret_cast<uintptr_t>(ptr) % align == 0);
        uint64_t hdr = 0;
        std::memcpy(&hdr, static_cast<const uint8_t*>(ptr) - 8, sizeof(hdr));
        const uint64_t blk = hdr & ~3ULL;
        a->stats.used_bytes += blk;
        if (a->stats.used_bytes > a->stats.peak_used_bytes) a->stats.peak_used_bytes = a->stats.used_bytes;
        ++a->stats.live_alloc_count;
        if (a->stats.live_alloc_count > a->stats.peak_alloc_count) a->stats.peak_alloc_count = a->stats.live_alloc_count;
    }
    release_tlsf_spinlock(&a->spinlock);
    return ptr;
}

// Reproduces Keen's exact single-pool primary check trap from C:0x8c62f1..0x8c6307!
void mock_orig_free(void* self, void* ptr, uint8_t) {
    if (!ptr) return;
    auto* a = static_cast<FakeTlsfAllocator*>(self);
    const uintptr_t addr = reinterpret_cast<uintptr_t>(ptr);
    const uintptr_t pbase = reinterpret_cast<uintptr_t>(a->primary_ptr);
    if (!(addr >= pbase && (addr - pbase) < a->primary_size)) {
        // Keen would abort for every non-primary address on the fixed AllowNull allocator.
        ++g_wild_free_forwarded;
        return;
    }
    acquire_tlsf_spinlock(&a->spinlock, &mock_yield);
    uint64_t hdr = 0;
    std::memcpy(&hdr, static_cast<const uint8_t*>(ptr) - 8, sizeof(hdr));
    const uint64_t blk = hdr & ~3ULL;
    a->control->free(ptr);
    CHECK(a->stats.live_alloc_count > 0);
    --a->stats.live_alloc_count;
    CHECK(a->stats.used_bytes >= blk);
    a->stats.used_bytes -= blk;
    release_tlsf_spinlock(&a->spinlock);
}

void* mock_slot3(void*, void* out) {
    ++g_slot3_calls;
    if (out) *static_cast<uint8_t*>(out) = 0;
    return out;
}

void* mock_get_flags(void* self, void* out) {
    auto* a = static_cast<FakeTlsfAllocator*>(self);
    if (out) *static_cast<uint8_t*>(out) = a->flags;
    return out;
}

TlsfVtable g_mock_orig_vt{&mock_dtor, &mock_orig_alloc, &mock_orig_free, &mock_slot3, &mock_get_flags};

struct Harness {
    Offsets off = make_mock_offsets();
    Config cfg = normalize_config(true, 0);
    MockHostOps ops;
    MockTlsfControl ctrl;
    FakeTlsfAllocator alloc;
    InstanceSlot slot;
    TlsfVtable dyn_vt;
    void* primary_mem = nullptr;

    void init(uint64_t primary_bytes = kVanillaSolidSize, uint8_t alloc_flags = kFlagAllowNull,
              StoreKind kind = StoreKind::Solid) {
        CHECK(off.valid());
        primary_mem = ::mmap(nullptr, static_cast<size_t>(primary_bytes), PROT_READ | PROT_WRITE,
                             MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
        CHECK(primary_mem != MAP_FAILED);
        ctrl = MockTlsfControl{};
        CHECK(ctrl.add_pool(primary_mem, primary_bytes) != nullptr);

        alloc = FakeTlsfAllocator{};
        alloc.vtable = &g_mock_orig_vt;
        alloc.control = &ctrl;
        alloc.flags = alloc_flags;
        alloc.primary_ptr = primary_mem;
        alloc.primary_size = primary_bytes;
        alloc.stats.pool_count = 1;
        alloc.stats.peak_pool_count = 1;
        alloc.stats.committed_pool_bytes = primary_bytes;
        alloc.stats.peak_committed_bytes = primary_bytes;
        alloc.stats.total_capacity_bytes = primary_bytes;

        slot.orig_vt = g_mock_orig_vt;
        slot.primary_base = reinterpret_cast<uintptr_t>(primary_mem);
        slot.primary_size = primary_bytes;
        slot.side.store(StoreSide::Server, std::memory_order_relaxed);
        slot.kind = kind;
        slot.next_step = kMinStepBytes;
        CHECK(slot.extra_pools_head == nullptr);
        CHECK(slot.extra_pools_len == 0);
        slot.extra_pool_count.store(0);
        slot.extra_pool_bytes.store(0);
        slot.publish(&alloc);

        // Preserve slots 0, 3, 4 verbatim; override only 1 and 2 via wrapper call.
        dyn_vt = g_mock_orig_vt;
        alloc.parent_alloc = this;
        dyn_vt.alloc = [](void* self, size_t size, size_t align, uint8_t flags, uint8_t) {
            auto* harness = static_cast<Harness*>(static_cast<FakeTlsfAllocator*>(self)->parent_alloc);
            return harness->do_alloc(size, align, flags).ptr;
        };
        alloc.vtable = &dyn_vt;
    }

    ExpandOutcome do_alloc(size_t sz, size_t align = 16, uint8_t flags = 0) {
        SlotPin pin;
        if (!pin.acquire(slot, &alloc)) return {};
        return dynamic_alloc_impl(slot, &alloc, sz, align, flags, 0, off, cfg, ops);
    }

    void do_free(void* p) {
        SlotPin pin;
        if (pin.acquire(slot, &alloc)) dynamic_free_impl(slot, &alloc, p, 0, off, ops);
    }

    DestroyOutcome do_destroy() {
        const auto d = dynamic_destroy_impl(slot, &alloc, off, ops);
        CHECK(alloc.vtable == &dyn_vt);
        CHECK(alloc.stats.pool_count == 1);
        CHECK(alloc.stats.committed_pool_bytes == alloc.primary_size);
        CHECK(alloc.stats.total_capacity_bytes == alloc.primary_size);
        CHECK(ops.live_mappings.empty());
        CHECK(::munmap(primary_mem, static_cast<size_t>(alloc.primary_size)) == 0);
        primary_mem = nullptr;
        alloc.control = nullptr;
        restore_after_destroy(&alloc, &dyn_vt, &g_mock_orig_vt);
        CHECK(alloc.vtable == &g_mock_orig_vt);
        return d;
    }
};

void test_single_thread_expand_free_poison_and_reload() {
    Harness h;
    // Test 3 consecutive world reload cycles with zero leaked mappings!
    for (int cycle = 0; cycle < 3; ++cycle) {
        const uint8_t flags = (cycle == 1) ? static_cast<uint8_t>(kFlagAllowNull | kFlagDebugPoison) : kFlagAllowNull;
        h.init(kVanillaSolidSize, flags);

        // Verify untouched vtable slots 0, 3, 4 still forward verbatim.
        uint8_t slot3_out = 1, flags_out = 0;
        CHECK(h.dyn_vt.slot3(&h.alloc, &slot3_out) == &slot3_out && slot3_out == 0);
        CHECK(h.dyn_vt.get_flags(&h.alloc, &flags_out) == &flags_out && flags_out == flags);
        CHECK(h.dyn_vt.dtor(&h.alloc, 0) == &h.alloc);

        // Zero-size alloc must return nullptr without expanding.
        const auto z = h.do_alloc(0);
        CHECK(z.ptr == nullptr && !z.expanded);
        CHECK(h.alloc.stats.pool_count == 1);

        // Fill primary 38 MiB + expand into Pool #1 (+32 MiB) + Pool #2 (+64 MiB) -> 134 MiB total!
        std::vector<void*> ptrs;
        for (int i = 0; i < 45; ++i) {
            auto r = h.do_alloc(2ULL * kMiB);
            CHECK(r.ptr != nullptr);
            std::memset(r.ptr, static_cast<int>(0xA0 + (i & 0x0F)), 4096);
            ptrs.push_back(r.ptr);
        }
        CHECK(h.alloc.stats.pool_count == 3);  // 38 + 32 + 64 = 134 MiB!
        CHECK(h.alloc.stats.total_capacity_bytes == (38ULL + 32ULL + 64ULL) * kMiB);
        CHECK(h.alloc.stats.live_alloc_count == ptrs.size());
        CHECK(h.ops.live_mappings.size() == 2);

        // Verify wild-pointer guard does NOT call tlsf_free on an unrecognized stack address.
        const int before_wild = g_wild_free_forwarded.load();
        alignas(16) uint8_t stack_buf[64]{};
        h.do_free(stack_buf + 16);
        CHECK(g_wild_free_forwarded.load() == before_wild);
        CHECK(h.alloc.stats.live_alloc_count == ptrs.size());

        // Verify is_frozen blocks expansion cleanly with FrozenOrDestroying reason.
        h.alloc.is_frozen = 1;
        // Allocate something larger than remaining space in current pools:
        const auto calls = h.alloc.stats.total_alloc_calls;
        const auto frz = h.do_alloc(64ULL * kMiB);
        CHECK(h.alloc.stats.total_alloc_calls == calls); // engine aborts even with AllowNull when frozen
        CHECK(frz.ptr == nullptr && !frz.expanded);
        CHECK(frz.deny == PoolDeny::FrozenOrDestroying);
        h.alloc.is_frozen = 0;

        // Free all allocations across primary + extra pools; verify exact poison on cycle 1 and zero leaks.
        for (void* p : ptrs) {
            const bool in_extra = !(reinterpret_cast<uintptr_t>(p) >= h.slot.primary_base &&
                                    (reinterpret_cast<uintptr_t>(p) - h.slot.primary_base) < h.slot.primary_size);
            h.do_free(p);
            if (cycle == 1 && in_extra) {
                // First payload word of freed extra-pool block was debug-poisoned with 0x7f800bad (note: next/prev free
                // links overwrite offsets 0..15 during tlsf_free, so inspect offset +16!).
                uint32_t word = 0;
                std::memcpy(&word, static_cast<const uint8_t*>(p) + 16, sizeof(word));
                CHECK(word == kDebugPoisonWord);
            }
        }
        CHECK(h.alloc.stats.live_alloc_count == 0);
        CHECK(h.alloc.stats.used_bytes == 0);

        const auto d = h.do_destroy();
        CHECK(d.released_pools == 2);
        CHECK(d.released_bytes == (32ULL + 64ULL) * kMiB);
    }
    CHECK(h.ops.total_allocs.load() == 6);
    CHECK(h.ops.total_frees.load() == 6);
}

// 0.2.0-dev.33.17 (KR-TC92): the Fog store's 20 MiB primary grows through the same add-pool, frees only pointers of
// its own pools (membership-checked, never another store's), and releases every pool on destroy, across reloads.
void test_fog_store_grows_frees_and_releases() {
    Harness solid;
    solid.init(kVanillaSolidSize, kFlagAllowNull, StoreKind::Solid);
    std::vector<void*> solid_ptrs;
    for (int i = 0; i < 22; ++i) {  // 38 MiB primary (18) + a 32 MiB pool
        const auto r = solid.do_alloc(2ULL * kMiB);
        CHECK(r.ptr != nullptr);
        solid_ptrs.push_back(r.ptr);
    }
    CHECK(solid.alloc.stats.pool_count == 2);

    Harness fog;
    for (int cycle = 0; cycle < 3; ++cycle) {
        fog.init(kVanillaFogSize, kFlagAllowNull, StoreKind::Fog);
        CHECK(fog.alloc.stats.total_capacity_bytes == 20ULL * kMiB);
        // Shroud-lift-sized writes: small blocks first (the lab's 180k allocations average ~100 B), then 2 MiB ones.
        std::vector<void*> ptrs;
        for (int i = 0; i < 4096; ++i) {
            const auto r = fog.do_alloc(96);
            CHECK(r.ptr != nullptr && !r.expanded);
            ptrs.push_back(r.ptr);
        }
        int grew = 0;
        for (int i = 0; i < 20; ++i) {  // 20 MiB primary (9 more) + a 32 MiB pool (15): one growth
            const auto r = fog.do_alloc(2ULL * kMiB);
            CHECK(r.ptr != nullptr);
            if (r.expanded) {
                ++grew;
                CHECK(r.added_bytes == 32ULL * kMiB && r.new_pool_count == 2 && r.new_capacity_bytes == 52ULL * kMiB);
            }
            ptrs.push_back(r.ptr);
        }
        CHECK(grew == 1 && fog.alloc.stats.pool_count == 2);
        CHECK(fog.alloc.stats.total_capacity_bytes == (20ULL + 32ULL) * kMiB);
        CHECK(fog.slot.extra_pool_bytes.load() == 32ULL * kMiB && fog.ops.live_mappings.size() == 1);

        // A pointer of the Solid store's pools, freed through the Fog store, is not the Fog store's to free; and back.
        const int wild = g_wild_free_forwarded.load();
        const uint32_t fog_live = fog.alloc.stats.live_alloc_count, solid_live = solid.alloc.stats.live_alloc_count;
        fog.do_free(solid_ptrs.back());
        fog.do_free(solid_ptrs.front());
        solid.do_free(ptrs.back());
        solid.do_free(ptrs.front());
        CHECK(g_wild_free_forwarded.load() == wild);
        CHECK(fog.alloc.stats.live_alloc_count == fog_live && solid.alloc.stats.live_alloc_count == solid_live);

        for (void* p : ptrs) fog.do_free(p);
        CHECK(fog.alloc.stats.live_alloc_count == 0 && fog.alloc.stats.used_bytes == 0);
        const auto d = fog.do_destroy();
        CHECK(d.kind == StoreKind::Fog && d.side == StoreSide::Server);
        CHECK(d.released_pools == 1 && d.released_bytes == 32ULL * kMiB);
    }
    // The Solid store is untouched by the Fog store's three lives.
    CHECK(solid.alloc.stats.pool_count == 2 && solid.alloc.stats.live_alloc_count == solid_ptrs.size());
    for (void* p : solid_ptrs) solid.do_free(p);
    const auto d = solid.do_destroy();
    CHECK(d.kind == StoreKind::Solid && d.released_pools == 1);
}

void test_multithreaded_concurrent_oom_stress() {
    Harness h;
    h.init(kVanillaSolidSize, kFlagAllowNull);

    constexpr int kThreads = 8;
    constexpr int kAllocsPerThread = 24;  // 8 * ~20 live * ~384 KiB ~= 60+ MiB simultaneous -> guaranteed concurrent OOM!
    std::atomic<bool> start{false};
    std::atomic<int> phase1_done{0};
    std::vector<std::thread> workers;
    workers.reserve(kThreads);

    for (int t = 0; t < kThreads; ++t) {
        workers.emplace_back([&, t]() {
            while (!start.load(std::memory_order_acquire)) std::this_thread::yield();
            std::vector<void*> mine;
            mine.reserve(kAllocsPerThread);
            for (int i = 0; i < kAllocsPerThread; ++i) {
                const size_t sz = ((i % 3 == 0) ? 512ULL : 320ULL) << 10;
                auto r = h.do_alloc(sz, 16);
                CHECK(r.ptr != nullptr);
                // Touch first and last page of allocation to verify valid writable backing memory.
                auto* bytes = static_cast<uint8_t*>(r.ptr);
                bytes[0] = static_cast<uint8_t>(t);
                bytes[sz - 1] = static_cast<uint8_t>(i);
                mine.push_back(r.ptr);
                if (i % 5 == 4 && !mine.empty()) {
                    void* victim = mine.back();
                    mine.pop_back();
                    h.do_free(victim);
                }
            }
            // Hold all live allocations across all threads until every worker finishes phase 1 so peak > 38 MiB.
            phase1_done.fetch_add(1, std::memory_order_acq_rel);
            while (phase1_done.load(std::memory_order_acquire) < kThreads) std::this_thread::yield();
            for (void* p : mine) h.do_free(p);
        });
    }

    std::thread reader([&] {
        do {
            SlotPin pin;
            CHECK(pin.acquire(h.slot, &h.alloc));
            auto snap = snapshot_stats(&h.alloc, h.off, mock_yield);
            CHECK((snap.live_alloc_count == 0) == (snap.used_bytes == 0));
            CHECK(snap.used_bytes <= snap.total_capacity_bytes && snap.pool_count >= 1);
            std::this_thread::yield();
        } while (phase1_done.load(std::memory_order_acquire) < kThreads);
    });
    start.store(true, std::memory_order_release);
    for (auto& w : workers) w.join();
    reader.join();

    CHECK(h.alloc.stats.pool_count >= 2);
    CHECK(h.alloc.stats.live_alloc_count == 0);
    CHECK(h.alloc.stats.used_bytes == 0);

    const auto d = h.do_destroy();
    CHECK(d.released_pools >= 1);
    CHECK(h.ops.live_mappings.empty());
}

void test_pinned_teardown_and_nested_growth() {
    Harness h;
    h.init();
    for (auto member : {&Offsets::tlsf_spinlock, &Offsets::tlsf_control, &Offsets::tlsf_is_frozen,
                        &Offsets::tlsf_stats_used, &Offsets::vstore_alloc, &Offsets::tlsf_parent_alloc}) {
        auto bad = h.off;
        ++(bad.*member);
        CHECK(!bad.valid());
    }
    h.ops.on_query_data = &h;
    h.ops.on_query = [](void* data) {
        auto& harness = *static_cast<Harness*>(data);
        // Both the allocation retry and the invalid-request logging path take grow_mu.
        CHECK(harness.do_alloc(40 * kMiB).deny == PoolDeny::FrozenOrDestroying);
        CHECK(harness.do_alloc(1024, 24).deny == PoolDeny::FrozenOrDestroying);
    };
    auto r = h.do_alloc(40 * kMiB, 65536);
    CHECK(r.ptr && r.expanded);
    h.ops.fail_free = true;
    h.do_free(r.ptr);
    CHECK(h.alloc.stats.live_alloc_count == 1 && h.alloc.stats.used_bytes >= 40 * kMiB);
    h.ops.fail_free = false;
    std::thread teardown;
    {
        SlotPin in_flight;
        CHECK(in_flight.acquire(h.slot, &h.alloc));
        teardown = std::thread([&] { CHECK(h.do_destroy().released_pools == 1); });
        while (!(h.slot.lifetime.load(std::memory_order_acquire) & InstanceSlot::closed)) std::this_thread::yield();
        CHECK(!h.do_alloc(32).ptr);
        CHECK(h.ops.total_frees.load() == 0);
        dynamic_free_impl(h.slot, &h.alloc, r.ptr, 0, h.off, h.ops);
        CHECK(snapshot_stats(&h.alloc, h.off, mock_yield).live_alloc_count == 0);
    }
    teardown.join();
    CHECK(!h.do_alloc(32).ptr); // stale vtable dispatch after storage release
    h.do_free(r.ptr);
    CHECK(h.ops.total_frees.load() == 1);
    h.init();
    auto next = h.do_alloc(32);
    CHECK(next.ptr);
    h.do_free(next.ptr);
    CHECK(h.do_destroy().released_pools == 0);
}

void test_dispatch_stays_closed_during_slab_release() {
    Harness h;
    h.init();
    auto r = h.do_alloc(40 * kMiB);
    CHECK(r.ptr && r.expanded);
    h.do_free(r.ptr);
    h.ops.on_release_data = &h;
    h.ops.on_release = [](void* data) {
        auto& harness = *static_cast<Harness*>(data);
        // The original TLSF control still links the just-unmapped slab until destroyFixed.
        // A fresh virtual dispatch here must take the closed path, even after the last pin drained.
        auto* vt = static_cast<TlsfVtable*>(harness.alloc.vtable);
        CHECK(vt == &harness.dyn_vt);
        CHECK(!vt->alloc(&harness.alloc, 32, 16, kFlagAllowNull, 0));
    };
    CHECK(h.do_destroy().released_pools == 1);
}

void test_freeze_during_growth() {
    Harness h;
    h.init();
    h.ops.on_query_data = &h;
    h.ops.on_query = [](void* data) {
        auto& harness = *static_cast<Harness*>(data);
        std::atomic_ref<uint8_t>(harness.alloc.is_frozen).store(1);
    };
    auto r = h.do_alloc(40 * kMiB);
    CHECK(!r.ptr && !r.expanded && r.deny == PoolDeny::FrozenOrDestroying);
    CHECK(h.alloc.stats.total_alloc_calls == 2);
    CHECK(h.ops.live_mappings.empty());
    CHECK(h.do_destroy().released_pools == 0);

    // Once linked, the slab must remain owned until teardown, but the engine retry would abort.
    h.init();
    h.ops.on_query = nullptr;
    h.ops.freeze_after_attach = &h.alloc.is_frozen;
    r = h.do_alloc(40 * kMiB);
    CHECK(!r.ptr && r.expanded && r.deny == PoolDeny::FrozenOrDestroying);
    CHECK(h.alloc.stats.total_alloc_calls == 2);
    CHECK(h.do_destroy().released_pools == 1);
}

void test_close_with_growth_in_flight() {
    Harness h;
    h.init();
    struct Pending {
        InstanceSlot& slot;
        std::atomic<bool> entered{false};
    } pending{h.slot};
    h.ops.on_query_data = &pending;
    h.ops.on_query = [](void* data) {
        auto& p = *static_cast<Pending*>(data);
        p.entered.store(true, std::memory_order_release);
        while (!(p.slot.lifetime.load(std::memory_order_acquire) & InstanceSlot::closed)) std::this_thread::yield();
    };
    std::thread worker([&] {
        auto r = h.do_alloc(40 * kMiB);
        CHECK(!r.ptr && !r.expanded && r.deny == PoolDeny::FrozenOrDestroying);
    });
    while (!pending.entered.load(std::memory_order_acquire)) std::this_thread::yield();
    CHECK(h.do_destroy().released_pools == 0);
    worker.join();
    CHECK(h.ops.total_allocs.load() == h.ops.total_frees.load());
}

void test_chunk_rehash_and_mips_under_commit_pressure() {
    Harness h;
    h.init();
    h.ops.largest_mapping = 5 * kMiB;
    // The primary is almost full with the old table still live. Reproduce the 4x grow
    // of both tables, a slab and the updateMips swap and L5..L0 commits.
    std::vector<void*> live;
    for (size_t n : {36u << 20, 1u << 20, 32768u, 2u << 20, 2u << 20, 1u << 14,
                     2u << 20, 320u << 10, 32u, 2048u, 512u, 512u, 512u, 512u, 512u, 512u}) {
        auto r = h.do_alloc(n);
        CHECK(r.ptr != nullptr);
        std::memset(r.ptr, 0xA5, n);
        live.push_back(r.ptr);
    }
    CHECK(h.alloc.stats.pool_count > 1);
    CHECK(h.slot.extra_pools_head);
    auto* base = static_cast<uint8_t*>(h.slot.extra_pools_head->base);
    const auto before = h.alloc.stats.live_alloc_count;
    h.do_free(base);
    h.do_free(base + 9);
    h.do_free(base + h.slot.extra_pools_head->size - 8);
    CHECK(h.alloc.stats.live_alloc_count == before);
    CHECK(g_wild_free_forwarded.load() == 0);
    for (void* ptr : live) h.do_free(ptr);
    CHECK(h.alloc.stats.live_alloc_count == 0 && h.alloc.stats.used_bytes == 0);
    (void)h.do_destroy();
}

void test_cap_and_virtual_alloc_failure_cleanly_return_null() {
    Harness h;
    h.cfg = normalize_config(true, 70);  // cap at 70 MiB (38 primary + 32 extra)
    h.init(kVanillaSolidSize, kFlagAllowNull);

    std::vector<void*> ptrs;
    for (int i = 0; i < 32; ++i) {
        auto r = h.do_alloc(2ULL * kMiB);
        CHECK(r.ptr != nullptr);
        ptrs.push_back(r.ptr);
    }
    CHECK(h.alloc.stats.pool_count == 2);
    CHECK(h.alloc.stats.total_capacity_bytes == 70ULL * kMiB);

    // Next large alloc exceeds 70 MiB cap -> returns nullptr with PoolDeny::CapReached!
    const auto capped = h.do_alloc(10ULL * kMiB);
    CHECK(capped.ptr == nullptr && !capped.expanded);
    CHECK(capped.deny == PoolDeny::CapReached);

    for (void* p : ptrs) h.do_free(p);
    CHECK(h.alloc.stats.live_alloc_count == 0);
    CHECK(h.alloc.stats.used_bytes == 0);
    (void)h.do_destroy();

    // Also test VirtualAlloc failure returning nullptr cleanly with 0 leaks.
    h.cfg = normalize_config(true, 0);
    h.ops.fail_valloc = true;
    h.init(kVanillaSolidSize, kFlagAllowNull);
    const auto vf = h.do_alloc(40ULL * kMiB);
    CHECK(vf.ptr == nullptr && vf.virtual_alloc_failed);
    CHECK(h.alloc.stats.pool_count == 1);
    (void)h.do_destroy();

    // Also test tlsf_add_pool failure releasing VirtualAlloc mapping + node cleanly with 0 leaks.
    h.ops.fail_valloc = false;
    h.ops.fail_add_pool = true;
    h.init(kVanillaSolidSize, kFlagAllowNull);
    const auto apf = h.do_alloc(40ULL * kMiB);
    CHECK(apf.ptr == nullptr && apf.tlsf_add_pool_failed);
    CHECK(h.alloc.stats.pool_count == 1);
    CHECK(h.ops.live_mappings.empty());
    (void)h.do_destroy();
}

// Regression test for concurrent many-pool expansion + concurrent extra-pool frees (verifies intrusive
// ExtraPoolNode list has zero reallocation UAF / zero data race even across 10+ dynamic pools).
void test_concurrent_many_pool_growth_and_free_stress() {
    Harness h;
    // Clamp every expansion slab to 4 MiB via tight OS headroom (16 GiB total -> 2 GiB reserve; 2052 MiB avail -> 4 MiB headroom).
    h.ops.budget = compute_os_budget(16ULL << 30, 2052ULL << 20, 2052ULL << 20);
    // Start with a 4 MiB primary pool so 8 threads holding ~48 MiB force 11+ consecutive extra pools.
    h.init(4ULL * kMiB, kFlagAllowNull);

    constexpr int kThreads = 8;
    constexpr int kRounds = 24;
    std::atomic<bool> start{false};
    std::atomic<int> phase1_done{0};
    std::vector<std::thread> workers;
    workers.reserve(kThreads);

    for (int t = 0; t < kThreads; ++t) {
        workers.emplace_back([&, t]() {
            while (!start.load(std::memory_order_acquire)) std::this_thread::yield();
            std::vector<void*> held;
            held.reserve(kRounds);
            for (int i = 0; i < kRounds; ++i) {
                const size_t sz = 384ULL << 10;
                auto r = h.do_alloc(sz, 16);
                CHECK(r.ptr != nullptr);
                auto* bytes = static_cast<uint8_t*>(r.ptr);
                bytes[0] = static_cast<uint8_t>(t);
                bytes[sz - 1] = static_cast<uint8_t>(i);
                held.push_back(r.ptr);
                // Continuously free older extra-pool pointers concurrently while other threads add new pools.
                if (held.size() >= 3 && (i % 3 == 2)) {
                    void* victim = held.front();
                    held.erase(held.begin());
                    h.do_free(victim);
                }
            }
            phase1_done.fetch_add(1, std::memory_order_acq_rel);
            while (phase1_done.load(std::memory_order_acquire) < kThreads) std::this_thread::yield();
            for (void* p : held) h.do_free(p);
        });
    }

    start.store(true, std::memory_order_release);
    for (auto& w : workers) w.join();

    CHECK(h.alloc.stats.pool_count >= 10);
    CHECK(h.alloc.stats.live_alloc_count == 0);
    CHECK(h.alloc.stats.used_bytes == 0);

    const auto d = h.do_destroy();
    CHECK(d.released_pools >= 9);
    CHECK(h.ops.live_mappings.empty());
}

}  // namespace

int main() {
    test_config_normalization();
    test_store_kinds();
    test_os_budget_profiles();
    test_pool_sizing_curve_and_clamps();
    test_hud_ratio_and_vanilla_envelope();
    test_single_thread_expand_free_poison_and_reload();
    test_fog_store_grows_frees_and_releases();
    test_multithreaded_concurrent_oom_stress();
    test_cap_and_virtual_alloc_failure_cleanly_return_null();
    test_chunk_rehash_and_mips_under_commit_pressure();
    test_pinned_teardown_and_nested_growth();
    test_freeze_during_growth();
    test_close_with_growth_in_flight();
    test_dispatch_stays_closed_during_slab_release();
    test_concurrent_many_pool_growth_and_free_stress();
    std::printf("voxel_store_dynamic_test: PASS (%d checks)\n", g_checks.load(std::memory_order_relaxed));
    return 0;
}

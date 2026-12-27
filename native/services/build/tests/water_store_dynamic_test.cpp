// SPDX-License-Identifier: MIT
// Host tests of the water heap's growth (water_store_dynamic.h over the shared engine, voxel_store_dynamic.h):
//   1. Config (and "waterStoreMaxMiB" as written), the client display heap's full lines, the heap check, the meter
//      against the game's own fraction, the offset checks, free routing.
//   2. A flags-0 TlsfAllocator like "WaterData_Server" (no AllowNull) whose game alloc, on a full heap, serves a caller
//      without AllowNull from a Fallback heap and else takes its fatal path, and whose game free forwards every
//      non-primary pointer to the Fallback heap (S:0x599410 / S:0x59c8b0 on 27410843). Kiln must grow first, hand a call
//      it cannot grow for back to the game unchanged, never let a Kiln pool's pointer reach the Fallback free, and never
//      drop a Fallback pointer's free. Then a multi-threaded mix of growth, Fallback and frees (TSan run too), and a
//      call that nests into the water heap while another grown heap grows.
//   3. A player's water display heap ("WaterData_Client", 40 MiB, flags 0): its own policy (the same switch, no cap, the
//      plain kiln.log line only where growth could not help), the game's chunk calls (flags 8, no AllowNull) growing
//      instead of reaching the Fallback heap and the fatal path, the reserve handing back to the game, and a hosted
//      game's world and display heaps growing at once on many threads (TSan run too).
//   4. The optional vanilla-player cap ("waterStoreCapForVanilla", default false): peer classification, effective config
//      and meter ratio, pre-growth and post-growth vanilla join/leave lifecycles, and concurrent toggling under TSan.
#include <sys/mman.h>

#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <latch>
#include <mutex>
#include <random>
#include <thread>
#include <unordered_set>
#include <vector>

#include "../water_store_dynamic.h"

using namespace kb::vstore_dyn;
using namespace kb::wstore_dyn;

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

constexpr uint64_t kStock = 0xbe00000ULL;  // the game's 190 MiB (build/water.heap_size on all 11 pinned builds)
constexpr uint8_t kFlagNoFallback = 0x02u;
constexpr uint8_t kFlagChunk = 0x08u;           // the game's water chunk calls on a player's display heap (C:0x112f3f0)
constexpr uint64_t kDisplayStock = 0x2800000ULL;  // 40 MiB (build/water.display_size on all six pinned client builds)

// ---- Part 1: policy ----

void test_config() {
    WaterConfig c = normalize_water_config(true, 0, kStock);
    CHECK(c.enabled && c.max_bytes == 0);
    c = normalize_water_config(false, 0, kStock);
    CHECK(!c.enabled && c.max_bytes == 0);
    // a cap never shrinks the heap: below the stock size it is the stock size
    CHECK(normalize_water_config(true, 100, kStock).max_bytes == kStock);
    CHECK(normalize_water_config(true, 190, kStock).max_bytes == kStock);
    CHECK(normalize_water_config(true, 512, kStock).max_bytes == 512 * kMiB);
    CHECK(normalize_water_config(true, UINT64_MAX >> 20, kStock).max_bytes == 0);  // effectively uncapped
    CHECK(normalize_water_config(true, UINT64_MAX, kStock).max_bytes == 0);
    const Config e = engine_config(normalize_water_config(true, 1024, kStock));
    CHECK(e.enabled && e.max_bytes == 1024 * kMiB);
    // "waterStoreMaxMiB" as a JSON number: 0, a negative number, NaN, infinity and 1e12 up mean no cap; a fraction is
    // cut off; below the stock heap (or 190.9) is the stock heap, so no growth and the game's own meter
    CHECK(max_mib_from_json(0.0) == 0 && max_mib_from_json(-512.0) == 0 && max_mib_from_json(0.5) == 0);
    CHECK(max_mib_from_json(std::nan("")) == 0 && max_mib_from_json(INFINITY) == 0 && max_mib_from_json(-INFINITY) == 0);
    CHECK(max_mib_from_json(1e12) == 0 && max_mib_from_json(1e12 - 1) == 999999999999ULL);
    CHECK(max_mib_from_json(190.9) == 190 && max_mib_from_json(200.7) == 200 && max_mib_from_json(1) == 1);
    CHECK(normalize_water_config(true, max_mib_from_json(1), kStock).max_bytes == kStock);
    CHECK(normalize_water_config(true, max_mib_from_json(190.9), kStock).max_bytes == kStock);
    CHECK(normalize_water_config(true, max_mib_from_json(191.5), kStock).max_bytes == 191 * kMiB);
    CHECK(normalize_water_config(true, max_mib_from_json(-1), kStock).max_bytes == 0);
    CHECK(normalize_water_config(true, max_mib_from_json(1e12 - 1), kStock).max_bytes == 999999999999ULL * kMiB);
    // a cap at the stock size: the meter is the game's own (its trim at 0.9 as without Kiln)
    CHECK(std::fabs(water_meter_ratio(170 * kMiB, kStock, 10 * kMiB, 8192 * kMiB, kStock) -
                    game_water_ratio(170 * kMiB, kStock, 10 * kMiB)) < 1e-6);
}

// The game's own lines when a player's fixed 40 MiB water display heap is full (all six pinned client builds), with
// whatever the logger puts around them; anything else is not one.
void test_client_lines() {
    CHECK(client_water_full("[Client][Water] Failed to allocate new Client Chunk. Out of memory.") == ClientWaterFull::Chunk);
    CHECK(client_water_full("12:01:02 [error] [Client][Water] Failed to allocate new Client Chunk. Out of memory.\r") ==
          ClientWaterFull::Chunk);
    CHECK(client_water_full("[Client][Water] Declined Message. Message data allocator is full.") ==
          ClientWaterFull::Message);
    CHECK(client_water_full("[Client][Water] Declined Message. Message queue is full.") == ClientWaterFull::Queue);
    CHECK(client_water_full("12:01:02 [warning] [Client][Water] Declined Message. Message queue is full.\r") ==
          ClientWaterFull::Queue);
    CHECK(client_water_full("[Client][Water] Declined Message.") == ClientWaterFull::None);
    CHECK(client_water_full("[Client][Water] Reset SceneChunk [3,4]") == ClientWaterFull::None);
    CHECK(client_water_full("Cannot allocate WaterflowChunk(s). WaterDataAllocator out of memory!") ==
          ClientWaterFull::None);
    // the game's lines on a full display heap (the columns and map lines are AllowNull calls; the record line shares the
    // prefix); the same text on all six pinned client builds
    CHECK(client_water_full("[client][water] Cannot allocate WaterflowChunk columns. WaterDataAllocator out of memory!") ==
          ClientWaterFull::Chunk);
    CHECK(client_water_full("12:01:02 [warning] [client][water] Cannot allocate WaterflowChunk. WaterDataAllocator out of "
                            "memory!\r") == ClientWaterFull::Chunk);
    CHECK(client_water_full("[client][water] Cannot insert WaterflowChunk into Map. Map is out of memory at 2,048 entries") ==
          ClientWaterFull::Chunk);
    CHECK(client_water_full("Failed to add WaterFlow Entry to ReplicationData. WaterflowMap is out of memory!") ==
          ClientWaterFull::None);  // not the display heap
    CHECK(client_water_full("[client][water] Cannot insert") == ClientWaterFull::None);
    CHECK(client_water_full("") == ClientWaterFull::None);
    CHECK(client_water_full("[Client][Water] Failed to allocate") == ClientWaterFull::None);
}

void test_heap_check() {
    CHECK(kServerHeapName == "WaterData_Server" && kServerHeapName.size() == 16);
    CHECK(is_server_water_heap(kStock, kStock, "WaterData_Server"));
    CHECK(!is_server_water_heap(0x2800000, kStock, "WaterData_Server"));  // another size
    CHECK(!is_server_water_heap(kStock, kStock, "WaterData_Client"));     // the client's display heap
    CHECK(!is_server_water_heap(kStock, kStock, ""));                     // unreadable name
    CHECK(!is_server_water_heap(kStock, kStock, "WaterData_Server2"));
    CHECK(!is_server_water_heap(0, 0, "WaterData_Server"));               // no stock size resolved
}

void test_meter() {
    const uint64_t sub = 10 * kMiB;
    // Sammy's world (89.2% on the row): the game's own fraction
    const double game = game_water_ratio(170 * kMiB, 190 * kMiB, sub);
    CHECK(std::fabs(game - 160.0 / 180.0) < 1e-9);
    // Kiln's: the same use over the room the heap can still reach (capacity + OS headroom)
    const float kiln = water_meter_ratio(170 * kMiB, 190 * kMiB, sub, 8192 * kMiB, 0);
    CHECK(std::fabs(kiln - 160.0 / (190.0 + 8192.0 - 10.0)) < 1e-6);
    // a cap bounds the room: up to the cap, never below what the heap already holds
    CHECK(std::fabs(water_meter_ratio(170 * kMiB, 190 * kMiB, sub, 8192 * kMiB, 512 * kMiB) - 160.0 / 502.0) < 1e-6);
    CHECK(std::fabs(water_meter_ratio(170 * kMiB, 300 * kMiB, sub, 8192 * kMiB, 256 * kMiB) - 160.0 / 290.0) < 1e-6);
    // no headroom left: the game's own fraction over the grown capacity
    CHECK(std::fabs(water_meter_ratio(170 * kMiB, 190 * kMiB, sub, 0, 0) - game) < 1e-6);
    // ends: nothing used, used below the sub-heap, full, nothing reachable, overflowing sums
    CHECK(water_meter_ratio(0, 190 * kMiB, sub, 0, 0) == 0.0f);
    CHECK(water_meter_ratio(sub / 2, 190 * kMiB, sub, 0, 0) == 0.0f);
    CHECK(water_meter_ratio(190 * kMiB, 190 * kMiB, sub, 0, 0) == 1.0f);
    CHECK(water_meter_ratio(400 * kMiB, 190 * kMiB, sub, 0, 0) == 1.0f);
    CHECK(water_meter_ratio(5, 10, 10, 0, 0) == 1.0f);
    CHECK(water_meter_ratio(5, 0, 0, 0, 0) == 1.0f);
    CHECK(water_meter_ratio(UINT64_MAX, UINT64_MAX, 0, UINT64_MAX, 0) == 1.0f);
    CHECK(game_water_ratio(5, 10, 10) == 1.0);
    // the game trims above 0.9: Sammy's 89% world stays well under it with growth on
    CHECK(kiln < 0.05f && game < 0.9);
}

void test_offsets() {
    Offsets o = make_mock_offsets();
    CHECK(o.valid() && o.tlsf_valid());
    // a water heap's offsets: the TlsfAllocator part only (no VoxelStore fields)
    Offsets w{};
    w.tlsf_heap = o.tlsf_heap;
    w.tlsf_parent_alloc = o.tlsf_parent_alloc;
    w.tlsf_spinlock = o.tlsf_spinlock;
    w.tlsf_primary_ptr = o.tlsf_primary_ptr;
    w.tlsf_primary_size = o.tlsf_primary_size;
    w.tlsf_control = o.tlsf_control;
    w.tlsf_stats_live_count = o.tlsf_stats_live_count;
    w.tlsf_stats_used = o.tlsf_stats_used;
    w.tlsf_is_frozen = o.tlsf_is_frozen;
    w.tlsf_flags = o.tlsf_flags;
    w.heap_name_ptr = o.heap_name_ptr;
    w.heap_name_len = o.heap_name_len;
    w.heap_pool_count = o.heap_pool_count;
    w.heap_peak_pools = o.heap_peak_pools;
    w.heap_committed = o.heap_committed;
    w.heap_peak_committed = o.heap_peak_committed;
    w.heap_capacity = o.heap_capacity;
    CHECK(w.tlsf_valid() && !w.valid());
    Offsets bad = w;
    bad.heap_capacity += 8;
    CHECK(!bad.tlsf_valid());
    bad = w;
    bad.tlsf_spinlock += 4;
    CHECK(!bad.tlsf_valid());
    bad = w;
    bad.tlsf_is_frozen = -1;
    CHECK(!bad.tlsf_valid());

    WaterOffsets wo{};
    CHECK(!wo.valid());
    wo.heap_alloc = 8;
    wo.heap_size = static_cast<int64_t>(kStock);
    wo.sim_heap = 0x10;
    wo.sim_subheap = 0xd308;
    CHECK(wo.valid());  // the trim radius (lab only) may stay unresolved
    WaterOffsets b = wo;
    b.heap_alloc = 4;
    CHECK(!b.valid());
    b = wo;
    b.heap_size = 0;
    CHECK(!b.valid());
    b = wo;
    b.sim_subheap = 0x8;
    CHECK(!b.valid());
}

void test_route_free() {
    alignas(16) static uint8_t a[4096], b[4096];
    ExtraPoolNode pb{b, sizeof b, b, nullptr};
    ExtraPoolNode pa{a, sizeof a, a, &pb};
    const uintptr_t prim = 0x10000000, prim_size = 0x1000;
    CHECK(route_free(prim, prim, prim_size, &pa) == FreeRoute::Primary);
    CHECK(route_free(prim + prim_size - 1, prim, prim_size, &pa) == FreeRoute::Primary);
    CHECK(route_free(prim + prim_size, prim, prim_size, nullptr) == FreeRoute::Game);
    CHECK(route_free(reinterpret_cast<uintptr_t>(a) + 8, prim, prim_size, &pa) == FreeRoute::KilnPool);
    CHECK(route_free(reinterpret_cast<uintptr_t>(b) + 64, prim, prim_size, &pa) == FreeRoute::KilnPool);
    CHECK(route_free(reinterpret_cast<uintptr_t>(b) + sizeof b - 1, prim, prim_size, &pa) == FreeRoute::KilnPool);
    // a pool's first 8 bytes hold no payload (the engine's membership rule); past its end is not the pool
    CHECK(route_free(reinterpret_cast<uintptr_t>(a), prim, prim_size, &pa) == FreeRoute::Game);
    const uintptr_t past_b = reinterpret_cast<uintptr_t>(b) + sizeof b, a0 = reinterpret_cast<uintptr_t>(a);
    if (!(past_b >= a0 + 8 && past_b - a0 < sizeof a))  // unless the arrays happen to sit back to back
        CHECK(route_free(past_b, prim, prim_size, &pa) == FreeRoute::Game);
    CHECK(route_free(0x20000000, prim, prim_size, &pa) == FreeRoute::Game);
}

// ---- Part 2: the flags-0 heap ----

// The game's Fallback heap: a bump arena whose free must only ever see its own pointers.
struct FallbackHeap {
    std::mutex mu;
    uint8_t* base = nullptr;
    uint64_t size = 0, top = 0;
    std::unordered_set<void*> live;
    std::atomic<int> allocs{0}, frees{0}, foreign_frees{0};

    void init(uint64_t bytes) {
        base = static_cast<uint8_t*>(
            ::mmap(nullptr, bytes, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE, -1, 0));
        CHECK(base != MAP_FAILED);
        size = bytes;
    }
    void release() {
        if (base) CHECK(::munmap(base, size) == 0);
        base = nullptr;
    }
    void* alloc(size_t n) {
        std::lock_guard<std::mutex> l(mu);
        const uint64_t need = (n + 15) & ~15ULL;
        if (!base || top + need > size) return nullptr;
        void* p = base + top;
        top += need;
        live.insert(p);
        ++allocs;
        return p;
    }
    void free(void* p) {
        std::lock_guard<std::mutex> l(mu);
        if (live.erase(p)) ++frees;
        else ++foreign_frees;  // a pointer the Fallback heap never gave: the game would corrupt or crash here
    }
};

struct WaterHarness;

// The game's TlsfAllocator alloc (allocInternal): the TLSF; on failure null for AllowNull or NoFallback (the call's or
// the allocator's), else its Fallback heap, else its fatal out-of-memory error. A frozen heap is fatal at once.
void* water_game_alloc(void* self, size_t size, size_t align, uint8_t flags, uint8_t tag);
void water_game_free(void* self, void* ptr, uint8_t tag);
void* water_game_dtor(void* self, uint32_t) { return self; }
void* water_game_slot3(void*, void* out) { return out; }
void* water_game_flags(void*, void* out) { return out; }
TlsfVtable g_water_game_vt{&water_game_dtor, &water_game_alloc, &water_game_free, &water_game_slot3, &water_game_flags};

// The engine's Ops plus water_alloc_impl's line before the game answers.
struct WaterTestOps : MockHostOps {
    std::atomic<int> cannot_grow_calls{0}, tlsf_frees{0};
    std::atomic<int> last_deny{-1};
    std::atomic<int> answered_with_lock_free{0};
    bool tlsf_free(void* control, void* ptr) noexcept {
        ++tlsf_frees;
        return MockHostOps::tlsf_free(control, ptr);
    }
    void cannot_grow(InstanceSlot& st, const ExpandOutcome& r, size_t) noexcept {
        ++cannot_grow_calls;
        last_deny.store(static_cast<int>(r.deny));
        // called with no lock held: the slot's growth lock is free unless another thread grows right now
        if (st.grow_mu.try_lock()) {
            st.grow_mu.unlock();
            ++answered_with_lock_free;
        }
    }
};

struct WaterHarness {
    Offsets off = make_mock_offsets();
    Config cfg = engine_config(normalize_water_config(true, 0, 0));
    WaterTestOps ops;
    MockTlsfControl ctrl;
    FakeTlsfAllocator alloc;
    InstanceSlot slot;
    FallbackHeap fallback;
    std::atomic<int> fatal{0};
    std::atomic<int> game_allocs{0};
    void* primary_mem = nullptr;

    void init(uint64_t primary_bytes, uint64_t fallback_bytes) {
        primary_mem = ::mmap(nullptr, primary_bytes, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
        CHECK(primary_mem != MAP_FAILED);
        CHECK(ctrl.add_pool(primary_mem, primary_bytes) != nullptr);
        alloc = FakeTlsfAllocator{};
        alloc.vtable = &g_water_game_vt;
        alloc.control = &ctrl;
        alloc.flags = 0;  // "WaterData_Server": no AllowNull
        alloc.primary_ptr = primary_mem;
        alloc.primary_size = primary_bytes;
        alloc.stats.pool_count = alloc.stats.peak_pool_count = 1;
        alloc.stats.committed_pool_bytes = alloc.stats.peak_committed_bytes = primary_bytes;
        alloc.stats.total_capacity_bytes = primary_bytes;
        alloc.parent_alloc = this;
        slot.orig_vt = g_water_game_vt;
        slot.primary_base = reinterpret_cast<uintptr_t>(primary_mem);
        slot.primary_size = primary_bytes;
        slot.side.store(StoreSide::Server);
        slot.kind = StoreKind::Water;
        slot.next_step = kMinStepBytes;
        slot.publish(&alloc);
        if (fallback_bytes) fallback.init(fallback_bytes);
    }

    WaterAllocOutcome do_alloc(size_t size, uint8_t flags = 0, size_t align = 16) {
        SlotPin pin;
        CHECK(pin.acquire(slot, &alloc));
        return water_alloc_impl(slot, &alloc, size, align, flags, 0, off, cfg, ops);
    }
    FreeRoute do_free(void* p) {
        SlotPin pin;
        CHECK(pin.acquire(slot, &alloc));
        return water_free_impl(slot, &alloc, p, 0, off, ops);
    }
    DestroyOutcome destroy() {
        const DestroyOutcome d = dynamic_destroy_impl(slot, &alloc, off, ops);
        CHECK(d.kind == StoreKind::Water);
        CHECK(alloc.stats.pool_count == 1 && alloc.stats.total_capacity_bytes == alloc.primary_size);
        CHECK(ops.live_mappings.empty());
        CHECK(::munmap(primary_mem, alloc.primary_size) == 0);
        fallback.release();
        return d;
    }
    bool in_kiln_pool(void* p) {
        const uintptr_t a = reinterpret_cast<uintptr_t>(p);
        for (const ExtraPoolNode* ep = slot.extra_pools_head; ep; ep = ep->next) {
            const uintptr_t b = reinterpret_cast<uintptr_t>(ep->base);
            if (a >= b && a - b < ep->size) return true;
        }
        return false;
    }
    bool in_primary(void* p) const {
        const uintptr_t a = reinterpret_cast<uintptr_t>(p), b = reinterpret_cast<uintptr_t>(primary_mem);
        return a >= b && a - b < alloc.primary_size;
    }
};

void* water_game_alloc(void* self, size_t size, size_t align, uint8_t flags, uint8_t) {
    auto* a = static_cast<FakeTlsfAllocator*>(self);
    auto* h = static_cast<WaterHarness*>(a->parent_alloc);
    ++h->game_allocs;
    if (std::atomic_ref<uint8_t>(a->is_frozen).load() != 0) {
        ++h->fatal;
        return nullptr;
    }
    if (size == 0) return nullptr;
    acquire_tlsf_spinlock(&a->spinlock, &mock_yield);
    ++a->stats.total_alloc_calls;
    void* ptr = a->control->alloc(size, align);
    if (ptr) {
        uint64_t hdr = 0;
        std::memcpy(&hdr, static_cast<const uint8_t*>(ptr) - 8, sizeof(hdr));
        a->stats.used_bytes += hdr & ~3ULL;
        a->stats.peak_used_bytes = std::max(a->stats.peak_used_bytes, a->stats.used_bytes);  // the game's own peak
        ++a->stats.live_alloc_count;
    }
    release_tlsf_spinlock(&a->spinlock);
    if (ptr) return ptr;
    if ((flags & kFlagAllowNull) || (a->flags & kFlagAllowNull) || (flags & kFlagNoFallback) ||
        (a->flags & kFlagNoFallback))
        return nullptr;
    if (void* f = h->fallback.alloc(size)) return f;
    ++h->fatal;  // the game logs out of memory and breaks (int3)
    return nullptr;
}

// The game's free (freeInternal): the primary's own; any other pointer goes to the Fallback heap (fatal for an
// AllowNull/NoFallback allocator). It cannot free a Kiln pool's block: that is Kiln's job.
void water_game_free(void* self, void* ptr, uint8_t) {
    if (!ptr) return;
    auto* a = static_cast<FakeTlsfAllocator*>(self);
    auto* h = static_cast<WaterHarness*>(a->parent_alloc);
    const uintptr_t addr = reinterpret_cast<uintptr_t>(ptr), base = reinterpret_cast<uintptr_t>(a->primary_ptr);
    if (addr >= base && addr - base < a->primary_size) {
        acquire_tlsf_spinlock(&a->spinlock, &mock_yield);
        uint64_t hdr = 0;
        std::memcpy(&hdr, static_cast<const uint8_t*>(ptr) - 8, sizeof(hdr));
        a->control->free(ptr);
        CHECK(a->stats.live_alloc_count > 0 && a->stats.used_bytes >= (hdr & ~3ULL));
        --a->stats.live_alloc_count;
        a->stats.used_bytes -= hdr & ~3ULL;
        release_tlsf_spinlock(&a->spinlock);
        return;
    }
    if (a->flags & (kFlagAllowNull | kFlagNoFallback)) {
        ++h->fatal;
        return;
    }
    h->fallback.free(ptr);
}

// A full heap grows: nothing goes to the Fallback heap or the fatal path while Kiln can add a pool, and every free
// takes its own route.
void test_grows_before_the_game_answers() {
    WaterHarness h;
    h.init(1 * kMiB, 4 * kMiB);
    std::vector<void*> ptrs;
    for (int i = 0; i < 96; ++i) {  // 96 x 64 KiB = 6 MiB through a 1 MiB heap
        const WaterAllocOutcome r = h.do_alloc(64 << 10);
        CHECK(r.ptr && !r.game_answered);
        CHECK(h.in_primary(r.ptr) || h.in_kiln_pool(r.ptr));
        ptrs.push_back(r.ptr);
    }
    CHECK(h.slot.extra_pools_len >= 1 && h.alloc.stats.pool_count == 1 + h.slot.extra_pools_len);
    CHECK(h.alloc.stats.total_capacity_bytes == 1 * kMiB + h.slot.extra_pool_bytes.load());
    CHECK(h.fallback.allocs == 0 && h.fatal == 0 && h.ops.cannot_grow_calls == 0);
    int primary = 0, pool = 0;
    for (void* p : ptrs) {
        const FreeRoute route = h.do_free(p);
        CHECK(route != FreeRoute::Game);
        (route == FreeRoute::Primary ? primary : pool)++;
    }
    CHECK(primary > 0 && pool > 0 && h.ops.tlsf_frees == pool);
    CHECK(h.alloc.stats.used_bytes == 0 && h.alloc.stats.live_alloc_count == 0);
    CHECK(h.fallback.frees == 0 && h.fallback.foreign_frees == 0 && h.fatal == 0);
    h.destroy();
}

// Kiln cannot grow (no OS headroom): the game answers exactly as without Kiln, after the line; the Fallback block's
// free goes back to the game; an AllowNull caller gets null; with the Fallback heap spent too, the game's fatal path.
void test_cannot_grow_hands_back_to_the_game() {
    WaterHarness h;
    h.init(1 * kMiB, 256 << 10);
    h.ops.budget = compute_os_budget(4ULL << 30, 0, 0);  // nothing to spare
    CHECK(h.ops.budget.safe_headroom == 0);
    std::vector<void*> heap_ptrs;
    for (;;) {
        const WaterAllocOutcome r = h.do_alloc(64 << 10, kFlagAllowNull);
        if (!r.ptr) {
            CHECK(r.game_answered && r.engine.deny == PoolDeny::OsHeadroomExhausted);
            break;
        }
        CHECK(h.in_primary(r.ptr));
        heap_ptrs.push_back(r.ptr);
    }
    CHECK(h.ops.cannot_grow_calls == 1 && h.ops.answered_with_lock_free == 1);
    CHECK(h.fallback.allocs == 0 && h.fatal == 0 && h.slot.extra_pools_len == 0);

    // a caller without AllowNull: the game's Fallback heap serves it
    const WaterAllocOutcome f = h.do_alloc(64 << 10, 0);
    CHECK(f.ptr && f.game_answered && !h.in_primary(f.ptr) && !h.in_kiln_pool(f.ptr));
    CHECK(h.fallback.allocs == 1 && h.ops.cannot_grow_calls == 2);
    // NoFallback: null, as the game
    CHECK(!h.do_alloc(64 << 10, kFlagNoFallback).ptr && h.fallback.allocs == 1);
    // its free is the game's (forwarded to the Fallback heap), never dropped, never tlsf_free
    const int tlsf_before = h.ops.tlsf_frees;
    CHECK(h.do_free(f.ptr) == FreeRoute::Game);
    CHECK(h.fallback.frees == 1 && h.fallback.foreign_frees == 0 && h.ops.tlsf_frees == tlsf_before);

    // the Fallback heap spent: the game's fatal path (what a full heap without Kiln does)
    std::vector<void*> fb;
    for (int i = 0; i < 8; ++i) {
        const WaterAllocOutcome r = h.do_alloc(64 << 10, 0);
        if (r.ptr) fb.push_back(r.ptr);
    }
    // 256 KiB of Fallback heap, 64 KiB of it already taken by the first block (a bump arena: frees do not return room)
    CHECK(fb.size() == 3 && h.fatal == 5);
    for (void* p : fb) CHECK(h.do_free(p) == FreeRoute::Game);
    for (void* p : heap_ptrs) CHECK(h.do_free(p) == FreeRoute::Primary);
    CHECK(h.fallback.foreign_frees == 0 && h.alloc.stats.used_bytes == 0 && h.alloc.stats.live_alloc_count == 0);
    h.destroy();
}

// A cap: growth up to it, then the game's answer; a cap below the stock heap is the stock heap.
void test_cap_then_fallback() {
    WaterHarness h;
    h.init(1 * kMiB, 8 * kMiB);
    h.cfg = engine_config(normalize_water_config(true, 40, 1 * kMiB));  // 40 MiB: one 32 MiB pool and change
    std::vector<void*> ptrs;
    int fallback = 0;
    for (int i = 0; i < 700; ++i) {  // 700 x 64 KiB = 43.75 MiB
        const WaterAllocOutcome r = h.do_alloc(64 << 10);
        CHECK(r.ptr);
        if (r.game_answered) {
            ++fallback;
            CHECK(r.engine.deny == PoolDeny::CapReached && !h.in_kiln_pool(r.ptr) && !h.in_primary(r.ptr));
        }
        ptrs.push_back(r.ptr);
    }
    CHECK(h.alloc.stats.total_capacity_bytes <= 40 * kMiB && h.slot.extra_pools_len >= 1);
    CHECK(fallback > 0 && h.fallback.allocs == fallback && h.fatal == 0);
    for (void* p : ptrs) h.do_free(p);
    CHECK(h.fallback.frees == fallback && h.fallback.foreign_frees == 0);
    CHECK(h.alloc.stats.used_bytes == 0 && h.alloc.stats.live_alloc_count == 0);
    h.destroy();
}

// A frozen heap: Kiln does not grow it and the game takes its own (fatal) path, as without Kiln.
void test_frozen_goes_to_the_game() {
    WaterHarness h;
    h.init(1 * kMiB, 1 * kMiB);
    void* p = h.do_alloc(4096).ptr;
    CHECK(p && h.in_primary(p));
    std::atomic_ref<uint8_t>(h.alloc.is_frozen).store(1);
    const WaterAllocOutcome r = h.do_alloc(4096);
    CHECK(!r.ptr && r.game_answered && r.engine.deny == PoolDeny::FrozenOrDestroying && h.fatal == 1);
    CHECK(h.slot.extra_pools_len == 0);
    std::atomic_ref<uint8_t>(h.alloc.is_frozen).store(0);
    CHECK(h.do_free(p) == FreeRoute::Primary);
    h.destroy();
}

// A world closes with blocks still in Kiln's pools and the Fallback heap: the pools go, nothing reaches the game's
// free that is not its own.
void test_close_with_live_blocks() {
    WaterHarness h;
    h.init(1 * kMiB, 1 * kMiB);
    for (int i = 0; i < 40; ++i) CHECK(h.do_alloc(64 << 10).ptr);
    CHECK(h.slot.extra_pools_len >= 1);
    h.destroy();
    CHECK(h.fallback.foreign_frees == 0 && h.fatal == 0);
}

// Threads alloc and free at once while the heap grows to its cap and then spills into the Fallback heap. All threads
// start together and hold their live blocks until all finish the loop, so the 8 MiB heap fills even if a busy machine
// serializes them.
void test_concurrent_growth_fallback_and_frees() {
    WaterHarness h;
    h.init(2 * kMiB, 1ULL << 30);  // the Fallback arena is never written: address room only
    h.cfg = engine_config(normalize_water_config(true, 8, 2 * kMiB));  // one 6 MiB pool, then the game's Fallback
    constexpr int kThreads = 6;
    std::atomic<int> null_allownull{0};
    std::latch ready{kThreads}, all_full{kThreads};
    std::vector<std::thread> ts;
    for (int t = 0; t < kThreads; ++t) {
        ts.emplace_back([&, t] {
            std::mt19937 rng(1234u + static_cast<unsigned>(t));
            std::vector<void*> mine;
            ready.arrive_and_wait();
            for (int i = 0; i < 1500; ++i) {
                if (!mine.empty() && (rng() % 5) < 2) {
                    const size_t k = rng() % mine.size();
                    h.do_free(mine[k]);
                    mine[k] = mine.back();
                    mine.pop_back();
                    continue;
                }
                const size_t size = 256 + rng() % (32 << 10);
                const uint8_t flags = (rng() % 4) == 0 ? kFlagAllowNull : 0;
                const WaterAllocOutcome r = h.do_alloc(size, flags);
                if (r.ptr) mine.push_back(r.ptr);
                else if (flags & kFlagAllowNull) ++null_allownull;
            }
            all_full.arrive_and_wait();
            for (void* p : mine) h.do_free(p);
        });
    }
    for (auto& t : ts) t.join();
    CHECK(h.fatal == 0 && h.fallback.foreign_frees == 0);
    CHECK(h.fallback.frees == h.fallback.allocs);
    CHECK(h.alloc.stats.used_bytes == 0 && h.alloc.stats.live_alloc_count == 0);
    CHECK(h.alloc.stats.total_capacity_bytes == 8 * kMiB && h.slot.extra_pools_len == 1);
    CHECK(h.fallback.allocs > 0);
    std::printf("  concurrent: %zu pool(s), %d Fallback block(s), %d AllowNull nulls, %d hand-backs\n",
                h.slot.extra_pools_len, h.fallback.allocs.load(), null_allownull.load(), h.ops.cannot_grow_calls.load());
    h.destroy();
}

}  // namespace

// A call that nests into the water heap while another grown heap grows on the same thread (here one whose Ops is the
// plain MockHostOps: another instantiation of dynamic_alloc_impl, as the Solid and Fog stores' are in kiln-build.dll)
// is not grown: no second growth lock is taken, and the game answers it as without Kiln.
void test_nested_growth_across_kinds() {
    WaterHarness water;
    water.init(1 * kMiB, 4 * kMiB);
    WaterHarness other;
    other.init(1 * kMiB, 0);
    struct Ctx {
        WaterHarness* water;
        WaterAllocOutcome nested{};
        bool ran = false;
    } ctx{&water};
    MockHostOps outer_ops;
    outer_ops.on_query_data = &ctx;
    outer_ops.on_query = [](void* d) {
        auto& c = *static_cast<Ctx*>(d);
        if (c.ran) return;
        c.ran = true;
        c.nested = c.water->do_alloc(2 * kMiB);  // past its 1 MiB primary: it would need a pool
    };
    ExpandOutcome r{};
    {
        SlotPin pin;
        CHECK(pin.acquire(other.slot, &other.alloc));
        r = dynamic_alloc_impl(other.slot, &other.alloc, 2 * kMiB, 16, 0, 0, other.off, other.cfg, outer_ops);
    }
    CHECK(r.ptr && r.expanded && ctx.ran);
    CHECK(ctx.nested.engine.deny == PoolDeny::FrozenOrDestroying && !ctx.nested.engine.expanded);
    CHECK(ctx.nested.game_answered && ctx.nested.ptr && water.fallback.allocs == 1 && water.fatal == 0);
    CHECK(water.slot.extra_pools_len == 0 && water.ops.live_mappings.empty());
    CHECK(water.do_free(ctx.nested.ptr) == FreeRoute::Game && water.fallback.frees == 1);
    CHECK(other.do_free(r.ptr) == FreeRoute::KilnPool);
    // t_expanding is back to false: the water heap grows again on its own
    const WaterAllocOutcome later = water.do_alloc(2 * kMiB);
    CHECK(later.ptr && later.engine.expanded && !later.game_answered);
    CHECK(water.do_free(later.ptr) == FreeRoute::KilnPool);
    const DestroyOutcome d = dynamic_destroy_impl(other.slot, &other.alloc, other.off, outer_ops);
    CHECK(d.released_pools == 1 && outer_ops.live_mappings.empty());
    CHECK(::munmap(other.primary_mem, other.alloc.primary_size) == 0);
    water.destroy();
}

// ---- Part 3: a player's display heap ----

void test_display_policy() {
    CHECK(kDisplayHeapName == "WaterData_Client" && kDisplayHeapName.size() == 16);
    CHECK(is_display_water_heap(kDisplayStock, kDisplayStock, "WaterData_Client"));
    CHECK(!is_display_water_heap(kDisplayStock, kDisplayStock, "WaterData_Server"));  // the world's heap
    CHECK(!is_display_water_heap(kStock, kDisplayStock, "WaterData_Client"));         // another size
    CHECK(!is_display_water_heap(kDisplayStock, kDisplayStock, ""));                  // unreadable name
    CHECK(!is_display_water_heap(kDisplayStock, kDisplayStock, "WaterData_Client2"));
    CHECK(!is_display_water_heap(0, 0, "WaterData_Client"));                          // no stock size resolved
    CHECK(!is_server_water_heap(kDisplayStock, kDisplayStock, "WaterData_Client"));
    // the same switch ("waterStoreDynamic"); "waterStoreMaxMiB" caps the world's heap, never a player's display
    Config d = display_engine_config(normalize_water_config(true, 512, kStock));
    CHECK(d.enabled && d.max_bytes == 0);
    d = display_engine_config(normalize_water_config(false, 512, kStock));
    CHECK(!d.enabled && d.max_bytes == 0);
    CHECK(engine_config(normalize_water_config(true, 512, kStock)).max_bytes == 512 * kMiB);

    // the plain kiln.log line: only where growth did not help, worded by this game's state
    using CW = ClientWaterFull;
    using G = DisplayGrowth;
    using N = DisplayNote;
    for (G g : {G::On, G::OffByConfig, G::Unmapped, G::Unavailable}) {
        for (bool reserve : {false, true}) {
            CHECK(display_full_note(CW::None, g, reserve) == N::None);
            CHECK(display_full_note(CW::Message, g, reserve) == N::MessageBuffer);  // Kiln never grows that buffer
            CHECK(display_full_note(CW::Queue, g, reserve) == N::MessageQueue);     // nor that queue
        }
    }
    CHECK(display_full_note(CW::Chunk, G::OffByConfig, false) == N::GrowthOff);
    CHECK(display_full_note(CW::Chunk, G::OffByConfig, true) == N::GrowthOff);
    CHECK(display_full_note(CW::Chunk, G::Unmapped, false) == N::Unmapped);
    CHECK(display_full_note(CW::Chunk, G::Unmapped, true) == N::Unmapped);
    CHECK(display_full_note(CW::Chunk, G::On, true) == N::ReserveReached);
    CHECK(display_full_note(CW::Chunk, G::On, false) == N::CouldNotGrow);
    CHECK(display_full_note(CW::Chunk, G::Unavailable, false) == N::CouldNotGrow);
    CHECK(display_full_note(CW::Chunk, G::Unavailable, true) == N::CouldNotGrow);
}

// A display heap as the registry holds it: side Client, the display engine config.
void make_display(WaterHarness& h, uint64_t world_cap_mib = 0) {
    h.slot.side.store(StoreSide::Client);
    h.cfg = display_engine_config(normalize_water_config(true, world_cap_mib, h.alloc.primary_size));
}

// The game's chunk calls (flags 8: neither AllowNull nor NoFallback) on a full display heap: without Kiln, its Fallback
// heap and then its fatal out-of-memory error. With growth they land in Kiln's pools, past any world cap.
void test_display_chunk_calls_grow() {
    WaterHarness h;
    h.init(1 * kMiB, 1 * kMiB);
    make_display(h, 2);  // a server owner's 2 MiB "waterStoreMaxMiB": not the display's
    std::vector<void*> ptrs;
    for (int i = 0; i < 200; ++i) {  // 200 x 64 KiB = 12.5 MiB through a 1 MiB heap
        const WaterAllocOutcome r = h.do_alloc(64 << 10, kFlagChunk, 8);
        CHECK(r.ptr && !r.game_answered && (h.in_primary(r.ptr) || h.in_kiln_pool(r.ptr)));
        ptrs.push_back(r.ptr);
    }
    CHECK(h.slot.side.load() == StoreSide::Client && h.slot.extra_pools_len >= 1);
    CHECK(h.alloc.stats.total_capacity_bytes > 12 * kMiB);
    CHECK(h.fallback.allocs == 0 && h.fatal == 0 && h.ops.cannot_grow_calls == 0);
    for (void* p : ptrs) CHECK(h.do_free(p) != FreeRoute::Game);
    CHECK(h.alloc.stats.used_bytes == 0 && h.alloc.stats.live_alloc_count == 0);
    CHECK(h.fallback.frees == 0 && h.fallback.foreign_frees == 0);
    const uint64_t capacity = h.alloc.stats.total_capacity_bytes;
    const DestroyOutcome closed = h.destroy();  // the pools go when the game destroys the heap (a disconnect)
    // the close line's figures: the most it held (200 x 64 KiB, although it is empty now) of all it could hold
    CHECK(closed.side == StoreSide::Client && closed.released_pools >= 1);
    CHECK(closed.peak_used_bytes >= 200 * (64ULL << 10) && closed.peak_used_bytes <= capacity);
    CHECK(closed.primary_bytes == 1 * kMiB && closed.primary_bytes + closed.released_bytes == capacity);

    // a display Kiln never had to grow still says its peak
    WaterHarness small;
    small.init(1 * kMiB, 0);
    make_display(small);
    void* one = small.do_alloc(300 << 10, kFlagChunk, 8).ptr;
    CHECK(one && small.do_free(one) == FreeRoute::Primary);
    const DestroyOutcome quiet = small.destroy();
    CHECK(quiet.released_pools == 0 && quiet.released_bytes == 0 && quiet.primary_bytes == 1 * kMiB);
    CHECK(quiet.peak_used_bytes >= (300ULL << 10) && quiet.peak_used_bytes < 1 * kMiB);

    // the same calls with nothing to spare: the game's own answer, as without Kiln
    WaterHarness g;
    g.init(1 * kMiB, 256 << 10);
    make_display(g);
    g.ops.budget = compute_os_budget(4ULL << 30, 0, 0);
    CHECK(g.ops.budget.safe_headroom == 0);
    std::vector<void*> heap, fb;
    for (int i = 0; i < 24; ++i) {
        const WaterAllocOutcome r = g.do_alloc(64 << 10, kFlagChunk, 8);
        if (!r.ptr) continue;  // the fatal path (the game logs out of memory and breaks)
        (g.in_primary(r.ptr) ? heap : fb).push_back(r.ptr);
        if (!g.in_primary(r.ptr)) CHECK(r.game_answered && r.engine.deny == PoolDeny::OsHeadroomExhausted);
    }
    CHECK(!heap.empty() && fb.size() == 4 && g.fatal > 0 && g.slot.extra_pools_len == 0);
    // the reason the plain line words as the free-memory reserve
    CHECK(g.ops.last_deny == static_cast<int>(PoolDeny::OsHeadroomExhausted));
    CHECK(display_full_note(ClientWaterFull::Chunk, DisplayGrowth::On,
                            g.ops.last_deny == static_cast<int>(PoolDeny::OsHeadroomExhausted)) == DisplayNote::ReserveReached);
    for (void* p : fb) CHECK(g.do_free(p) == FreeRoute::Game);
    for (void* p : heap) CHECK(g.do_free(p) == FreeRoute::Primary);
    CHECK(g.fallback.foreign_frees == 0 && g.alloc.stats.used_bytes == 0);
    g.destroy();
}

// A hosted game: the world's heap (capped here, so it spills into its Fallback heap) and the host's own display heap
// (uncapped) grow at once on many threads, with frees and the game's chunk flags; neither touches the other.
void test_hosted_world_and_display_at_once() {
    WaterHarness world, display;
    world.init(1 * kMiB, 1ULL << 30);  // the Fallback arenas are never written: address room only
    world.cfg = engine_config(normalize_water_config(true, 4, 1 * kMiB));  // one 3 MiB pool, then the game's Fallback
    display.init(1 * kMiB, 1ULL << 30);
    make_display(display, 8);
    constexpr int kThreads = 6;
    std::latch ready{kThreads}, all_full{kThreads};
    std::vector<std::thread> ts;
    for (int t = 0; t < kThreads; ++t) {
        ts.emplace_back([&, t] {
            std::mt19937 rng(777u + static_cast<unsigned>(t));
            std::vector<std::pair<WaterHarness*, void*>> mine;
            ready.arrive_and_wait();
            for (int i = 0; i < 1500; ++i) {
                if (!mine.empty() && (rng() % 5) < 2) {
                    const size_t k = rng() % mine.size();
                    mine[k].first->do_free(mine[k].second);
                    mine[k] = mine.back();
                    mine.pop_back();
                    continue;
                }
                WaterHarness* h = (t % 2 == 0 || (rng() % 3) == 0) ? &display : &world;
                const size_t size = 256 + rng() % (32 << 10);
                const WaterAllocOutcome r = h->do_alloc(size, h == &display ? kFlagChunk : 0, 8);
                CHECK(r.ptr);
                mine.emplace_back(h, r.ptr);
            }
            all_full.arrive_and_wait();
            for (auto& [h, p] : mine) h->do_free(p);
        });
    }
    for (auto& t : ts) t.join();
    CHECK(world.fatal == 0 && display.fatal == 0);
    CHECK(display.fallback.allocs == 0 && display.ops.cannot_grow_calls == 0);  // grown, never handed back
    CHECK(display.alloc.stats.total_capacity_bytes > 8 * kMiB);                 // past the 8 MiB given as a world cap
    CHECK(world.alloc.stats.total_capacity_bytes == 4 * kMiB && world.fallback.allocs > 0);
    CHECK(world.fallback.frees == world.fallback.allocs && world.fallback.foreign_frees == 0);
    CHECK(world.alloc.stats.used_bytes == 0 && display.alloc.stats.used_bytes == 0);
    std::printf("  hosted: world %zu pool(s) + %d Fallback block(s), display %zu pool(s) (%llu MiB)\n",
                world.slot.extra_pools_len, world.fallback.allocs.load(), display.slot.extra_pools_len,
                static_cast<unsigned long long>(display.slot.extra_pool_bytes.load() >> 20));
    world.destroy();
    display.destroy();
}

// ---- Part 4: optional vanilla-player cap (waterStoreCapForVanilla, default false) ----

void test_vanilla_cap_policy() {
    // default is OFF
    WaterConfig def = normalize_water_config(true, 0, kStock);
    CHECK(!def.cap_for_vanilla);
    WaterConfig on = normalize_water_config(true, 0, kStock, true);
    CHECK(on.enabled && on.max_bytes == 0 && on.cap_for_vanilla);
    WaterConfig on_capped = normalize_water_config(true, 512, kStock, true);
    CHECK(on_capped.max_bytes == 512 * kMiB && on_capped.cap_for_vanilla);

    // effective_world_config: OFF switch ignores vanilla players; ON switch drops cap to stock while vanilla is in world
    CHECK(effective_world_config(def, kStock, false).max_bytes == 0);
    CHECK(effective_world_config(def, kStock, true).max_bytes == 0);
    CHECK(effective_world_config(on, kStock, false).max_bytes == 0);
    CHECK(effective_world_config(on, kStock, true).max_bytes == kStock);
    CHECK(effective_world_config(on_capped, kStock, false).max_bytes == 512 * kMiB);
    CHECK(effective_world_config(on_capped, kStock, true).max_bytes == kStock);
    CHECK(effective_world_config(on_capped, 0, true).max_bytes == 512 * kMiB);  // defensive: stock 0 leaves cap alone
    // display heap never gets capped
    CHECK(display_engine_config(on).enabled && display_engine_config(on).max_bytes == 0);
    CHECK(display_engine_config(on_capped).enabled && display_engine_config(on_capped).max_bytes == 0);

    // peer classification matrix
    const PeerSnapshot vanilla{0x101u, kPeerTransportGame, kPeerHasPlayer, kPeerStateInGame};
    CHECK(is_vanilla_in_world(vanilla));
    // logged-in (0x02) and withheld (0x10) flags stay true for an in-world vanilla player
    PeerSnapshot p = vanilla;
    p.flags |= 0x02u | 0x10u;
    CHECK(is_vanilla_in_world(p));
    // proved Kiln client: false
    p = vanilla;
    p.flags |= kPeerProved;
    CHECK(!is_vanilla_in_world(p));
    // local machine (host's own client, machine index 0): false
    p = vanilla;
    p.peer = 0x100u;
    CHECK(!is_vanilla_in_world(p));
    p.peer = 0x00u;
    CHECK(!is_vanilla_in_world(p));
    // server peer sentinel & lab peers: false
    p = vanilla;
    p.peer = kPeerServer;
    CHECK(!is_vanilla_in_world(p));
    p.peer = kPeerLabBit | 1u;
    CHECK(!is_vanilla_in_world(p));
    // non-game transport: false
    p = vanilla;
    p.transport = 2u;
    CHECK(!is_vanilla_in_world(p));
    p.transport = 0u;
    CHECK(!is_vanilla_in_world(p));
    // no player record: false
    p = vanilla;
    p.flags = 0u;
    CHECK(!is_vanilla_in_world(p));
    // record states other than 3 (in game): loading (1), waiting (2), leaving (4..6) -> false
    for (uint32_t st : {0u, 1u, 2u, 4u, 5u, 6u}) {
        p = vanilla;
        p.record_state = st;
        CHECK(!is_vanilla_in_world(p));
    }
    // held / refused / ending / blocked peers receive no water (or are leaving): false
    for (uint32_t flag : {kPeerHeld, kPeerRefused, kPeerEnding, kPeerBlocked}) {
        p = vanilla;
        p.flags |= flag;
        CHECK(!is_vanilla_in_world(p));
    }

    // mixed peer snapshot array
    const PeerSnapshot list[] = {
        {kPeerServer, kPeerTransportGame, 0, 0},
        {0x100u, kPeerTransportGame, kPeerHasPlayer, kPeerStateInGame},              // local host
        {0x101u, kPeerTransportGame, kPeerHasPlayer | kPeerProved, kPeerStateInGame}, // Kiln client
        {0x102u, kPeerTransportGame, kPeerHasPlayer, 2u},                             // loading vanilla
        {0x103u, kPeerTransportGame, kPeerHasPlayer | kPeerHeld, kPeerStateInGame},   // held vanilla
        {0x104u, kPeerTransportGame, kPeerHasPlayer, kPeerStateInGame},               // vanilla #1
        {0x105u, kPeerTransportGame, kPeerHasPlayer | 0x12u, kPeerStateInGame},       // vanilla #2 (logged in + withheld)
        {kPeerLabBit | 3u, kPeerTransportGame, kPeerHasPlayer, kPeerStateInGame},     // lab
    };
    CHECK(count_vanilla_in_world(nullptr, 5) == 0);
    CHECK(count_vanilla_in_world(list, 0) == 0);
    CHECK(count_vanilla_in_world(list, sizeof(list) / sizeof(list[0])) == 2);

    // effective_water_meter_ratio: stock-based when vanilla cap is active (even if already grown)
    const uint64_t sub = 90 * kMiB;
    const float grown_meter = effective_water_meter_ratio(180 * kMiB, 190 * kMiB, sub, 8192 * kMiB, 0, kStock, false);
    CHECK(grown_meter < 0.05f);
    // not yet grown + vanilla: exact game ratio (180 - 90) / (190 - 90) = 0.9
    const float stock_meter = effective_water_meter_ratio(180 * kMiB, 190 * kMiB, sub, 8192 * kMiB, 0, kStock, true);
    CHECK(std::fabs(stock_meter - 0.9f) < 1e-6f);
    // already grown to 254 MiB, 200 MiB used + vanilla: ratio against 190 MiB clamps to 1.0f (> 0.9 triggers trim)
    const float over_meter = effective_water_meter_ratio(200 * kMiB, 254 * kMiB, sub, 8192 * kMiB, 0, kStock, true);
    CHECK(over_meter == 1.0f);
    // already grown to 254 MiB, trimmed back to 180 MiB used + vanilla: 0.9f
    const float trimmed_meter = effective_water_meter_ratio(180 * kMiB, 254 * kMiB, sub, 8192 * kMiB, 0, kStock, true);
    CHECK(std::fabs(trimmed_meter - 0.9f) < 1e-6f);
    // vanilla leaves -> restored grown meter (< 0.05f)
    CHECK(effective_water_meter_ratio(180 * kMiB, 254 * kMiB, sub, 8192 * kMiB, 0, kStock, false) < 0.05f);
}

// waterStoreCapForVanilla off (the default) is today's behaviour: the config the engine gets, the meter the game gets and
// every allocation outcome are the ones from before the switch existed, whether or not a player without Kiln is in.
void test_vanilla_cap_off_is_today() {
    const uint64_t stocks[] = {kStock, 1 * kMiB, 2 * kMiB};
    const uint64_t mibs[] = {0, 1, 2, 100, 189, 190, 191, 512, 4096, UINT64_MAX >> 20, UINT64_MAX};
    for (uint64_t stock : stocks) {
        for (uint64_t mib : mibs) {
            for (bool enabled : {true, false}) {
                const WaterConfig before = normalize_water_config(enabled, mib, stock);  // the call from before the switch
                const WaterConfig off = normalize_water_config(enabled, mib, stock, false);
                CHECK(off.enabled == before.enabled && off.max_bytes == before.max_bytes && !off.cap_for_vanilla);
                const Config today = engine_config(before);
                for (bool vanilla : {false, true}) {
                    const Config eff = effective_world_config(off, stock, vanilla);
                    CHECK(eff.enabled == today.enabled && eff.fog == today.fog && eff.max_bytes == today.max_bytes);
                }
                // switch on but nobody without Kiln in the world: today's config too
                const Config on_idle = effective_world_config(normalize_water_config(enabled, mib, stock, true), stock, false);
                CHECK(on_idle.enabled == today.enabled && on_idle.fog == today.fog && on_idle.max_bytes == today.max_bytes);
            }
        }
    }

    // The meter: bit for bit the grown-heap meter whenever the cap is not active.
    std::mt19937_64 rng(0x5eed33u);
    for (int i = 0; i < 20000; ++i) {
        const uint64_t cap = (rng() % (8192 * kMiB)) + 1;
        const uint64_t used = rng() % (cap + 1);
        const uint64_t sub = (i % 7 == 0) ? cap : rng() % (cap + 1);
        const uint64_t os = (i % 11 == 0) ? UINT64_MAX : rng() % (16384 * kMiB);
        const uint64_t max = (i % 3 == 0) ? 0 : rng() % (16384 * kMiB);
        const float a = water_meter_ratio(used, cap, sub, os, max);
        const float b = effective_water_meter_ratio(used, cap, sub, os, max, kStock, false);
        CHECK(std::memcmp(&a, &b, sizeof a) == 0);
    }

    // Every allocation: the same deterministic run on two heaps, one with today's config, one with the switch off and a
    // player without Kiln in the world. Same answers, same place (primary, Kiln pool, Fallback), same growth, same denies.
    for (uint64_t mib : {uint64_t{0}, uint64_t{40}}) {
        WaterHarness today, off;
        today.init(2 * kMiB, 64 * kMiB);
        off.init(2 * kMiB, 64 * kMiB);
        today.cfg = engine_config(normalize_water_config(true, mib, 2 * kMiB));
        off.cfg = effective_world_config(normalize_water_config(true, mib, 2 * kMiB, false), 2 * kMiB, true);
        std::mt19937 r1(77u);
        std::vector<void*> mine_today, mine_off;
        auto where = [](WaterHarness& h, void* p) { return !p ? 0 : h.in_primary(p) ? 1 : h.in_kiln_pool(p) ? 2 : 3; };
        for (int i = 0; i < 1500; ++i) {
            if (!mine_today.empty() && (r1() % 4) == 0) {
                const size_t k = r1() % mine_today.size();
                CHECK(today.do_free(mine_today[k]) == off.do_free(mine_off[k]));
                mine_today[k] = mine_today.back();
                mine_today.pop_back();
                mine_off[k] = mine_off.back();
                mine_off.pop_back();
                continue;
            }
            const size_t size = 256 + r1() % (96 << 10);
            const uint8_t flags = (r1() % 3) == 0 ? kFlagAllowNull : 0;
            const WaterAllocOutcome a = today.do_alloc(size, flags);
            const WaterAllocOutcome b = off.do_alloc(size, flags);
            CHECK(where(today, a.ptr) == where(off, b.ptr));
            CHECK(a.game_answered == b.game_answered && a.engine.expanded == b.engine.expanded);
            CHECK(a.engine.deny == b.engine.deny && a.engine.added_bytes == b.engine.added_bytes);
            if (a.ptr) mine_today.push_back(a.ptr);
            if (b.ptr) mine_off.push_back(b.ptr);
            CHECK(mine_today.size() == mine_off.size());
        }
        CHECK(today.slot.extra_pools_len == off.slot.extra_pools_len);
        CHECK(today.alloc.stats.total_capacity_bytes == off.alloc.stats.total_capacity_bytes);
        CHECK(today.alloc.stats.used_bytes == off.alloc.stats.used_bytes);
        CHECK(today.fallback.allocs.load() == off.fallback.allocs.load() && today.fatal == 0 && off.fatal == 0);
        for (size_t k = 0; k < mine_today.size(); ++k) CHECK(today.do_free(mine_today[k]) == off.do_free(mine_off[k]));
        CHECK(today.alloc.stats.used_bytes == 0 && off.alloc.stats.used_bytes == 0);
        today.destroy();
        off.destroy();
    }
}

// End-to-end lifecycle of waterStoreCapForVanilla:
//  A. vanilla joins before growth -> refuses growth (CapReached), hands back cleanly to game;
//  B. vanilla leaves -> growth resumes into a Kiln pool;
//  C. vanilla joins after growth -> existing pool still works, further growth blocked (CapReached);
//  D. vanilla leaves again -> further growth resumes.
void test_vanilla_cap_lifecycle() {
    WaterHarness h;
    h.init(1 * kMiB, 4 * kMiB);
    const WaterConfig wcfg = normalize_water_config(true, 0, 1 * kMiB, true);
    std::vector<void*> primary_ptrs, pool_ptrs, fb_ptrs;

    // Phase A: vanilla in world before any growth
    h.cfg = effective_world_config(wcfg, 1 * kMiB, true);
    for (;;) {
        const WaterAllocOutcome r = h.do_alloc(64 << 10, kFlagAllowNull);
        if (!r.ptr) {
            CHECK(r.game_answered && r.engine.deny == PoolDeny::CapReached);
            break;
        }
        CHECK(h.in_primary(r.ptr));
        primary_ptrs.push_back(r.ptr);
    }
    CHECK(h.slot.extra_pools_len == 0 && h.fallback.allocs == 0);
    // non-AllowNull call falls back cleanly to game Fallback while vanilla cap holds
    const WaterAllocOutcome fb1 = h.do_alloc(64 << 10, 0);
    CHECK(fb1.ptr && fb1.game_answered && fb1.engine.deny == PoolDeny::CapReached && h.fallback.allocs == 1);
    fb_ptrs.push_back(fb1.ptr);

    // Phase B: vanilla leaves -> heap grows into first Kiln pool (32 MiB)
    h.cfg = effective_world_config(wcfg, 1 * kMiB, false);
    const WaterAllocOutcome g1 = h.do_alloc(64 << 10, 0);
    CHECK(g1.ptr && g1.engine.expanded && !g1.game_answered && h.in_kiln_pool(g1.ptr));
    pool_ptrs.push_back(g1.ptr);
    const size_t pools_after_b = h.slot.extra_pools_len;
    CHECK(pools_after_b == 1);

    // Phase C: vanilla joins after growth -> existing pool free space still usable, but NO second pool added
    h.cfg = effective_world_config(wcfg, 1 * kMiB, true);
    bool hit_cap = false;
    for (int i = 0; i < 600; ++i) {  // 600 x 64 KiB = 37.5 MiB > 32 MiB pool
        const WaterAllocOutcome r = h.do_alloc(64 << 10, kFlagAllowNull);
        if (!r.ptr) {
            CHECK(r.game_answered && r.engine.deny == PoolDeny::CapReached);
            hit_cap = true;
            break;
        }
        CHECK(h.in_kiln_pool(r.ptr));
        pool_ptrs.push_back(r.ptr);
    }
    CHECK(hit_cap && h.slot.extra_pools_len == pools_after_b && h.fallback.allocs == 1);

    // Phase D: vanilla leaves again -> grows a second pool
    h.cfg = effective_world_config(wcfg, 1 * kMiB, false);
    const WaterAllocOutcome g2 = h.do_alloc(64 << 10, 0);
    CHECK(g2.ptr && g2.engine.expanded && !g2.game_answered && h.in_kiln_pool(g2.ptr));
    CHECK(h.slot.extra_pools_len == pools_after_b + 1);
    pool_ptrs.push_back(g2.ptr);

    for (void* p : fb_ptrs) CHECK(h.do_free(p) == FreeRoute::Game);
    for (void* p : pool_ptrs) CHECK(h.do_free(p) == FreeRoute::KilnPool);
    for (void* p : primary_ptrs) CHECK(h.do_free(p) == FreeRoute::Primary);
    CHECK(h.fallback.frees == h.fallback.allocs && h.fallback.foreign_frees == 0 && h.fatal == 0);
    CHECK(h.alloc.stats.used_bytes == 0 && h.alloc.stats.live_alloc_count == 0);
    h.destroy();
}

// Concurrent vanilla-in-world atomic toggle (simulating tick-thread poll_vanilla_peers) while worker threads alloc/free.
void test_vanilla_cap_concurrent_toggle() {
    WaterHarness h;
    h.init(2 * kMiB, 1ULL << 30);
    const WaterConfig wcfg = normalize_water_config(true, 40, 2 * kMiB, true);
    std::atomic<bool> vanilla_in_world{true};
    std::atomic<bool> done{false};
    std::atomic<int> cap_denies{0};

    std::thread toggler([&] {
        for (int i = 0; !done.load(std::memory_order_relaxed); ++i) {
            vanilla_in_world.store((i & 1) == 0, std::memory_order_release);
            std::this_thread::yield();
        }
    });

    constexpr int kWorkers = 4;
    std::vector<std::thread> ts;
    for (int t = 0; t < kWorkers; ++t) {
        ts.emplace_back([&, t] {
            std::mt19937 rng(4242u + static_cast<unsigned>(t));
            std::vector<void*> mine;
            for (int i = 0; i < 1200; ++i) {
                if (!mine.empty() && (rng() % 5) < 2) {
                    const size_t k = rng() % mine.size();
                    h.do_free(mine[k]);
                    mine[k] = mine.back();
                    mine.pop_back();
                    continue;
                }
                const size_t size = 512 + rng() % (48 << 10);
                const uint8_t flags = (rng() % 3) == 0 ? kFlagAllowNull : 0;
                const Config eff = effective_world_config(wcfg, 2 * kMiB, vanilla_in_world.load(std::memory_order_acquire));
                SlotPin pin;
                CHECK(pin.acquire(h.slot, &h.alloc));
                const WaterAllocOutcome r = water_alloc_impl(h.slot, &h.alloc, size, 16, flags, 0, h.off, eff, h.ops);
                if (r.game_answered && r.engine.deny == PoolDeny::CapReached) ++cap_denies;
                if (r.ptr) mine.push_back(r.ptr);
            }
            for (void* p : mine) h.do_free(p);
        });
    }
    for (auto& t : ts) t.join();
    done.store(true, std::memory_order_relaxed);
    toggler.join();

    CHECK(h.fatal == 0 && h.fallback.foreign_frees == 0);
    CHECK(h.fallback.frees == h.fallback.allocs);
    CHECK(h.alloc.stats.used_bytes == 0 && h.alloc.stats.live_alloc_count == 0);
    CHECK(h.alloc.stats.total_capacity_bytes <= 40 * kMiB);
    std::printf("  vanilla-toggle: %zu pool(s), %d cap denies, %d Fallback block(s)\n",
                h.slot.extra_pools_len, cap_denies.load(), h.fallback.allocs.load());
    h.destroy();
}

int main() {
    test_config();
    test_client_lines();
    test_heap_check();
    test_meter();
    test_offsets();
    test_route_free();
    test_grows_before_the_game_answers();
    test_cannot_grow_hands_back_to_the_game();
    test_cap_then_fallback();
    test_frozen_goes_to_the_game();
    test_close_with_live_blocks();
    test_concurrent_growth_fallback_and_frees();
    test_nested_growth_across_kinds();
    test_display_policy();
    test_display_chunk_calls_grow();
    test_hosted_world_and_display_at_once();
    test_vanilla_cap_policy();
    test_vanilla_cap_off_is_today();
    test_vanilla_cap_lifecycle();
    test_vanilla_cap_concurrent_toggle();
    std::printf("water_store_dynamic_test: %d checks passed\n", g_checks.load());
    return 0;
}

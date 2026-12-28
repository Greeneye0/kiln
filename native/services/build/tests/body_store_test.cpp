// SPDX-License-Identifier: MIT
// Host tests of the room for animated bodies (body_store.h over the shared engine, voxel_store_dynamic.h):
//   1. Nothing asks: the creation's parameters and the heap are the same bytes; the places' rules; who asks.
//   2. A heap like "AnimationGraph_Server" (flags AllowNull | NoFallback: a full one answers null, and the game's wrapper for
//      calls that cannot take null ends the game): growth before null, the one piece out of the reserve, a body left still,
//      frees to the heap or to Kiln's pieces, everything given back at the end, on many threads (TSan run too).
//   3. What is in it: a model of the game's records, their graphs and blocks, also half-made and torn ones.
#include <sys/mman.h>

#include <atomic>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <latch>
#include <random>
#include <thread>
#include <vector>

#include "../body_store.h"
#include "../store_growth.h"
#include "../../../core/abi/services/kiln_bodies.h"

using namespace kb::vstore_dyn;
namespace bd = kb::bodies;
using bd::World;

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

constexpr uint64_t kServerStock = 0x2c00000, kClientStock = 0x1900000, kPredictionStock = 0x1000000;
constexpr uint8_t kHeapFlags = 0x06;  // AllowNull | NoFallback, as the game makes all three

bd::Offsets game_offsets() {
    bd::Offsets o;
    o.params_type = 0x31, o.params_count = 0x28;
    o.records = 0x30, o.records_data = 8, o.records_count = 0x48, o.records_slots = 0x38;
    o.record_size = 0xfd0, o.record_graph = 0x550;
    o.count = 0x800;
    o.heap = {static_cast<int64_t>(kServerStock), static_cast<int64_t>(kPredictionStock), static_cast<int64_t>(kClientStock)};
    return o;
}

// ---- 1 ----

void test_offsets() {
    bd::Offsets o = game_offsets();
    CHECK(o.valid(true) && o.valid(false));
    o.heap[1] = -1;
    CHECK(!o.valid(true) && o.valid(false));  // a dedicated server has no prediction heap
    CHECK(!bd::Offsets{}.valid(false));
    o = game_offsets(), o.record_graph = o.record_size - 8;
    CHECK(!o.valid(false));
    o = game_offsets(), o.records_count = 0x49;
    CHECK(!o.valid(false));
    World w{};
    CHECK(bd::world_of(0, w) && w == World::Server && bd::heap_name(w) == "AnimationGraph_Server");
    CHECK(bd::world_of(1, w) && w == World::Client && bd::heap_name(w) == "AnimationGraph_Client");
    CHECK(bd::world_of(3, w) && w == World::Prediction && bd::heap_name(w) == "AnimationGraph_Prediction");
    CHECK(!bd::world_of(2, w) && !bd::world_of(4, w) && !bd::world_of(0xff, w));
}

struct Params {
    alignas(8) uint8_t b[0x48];
    explicit Params(uint64_t places, uint8_t type) {
        for (size_t i = 0; i < sizeof b; ++i) b[i] = static_cast<uint8_t>(0xa0 + i);
        std::memcpy(b + 0x28, &places, 8);
        b[0x31] = type;
    }
    uint64_t places() const {
        uint64_t v;
        std::memcpy(&v, b + 0x28, 8);
        return v;
    }
};

void test_places() {
    const bd::Offsets o = game_offsets();
    constexpr uint64_t plenty = 8ULL << 30;
    // nothing asked: not a byte
    for (const World w : {World::Server, World::Client, World::Prediction}) {
        Params p(0x800, static_cast<uint8_t>(w)), before = p;
        bd::Raised r = bd::raise_places(p.b, o, w, {}, plenty);
        CHECK(!r.at && std::memcmp(p.b, before.b, sizeof p.b) == 0);
        bd::put_back(r);
        CHECK(std::memcmp(p.b, before.b, sizeof p.b) == 0);
        r = bd::raise_places(p.b, o, w, {1ULL << 30, 0}, plenty);  // only bytes asked
        CHECK(!r.at && std::memcmp(p.b, before.b, sizeof p.b) == 0);
        r = bd::raise_places(p.b, o, w, {0, 0x800}, plenty);  // the game's own number asked
        CHECK(!r.at && std::memcmp(p.b, before.b, sizeof p.b) == 0);
    }
    // raised for the call, only that number, and put back
    Params p(0x800, 0), before = p;
    bd::Raised r = bd::raise_places(p.b, o, World::Server, {0, 4096}, plenty);
    CHECK(r.at && p.places() == 4096);
    for (size_t i = 0; i < sizeof p.b; ++i) CHECK(p.b[i] == before.b[i] || (i >= 0x28 && i < 0x30));
    bd::put_back(r);
    CHECK(!r.at && std::memcmp(p.b, before.b, sizeof p.b) == 0);
    CHECK(!bd::raise_places(nullptr, o, World::Server, {0, 4096}, plenty).at);
    // never past the 16-bit list, never for the prediction, never another number than the game's, never without the memory
    CHECK(bd::places_for(World::Client, 0x800, 0x800, 1000000, 0xfd0, plenty) == bd::kMaxPlaces);
    CHECK(bd::places_for(World::Server, 2048, 2048, 20000, 4048, plenty) == 20000);
    CHECK(bd::places_for(World::Prediction, 0x800, 0x800, 4096, 0xfd0, plenty) == 0x800);
    CHECK(bd::places_for(World::Server, 8, 0x800, 4096, 0xfd0, plenty) == 8);
    CHECK(bd::places_for(World::Server, 0x800, 0x800, 4096, 0xfd0, 0) == 0x800);
    CHECK(bd::places_for(World::Server, 0x800, 0x800, 4096, 0xfd0, 2 * 4096ULL * 0xfd0 + kMinStepBytes - 1) == 0x800);
    CHECK(bd::places_for(World::Server, 0x800, 0x800, 4096, 0xfd0, 2 * 4096ULL * 0xfd0 + kMinStepBytes) == 4096);
}

void test_steps_and_fill() {
    CHECK(bd::first_step(0, kServerStock) == kMinStepBytes);
    CHECK(bd::first_step(kServerStock, kServerStock) == kMinStepBytes);
    CHECK(bd::first_step(kServerStock + 100 * kMiB, kServerStock) == 100 * kMiB);
    CHECK(bd::first_step(UINT64_MAX, kServerStock) == kMaxStepBytes);
    CHECK(!bd::nearly_full(0, 0) && !bd::nearly_full(84, 100) && bd::nearly_full(85, 100) && bd::nearly_full(200, 100));
    CHECK(!bd::nearly_full(37 * kMiB, 44 * kMiB) && bd::nearly_full(38 * kMiB, 44 * kMiB));
}

bd::Guid guid(uint8_t n) {
    bd::Guid g{};
    g[0] = n;
    g[15] = 0xee;
    return g;
}

void test_sources() {
    std::vector<bd::Source> all;
    CHECK(bd::sources_text(all, {}).empty());
    CHECK(!bd::set_source(all, {"mod-a", "", guid(1)}));
    CHECK(bd::set_source(all, {"mod-a", "3 player states", guid(1)}));
    CHECK(!bd::set_source(all, {"mod-a", "3 player states", guid(1)}));
    CHECK(bd::set_source(all, {"mod-a", "4 player states", guid(1)}) && all.size() == 1);
    CHECK(bd::set_source(all, {"mod-b", "its own animation graph", guid(2)}) && all.size() == 2);
    CHECK(bd::sources_text(all, {0, 4096}) == "4 player states of mod-a, its own animation graph of mod-b, the limits registry");
    CHECK(bd::set_source(all, {"mod-a", "", guid(1)}) && all.size() == 1 && all[0].mod == "mod-b");
    CHECK(bd::guid_text(guid(1)) == "00000001-0000-0000-0000-0000000000ee");
    CHECK(bd::tenths_of_mib(0) == "0.0" && bd::tenths_of_mib(kMiB * 3 / 2) == "1.5" && bd::tenths_of_mib(kServerStock) == "44.0");
    const std::vector<bd::Kind> kinds{{guid(2), 2, 4 << 20, 3 << 20}, {guid(3), 1, 1024, 1024}, {guid(4), 5, 0, 0}};
    CHECK(bd::kinds_text(kinds, all, 2) ==
          "2 on graph 00000002-0000-0000-0000-0000000000ee, about 2048 KiB each (its own animation graph of mod-b); 1 on graph "
          "00000003-0000-0000-0000-0000000000ee, about 1 KiB each; 5 on other graphs");
    CHECK(bd::kinds_text({}, all).empty());
}

// ---- 2 ----

struct Harness;
void* game_alloc(void* self, size_t size, size_t align, uint8_t flags, uint8_t tag);
void game_free(void* self, void* ptr, uint8_t tag);
void* game_dtor(void* self, uint32_t) { return self; }
void* game_slot3(void*, void* out) { return out; }
void* game_flags(void*, void* out) { return out; }
TlsfVtable g_game_vt{&game_dtor, &game_alloc, &game_free, &game_slot3, &game_flags};

struct Harness {
    Offsets off = make_mock_offsets();
    MockHostOps ops;
    MockTlsfControl ctrl;
    FakeTlsfAllocator alloc;
    InstanceSlot slot;
    std::atomic<int> game_foreign_frees{0};
    void* primary = nullptr;

    explicit Harness(uint64_t bytes) {
        primary = ::mmap(nullptr, bytes, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
        CHECK(primary != MAP_FAILED && ctrl.add_pool(primary, bytes));
        alloc.vtable = &g_game_vt;
        alloc.control = &ctrl;
        alloc.flags = kHeapFlags;
        alloc.primary_ptr = primary;
        alloc.primary_size = bytes;
        alloc.stats.pool_count = alloc.stats.peak_pool_count = 1;
        alloc.stats.committed_pool_bytes = alloc.stats.peak_committed_bytes = alloc.stats.total_capacity_bytes = bytes;
        alloc.parent_alloc = this;
        slot.orig_vt = g_game_vt;
        slot.primary_base = reinterpret_cast<uintptr_t>(primary);
        slot.primary_size = bytes;
        slot.side.store(StoreSide::Server);
        slot.kind = StoreKind::Bodies;
        slot.publish(&alloc);
    }
    ~Harness() {
        const DestroyOutcome d = dynamic_destroy_impl(slot, &alloc, off, ops);
        bd::release_reserve(slot);
        CHECK(d.kind == StoreKind::Bodies && ops.live_mappings.empty());
        CHECK(alloc.stats.pool_count == 1 && alloc.stats.total_capacity_bytes == alloc.primary_size);
        CHECK(::munmap(primary, alloc.primary_size) == 0);
    }
    bd::AllocOutcome take(size_t size, uint8_t flags) {
        SlotPin pin;
        CHECK(pin.acquire(slot, &alloc));
        return bd::alloc(slot, &alloc, size, 16, flags, 0, off, ops);
    }
    void give(void* p) {
        SlotPin pin;
        CHECK(pin.acquire(slot, &alloc));
        bd::free(slot, &alloc, p, 0, off, ops);
    }
    void no_spare() { ops.budget.safe_headroom = 0; }
};

void* game_alloc(void* self, size_t size, size_t align, uint8_t, uint8_t) {
    auto* a = static_cast<FakeTlsfAllocator*>(self);
    if (size == 0) return nullptr;
    acquire_tlsf_spinlock(&a->spinlock, &mock_yield);
    void* ptr = a->control->alloc(size, align);
    if (ptr) {
        uint64_t head = 0;
        std::memcpy(&head, static_cast<const uint8_t*>(ptr) - 8, 8);
        a->stats.used_bytes += head & ~3ULL;
        a->stats.peak_used_bytes = std::max(a->stats.peak_used_bytes, a->stats.used_bytes);
        ++a->stats.live_alloc_count;
    }
    release_tlsf_spinlock(&a->spinlock);
    return ptr;
}
void game_free(void* self, void* ptr, uint8_t) {
    auto* a = static_cast<FakeTlsfAllocator*>(self);
    const uintptr_t at = reinterpret_cast<uintptr_t>(ptr), base = reinterpret_cast<uintptr_t>(a->primary_ptr);
    if (at < base || at - base >= a->primary_size) {
        ++static_cast<Harness*>(a->parent_alloc)->game_foreign_frees;  // the game would break here
        return;
    }
    acquire_tlsf_spinlock(&a->spinlock, &mock_yield);
    uint64_t head = 0;
    std::memcpy(&head, static_cast<const uint8_t*>(ptr) - 8, 8);
    a->control->free(ptr);
    --a->stats.live_alloc_count;
    a->stats.used_bytes -= head & ~3ULL;
    release_tlsf_spinlock(&a->spinlock);
}

constexpr uint8_t kNullOk = kFlagAllowNull | 0x08, kFatal = 0;

namespace hooks {
using kb::StoreAttach;
using kb::BodyStoreNotes;
Harness* heap;
int copies, installs, logs, attaches;
bool seh_copy(void* out, const void* src, size_t n) {
    ++copies;
    std::memcpy(out, src, n);
    return true;
}
void logf(int, const char*, ...) { ++logs; }
#define KB_I(...) logf(KILN_LOG_INFO, __VA_ARGS__)
#define KB_W(...) logf(KILN_LOG_WARN, __VA_ARGS__)
[[maybe_unused]] uint64_t GetTickCount64() { return 50000; }
const Offsets& store_growth_offsets() { return heap->off; }
size_t store_growth_index(const InstanceSlot&) { return 0; }
InstanceSlot& store_growth_slot(size_t) { return heap->slot; }
void store_growth_yield() noexcept { mock_yield(); }
OsMemBudget store_growth_os_budget(uint64_t) { return heap->ops.budget; }
StoreAttach store_growth_attach(void*, void*, StoreKind, StoreSide, uint64_t) {
    ++attaches;
    return StoreAttach::Attached;
}
InstanceSlot* store_growth_pin(void* alloc, SlotPin& pin) {
    return pin.acquire(heap->slot, alloc) ? &heap->slot : nullptr;
}
struct StoreOps {
    void (*yield_thread)() noexcept = &mock_yield;
    OsMemBudget query_os_budget() { return heap->ops.query_os_budget(); }
    void* virtual_alloc(uint64_t n) { return heap->ops.virtual_alloc(n); }
    void virtual_free(void* p) { heap->ops.virtual_free(p); }
    void* tlsf_add_pool(void* c, void* p, uint64_t n) { return heap->ops.tlsf_add_pool(c, p, n); }
    bool tlsf_free(void* c, void* p) { return heap->ops.tlsf_free(c, p); }
};
bool qualified = true;
bool qualified_build() { return qualified; }
std::string install() { ++installs; return qualified ? "" : "unmeasured"; }
#define near  // windows.h defines this even in lean builds
#include "body_store_hooks.inc"
#undef near
#undef KB_I
#undef KB_W

void test_demand() {
    Harness h(kClientStock);
    heap = &h;
    g_boff = game_offsets();
    Params p(2048, 1);
    void* a = &h.alloc;
    std::memcpy(p.b, &a, sizeof a);
    const auto name = bd::kClientHeap;
    const char* text = name.data();
    const auto len = name.size();
    std::memcpy(h.alloc.name_storage, &text, sizeof text);
    std::memcpy(h.alloc.name_storage + 8, &len, sizeof len);
    const auto saved = p;
    const auto original = h.alloc;
    CHECK(api_ask(0, 0) == KILN_OK);
    before_create(p.b);
    after_create(nullptr, false);
    CHECK(!installs && !copies && !attaches && !logs && api_state() == KILN_BODIES_GAME);
    CHECK(!std::memcmp(&p, &saved, sizeof p) && !std::memcmp(&original, &h.alloc, sizeof original));
    CHECK(api_ask(0, 16384) == KILN_OK && installs == 1);
    h.ops.fail_valloc = true;  // OS figures say yes, but the records cannot actually be mapped
    before_create(p.b);
    CHECK(attaches == 1 && p.places() == 2048);
    after_create(nullptr, false);
    CHECK(!notes_of(h.slot).system.load());
    h.ops.fail_valloc = false;
    before_create(p.b);
    CHECK(p.places() == 16384 && h.slot.extra_pool_count.load() > 0);
    before_create(nullptr);  // nested, ignored call must not consume the outer restore
    after_create(nullptr, false);
    CHECK(p.places() == 16384);
    after_create(nullptr, false);
    CHECK(!std::memcmp(&p, &saved, sizeof p));
    CHECK(api_ask(0, 0) == KILN_OK && api_state() == KILN_BODIES_GAME);
    const auto graph = guid(5);
    CHECK(api_want({"mod", 3}, {"graph", 5}, graph.data()) == KILN_OK && api_state() == KILN_BODIES_ON);
    CHECK(api_want({"mod", 3}, {}, graph.data()) == KILN_OK && api_state() == KILN_BODIES_GAME);
    CHECK(installs == 1);
    body_store_closing(0);
    g_tried = false;
    qualified = false;
    CHECK(api_ask(0, 0) == KILN_OK && api_state() == KILN_BODIES_OFF && g_why == "unmeasured");
}
}  // namespace hooks

namespace mixed {
using kb::StoreAttach;
using hooks::seh_copy;
Offsets g_off = make_mock_offsets();
std::mutex g_reg_mu;
std::array<InstanceSlot, kMaxTrackedInstances> g_slots{};
std::atomic<void*> g_orig_vtable_ptr{nullptr};
TlsfVtable g_dyn_vtable{};
bool verify_five_slot_vtable(const TlsfVtable& vt) { return vt.alloc == &game_alloc && vt.free == &game_free; }
void yield_win_thread() noexcept { mock_yield(); }
StoreKind expected;
unsigned calls;
void* route(InstanceSlot& st, void* self, StoreKind kind) {
    CHECK(st.alloc_ptr.load() == self && kind == expected && st.kind == kind);
    ++calls;
    return self;
}
void* body_store_alloc(InstanceSlot& st, void* a, size_t, size_t, uint8_t, uint8_t) { return route(st, a, StoreKind::Bodies); }
void body_store_free(InstanceSlot& st, void* a, void*, uint8_t) { route(st, a, StoreKind::Bodies); }
void* water_store_alloc(InstanceSlot& st, void* a, size_t, size_t, uint8_t, uint8_t) { return route(st, a, StoreKind::Water); }
void water_store_free(InstanceSlot& st, void* a, void*, uint8_t) { route(st, a, StoreKind::Water); }
#include "body_store_dispatch.inc"

void test_registry() {
    MockHostOps ops;
    MockTlsfControl control;
    // All first/last kinds, including a switch with both hosted worlds alive and reusing the same addresses.
    std::array<FakeTlsfAllocator, 18> stores{};
    std::array<size_t, 18> order{};
    for (size_t i = 0; i < order.size(); ++i) order[i] = i;
    std::mt19937 rng(4321);
    for (unsigned round = 0; round < 48; ++round) {
        std::shuffle(order.begin(), order.end(), rng);
        auto kind = [](size_t i) { return static_cast<StoreKind>(std::min<size_t>((i % 9) / 2, 3)); };
        for (auto i : order) {
            if (round % 2 && kind(i) == StoreKind::Bodies) continue;
            auto& a = stores[i];
            a.vtable = &g_game_vt;
            a.control = &control;
            a.primary_ptr = &a;
            a.primary_size = kMiB;
            CHECK(attach_store(&a, &a, kind(i), StoreSide::Server, kMiB, nullptr) == StoreAttach::Attached);
        }
        std::shuffle(order.begin(), order.end(), rng);
        for (auto i : order) {
            if (round % 2 && kind(i) == StoreKind::Bodies) continue;
            auto& a = stores[i];
            expected = kind(i);
            calls = 0;
            CHECK(a.vtable == &g_dyn_vtable && g_dyn_vtable.alloc(&a, 8, 8, 0, 0) == &a);
            g_dyn_vtable.free(&a, &a, 0);
            CHECK(calls == 2);
            InstanceSlot* st;
            { SlotPin pin; st = pin_slot(&a, pin); }
            CHECK(st && dynamic_destroy_impl(*st, &a, g_off, ops).kind == expected);
            st->alloc_ptr.store(nullptr);
            st->store_ptr.store(nullptr);
            CHECK(!g_dyn_vtable.alloc(&a, 8, 8, 0, 0));
            restore_after_destroy(&a, &g_dyn_vtable, &g_game_vt);
            CHECK(a.vtable == &g_game_vt);
        }
    }
}
}  // namespace mixed

void test_reserve_bound() {
    Harness h(kMiB);
    h.no_spare();
    const auto big = h.take(5 * kMiB, kFatal);
    CHECK(!big.ptr && !big.from_reserve && h.ops.total_allocs == 0);
    const auto small = h.take(2 * kMiB, kFatal);
    CHECK(small.ptr && small.from_reserve && h.slot.extra_pool_bytes <= bd::kLastPieceBytes);
    CHECK(!h.take(2 * kMiB, kFatal).ptr && h.slot.extra_pool_bytes <= bd::kLastPieceBytes);
    Harness other(kMiB);
    other.no_spare();
    CHECK(!other.take(2 * kMiB, kFatal).ptr && other.ops.total_allocs == 0);
    h.give(small.ptr);
    h.ops.budget.safe_headroom = 1ULL << 30;
    CHECK(h.take(257 * kMiB, kNullOk).still);
}

// Room in the game's own memory: the game's answer, and no memory of Kiln's.
void test_growth() {
    Harness h(8 * kMiB);
    std::vector<void*> held;
    const auto first = h.take(600 * 1024, kNullOk);
    CHECK(first.ptr && !first.engine.expanded && !first.game_answered && h.ops.total_allocs == 0);
    held.push_back(first.ptr);
    while (h.slot.extra_pool_count.load() == 0) {
        const auto r = h.take(600 * 1024, kNullOk);
        CHECK(r.ptr && !r.still && !r.from_reserve);
        held.push_back(r.ptr);
        CHECK(held.size() < 32);
    }
    CHECK(held.size() >= 12 && h.slot.extra_pool_bytes.load() == kMinStepBytes && h.ops.total_allocs == 1);
    for (void* p : held) std::memset(p, 0x5a, 600 * 1024);
    for (void* p : held) h.give(p);
    CHECK(h.alloc.stats.live_alloc_count == 0 && h.alloc.stats.used_bytes == 0 && h.game_foreign_frees == 0);
}

// No memory to spare: null for a caller that can take it, one small piece for one that cannot.
void test_no_spare() {
    Harness h(4 * kMiB);
    h.no_spare();
    std::vector<void*> held;
    bd::AllocOutcome r;
    while ((r = h.take(256 * 1024, kNullOk)).ptr) held.push_back(r.ptr);
    CHECK(r.still && !r.game_answered && !r.from_reserve && r.engine.deny == PoolDeny::OsHeadroomExhausted && h.ops.total_allocs == 0);
    // still nothing for the next body, and the ones there are untouched
    CHECK(h.take(256 * 1024, kNullOk).still && h.ops.total_allocs == 0);
    r = h.take(256 * 1024, kFatal);
    CHECK(r.ptr && r.from_reserve && r.engine.expanded && h.slot.extra_pool_bytes.load() <= bd::kLastPieceBytes);
    held.push_back(r.ptr);
    // the piece serves the next ones without another
    r = h.take(1024, kFatal);
    CHECK(r.ptr && !r.engine.expanded && h.ops.total_allocs == 1);
    held.push_back(r.ptr);
    for (void* p : held) h.give(p);
    CHECK(h.alloc.stats.live_alloc_count == 0 && h.game_foreign_frees == 0);
}

// The system refuses even that: the game's own answer (null; its wrapper ends the game), as without Kiln.
void test_system_refuses() {
    Harness h(4 * kMiB);
    h.ops.fail_valloc = true;
    std::vector<void*> held;
    bd::AllocOutcome r;
    while ((r = h.take(256 * 1024, kNullOk)).ptr) held.push_back(r.ptr);
    CHECK(r.still && r.engine.virtual_alloc_failed);
    r = h.take(256 * 1024, kFatal);
    CHECK(!r.ptr && r.game_answered && !r.still);
    h.ops.fail_valloc = false;
    h.ops.budget.avail_commit = 0, h.ops.budget.safe_headroom = 0;  // nothing at all is left: the reserve is not made up
    r = h.take(256 * 1024, kFatal);
    CHECK(!r.ptr && r.game_answered && h.ops.total_allocs == 0);
    for (void* p : held) h.give(p);
    // nothing asked for, a frozen heap, a request no piece can hold: the game's own answer, no growth
    CHECK(h.take(0, kNullOk).game_answered);
    CHECK(h.take(static_cast<size_t>(kTlsfSinglePoolMax) + 1, kNullOk).still);
    CHECK(h.take(static_cast<size_t>(kTlsfSinglePoolMax) + 1, kFatal).game_answered);
    h.alloc.is_frozen = 1;
    CHECK(h.take(64, kNullOk).game_answered);
    h.alloc.is_frozen = 0;
    CHECK(h.ops.total_allocs == 0);
}

void test_threads() {
    Harness h(4 * kMiB);
    constexpr int kThreads = 6;
    std::latch go(kThreads);
    std::vector<std::thread> threads;
    std::atomic<bool> done{false};
    std::thread reader([&] {
        while (!done.load()) {
            const bd::Ranges r = bd::ranges_of(h.slot, &h.alloc, h.off, &mock_yield);
            CHECK(!r.at.empty() && r.at[0].size == h.alloc.primary_size);
        }
    });
    for (int t = 0; t < kThreads; ++t)
        threads.emplace_back([&, t] {
            std::mt19937 rng(static_cast<unsigned>(t));
            std::vector<std::pair<void*, size_t>> held;
            go.arrive_and_wait();
            for (int i = 0; i < 1500; ++i) {
                if (held.size() < 24 && rng() % 5 < 3) {
                    const size_t n = 64 + rng() % (300 * 1024);
                    const auto r = h.take(n, rng() % 2 ? kNullOk : kFatal);
                    CHECK(r.ptr);
                    static_cast<uint8_t*>(r.ptr)[0] = static_cast<uint8_t*>(r.ptr)[n - 1] = static_cast<uint8_t>(t);
                    held.push_back({r.ptr, n});
                } else if (!held.empty()) {
                    const auto [p, n] = held[rng() % held.size()];
                    std::erase_if(held, [p = p](const auto& e) { return e.first == p; });
                    CHECK(static_cast<uint8_t*>(p)[0] == t && static_cast<uint8_t*>(p)[n - 1] == t);
                    h.give(p);
                }
            }
            for (const auto& [p, n] : held) h.give(p);
        });
    for (auto& t : threads) t.join();
    done = true;
    reader.join();
    CHECK(h.slot.extra_pool_count.load() >= 1 && h.alloc.stats.live_alloc_count == 0 && h.game_foreign_frees == 0);
}

// ---- 3 ----

bool read_mem(uintptr_t at, void* out, size_t n) {
    std::memcpy(out, reinterpret_cast<const void*>(at), n);
    return true;
}

// The game's store: the object, the records and the list of places, all blocks of its heap.
struct Model {
    Harness& h;
    bd::Offsets o = game_offsets();
    uint16_t places;
    uint8_t* system;
    uint8_t* data;
    uint16_t* slots;
    Model(Harness& heap, uint16_t n) : h(heap), places(n) {
        system = static_cast<uint8_t*>(h.take(0x110, kFatal).ptr);
        data = static_cast<uint8_t*>(h.take(static_cast<size_t>(n) * 0xfd0, kNullOk).ptr);
        slots = static_cast<uint16_t*>(h.take(static_cast<size_t>(n) * 4, kNullOk).ptr);
        CHECK(system && data && slots);
        std::memset(system, 0, 0x110);
        std::memset(data, 0, static_cast<size_t>(n) * 0xfd0);
        std::memcpy(system + 0x30 + 8, &data, 8);
        std::memcpy(system + 0x30 + 0x38, &slots, 8);
        std::memcpy(system + 0x30 + 0x48, &n, 2);
        for (uint16_t i = 0; i < n; ++i) slots[i * 2] = static_cast<uint16_t>(i - 1), slots[i * 2 + 1] = static_cast<uint16_t>(i + 1);
    }
    uint8_t* body(uint16_t i, const bd::Guid& graph) {
        slots[i * 2] = 0xffff, slots[i * 2 + 1] = i;
        uint8_t* r = data + static_cast<size_t>(i) * 0xfd0;
        std::memcpy(r + 0x550, graph.data(), 16);
        return r;
    }
    uint64_t own(uint8_t* record, size_t at, size_t size) {
        void* p = h.take(size, kNullOk).ptr;
        CHECK(p);
        std::memcpy(record + at, &p, 8);
        uint64_t head = 0;
        std::memcpy(&head, static_cast<uint8_t*>(p) - 8, 8);
        return head & ~3ULL;
    }
    bd::Contents read() {
        return bd::contents(reinterpret_cast<uintptr_t>(system), o, bd::ranges_of(h.slot, &h.alloc, h.off, &mock_yield), read_mem);
    }
};

void test_contents() {
    Harness h(4 * kMiB);
    Model m(h, 64);
    bd::Contents c = m.read();
    CHECK(c.ok && c.places == 64 && c.bodies == 0 && c.kinds.empty());
    uint8_t* a = m.body(3, guid(1));
    uint64_t a_bytes = m.own(a, 0x1a0, 313344) + m.own(a, 0x440, 164864);
    std::memcpy(a + 0x4b8, a + 0x1a0, 8);  // the same block twice in one record counts once
    uint8_t* b = m.body(63, guid(1));
    const uint64_t b_bytes = m.own(b, 0x1a0, 500000);
    uint8_t* d = m.body(0, guid(2));
    const uint64_t d_bytes = m.own(d, 0x10, 6 * kMiB);  // in a piece Kiln added
    CHECK(h.slot.extra_pool_count.load() == 1);
    // not blocks of the heap: a pointer into the middle of one, into the records, to elsewhere, an odd number
    const uintptr_t inner = reinterpret_cast<uintptr_t>(m.data) + 8 * 0xfd0, odd = reinterpret_cast<uintptr_t>(m.data) + 3, out = 0x1000;
    std::memcpy(d + 0x28, &inner, 8);
    std::memcpy(d + 0x470, &odd, 8);
    std::memcpy(d + 0x480, &out, 8);
    std::memcpy(d + 0x4f0, &m.system, 8);
    std::memcpy(d + 0x4f8, &m.slots, 8);
    m.body(7, {});  // taken, its graph not written yet
    c = m.read();
    CHECK(c.ok && c.bodies == 4 && c.kinds.size() == 2);
    CHECK(c.kinds[0].graph == guid(2) && c.kinds[0].count == 1 && c.kinds[0].bytes == d_bytes && c.kinds[0].largest == d_bytes);
    CHECK(c.kinds[1].graph == guid(1) && c.kinds[1].count == 2 && c.kinds[1].bytes == a_bytes + b_bytes);
    CHECK(c.kinds[1].largest == std::max(a_bytes, b_bytes));
    // a block given back while it is read is no block
    void* gone;
    std::memcpy(&gone, d + 0x10, 8);
    h.give(gone);
    c = m.read();
    CHECK(c.ok && c.bodies == 4 && c.kinds.back().graph == guid(2) && c.kinds.back().bytes == 0);
    // a store that is not there, or not readable
    const bd::Ranges ranges = bd::ranges_of(h.slot, &h.alloc, h.off, &mock_yield);
    CHECK(!bd::contents(0, m.o, ranges, read_mem).ok);
    CHECK(!bd::contents(reinterpret_cast<uintptr_t>(m.system), m.o, ranges, [](uintptr_t, void*, size_t) { return false; }).ok);
    const uintptr_t outside = 0x2000;
    std::memcpy(m.system + 0x38, &outside, 8);
    CHECK(!m.read().ok);
}

void test_lifetime() {
    Harness h(kMiB);
    hooks::heap = &h;
    hooks::g_boff = game_offsets();
    Model m(h, 64);
    auto& notes = hooks::notes_of(h.slot);
    hooks::t_depth = 1;
    hooks::t_creating = {&h.alloc, notes.order.load(), {}};
    hooks::after_create(m.system, true);
    CHECK(notes.system.load() == m.system);
    hooks::copies = hooks::logs = 0;
    auto* p = hooks::body_store_alloc(h.slot, &h.alloc, 680 * 1024, 16, kNullOk, 0);
    CHECK(p && !hooks::copies && !hooks::logs);
    hooks::body_store_free(h.slot, &h.alloc, p, 0);
    hooks::report_pending();
    CHECK(hooks::logs == 1 && hooks::copies > 0);
    hooks::body_store_free(h.slot, &h.alloc, m.slots, 0);
    CHECK(!notes.system.load());
    hooks::body_store_free(h.slot, &h.alloc, m.data, 0);
    hooks::body_store_free(h.slot, &h.alloc, m.system, 0);
    CHECK(!notes.system.load());
    hooks::body_store_closing(0);
}

void test_torn_bounds() {
    Harness h(kMiB);
    Model m(h, 64);
    const auto end = h.slot.primary_base + h.slot.primary_size;
    const auto short_list = end - 8;
    std::memcpy(m.system + 0x68, &short_list, 8);
    bool crossed = false;
    const auto c = bd::contents(reinterpret_cast<uintptr_t>(m.system), m.o,
        bd::ranges_of(h.slot, &h.alloc, h.off, &mock_yield), [&](uintptr_t a, void* out, size_t n) {
            if (a >= end || n > end - a) { crossed = true; return false; }
            return read_mem(a, out, n);
        });
    CHECK(!c.ok && !crossed);
}

}  // namespace

int main() {
    hooks::test_demand();
    mixed::test_registry();
    test_lifetime();
    test_torn_bounds();
    test_reserve_bound();
    test_offsets();
    test_places();
    test_steps_and_fill();
    test_sources();
    test_growth();
    test_no_spare();
    test_system_refuses();
    test_threads();
    test_contents();
    std::printf("body store: %d checks passed\n", g_checks.load());
}

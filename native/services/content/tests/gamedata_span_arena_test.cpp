// SPDX-License-Identifier: MIT
// Host unit test (ASan/UBSan + TSan) for gamedata_span_arena.{h,cpp} (#272).
#define __except(x) catch (...)
#include "../gamedata_span_arena.cpp"

#include <atomic>
#include <cassert>
#include <cstdio>
#include <cstring>
#include <stdexcept>
#include <string>
#include <string_view>
#include <thread>
#include <vector>

namespace {

using kc::gd::span_arena::EnsureOutcome;
using kc::gd::span_arena::EnsureResult;
using kc::gd::span_arena::Layout;
using kc::gd::span_arena::Manager;
using kc::gd::span_arena::MemoryOps;
using kc::gd::span_arena::SlabAllocator;

struct SpanEntry {
    uint16_t type_index = 0;
    uint16_t pad[3] = {};
    uintptr_t data_ptr = 0;
};
static_assert(sizeof(SpanEntry) == 16);

struct SpanSlice {
    SpanEntry* ptr = nullptr;
    uint64_t count = 0;
};

struct FakeTemplateInfo {
    uint32_t id = 0;
    SpanSlice template_spans{};
    SpanSlice dynamic_spans{};
};

struct FakeTemplateResource {
    uint8_t header[0x14] = {};
    uint32_t comp_count = 0;
};
static_assert(offsetof(FakeTemplateResource, comp_count) == 0x14);

struct FakeSpanArenaHeader {
    SpanEntry* data = nullptr;
    uint64_t count = 0;
    uint64_t cap = 0;
    uintptr_t grow = 0x140972100ull;
    uint64_t alloc = 0;
};
static_assert(sizeof(FakeSpanArenaHeader) == 40);

// Exact layout mirror of storage -> TemplateStorage (+tmpl_array) -> componentSpans (+span_arena).
struct FakeWorldStorage {
    Layout layout{};
    std::vector<uint8_t> raw;
    uint64_t inline_cap = 0;
    bool game_freed_heap = false;
    bool fatal_hit = false;

    explicit FakeWorldStorage(const Layout& l) : layout(l), inline_cap(static_cast<uint64_t>(l.inline_cap)) {
        const size_t total = static_cast<size_t>(l.span_arena) + static_cast<size_t>(l.sarr_inline_buf) +
                             static_cast<size_t>(inline_cap) * sizeof(SpanEntry);
        raw.assign(total, 0);
        reset_ctor();
    }

    uintptr_t base() noexcept { return reinterpret_cast<uintptr_t>(raw.data()); }
    uintptr_t ts_ptr() noexcept { return base() + static_cast<uintptr_t>(layout.tmpl_array); }
    FakeSpanArenaHeader* arena() noexcept {
        return reinterpret_cast<FakeSpanArenaHeader*>(raw.data() + layout.span_arena);
    }
    SpanEntry* inline_buf() noexcept {
        return reinterpret_cast<SpanEntry*>(raw.data() + layout.span_arena + layout.sarr_inline_buf);
    }

    void reset_ctor() {
        auto* a = arena();
        a->data = inline_buf();
        a->count = 0;
        a->cap = inline_cap;
        a->grow = 0x140972100ull;
        a->alloc = 0;
        game_freed_heap = false;
        fatal_hit = false;
    }

    // Exact model of SpanArenaSetCapacity (client 0xa05340 / server 0x69f370).
    bool set_capacity(uint64_t new_cap, bool allow_fail) {
        auto* a = arena();
        const uint64_t old_cap = a->cap;
        if (new_cap == old_cap) return true;
        const uint64_t rdx = (old_cap == 0 || (a->alloc & 1u) != 0) ? inline_cap : old_cap;
        const uint64_t new_count = std::min(a->count, new_cap);
        if (old_cap <= inline_cap && new_cap <= rdx) {
            // Verified inline-reset fast path (0xa053a2..0xa053ba): never touches allocator or frees oldData.
            a->count = new_count;
            a->cap = new_cap;
            a->data = new_cap ? inline_buf() : nullptr;
            return true;
        }
        if (new_cap == 0) {
            if (a->data && old_cap > inline_cap) {
                if ((a->alloc & ~1ull) == 0) {
                    fatal_hit = true;
                    throw std::runtime_error("NULL allocator dereference in free on DestroyTemplateStorage");
                }
                game_freed_heap = true;
            }
            a->data = nullptr;
            a->count = 0;
            a->cap = 0;
            return true;
        }
        if (new_cap > rdx) {
            if ((a->alloc & ~1ull) == 0) {
                if (!allow_fail) {
                    fatal_hit = true;
                    throw std::runtime_error("No allocator set in BaseDynamicArray");
                }
                return false;
            }
        }
        return false;
    }

    // Exact model of SpanArenaAlloc (client 0x9e4ed0 / server 0x67de50).
    SpanSlice alloc_slice(uint64_t n) {
        if (n == 0) return {reinterpret_cast<SpanEntry*>(8), 0};
        auto* a = arena();
        const uint64_t needed = a->count + n;
        if (needed > a->cap) {
            // Grow callback doubles capacity and calls set_capacity(newCap, false).
            uint64_t target = std::max<uint64_t>(1, a->cap);
            while (target < needed) target *= 2;
            if (!set_capacity(target, false)) return {nullptr, 0};
        }
        SpanEntry* ptr = a->data + a->count;
        a->count += n;
        return {ptr, n};
    }

    // Exact model of RegisterTemplateInfo span allocation + copy (0x9d2775..0x9d27e5).
    FakeTemplateInfo register_template(uint32_t id, uint32_t tpl_n, uint32_t dyn_n) {
        FakeTemplateInfo info{};
        info.id = id;
        info.template_spans = alloc_slice(tpl_n);
        for (uint32_t i = 0; i < tpl_n; ++i) {
            info.template_spans.ptr[i].type_index = static_cast<uint16_t>((id + i) & 0x3FFu);
            info.template_spans.ptr[i].data_ptr = (static_cast<uintptr_t>(id) << 32) | 0x10000u | i;
        }
        info.dynamic_spans = alloc_slice(dyn_n);
        for (uint32_t i = 0; i < dyn_n; ++i) {
            info.dynamic_spans.ptr[i].type_index = static_cast<uint16_t>((id + 500 + i) & 0x3FFu);
            info.dynamic_spans.ptr[i].data_ptr = (static_cast<uintptr_t>(id) << 32) | 0x20000u | i;
        }
        return info;
    }

    // Exact model of DestroyTemplateStorage (client 0x964730 / server 0x5fd260).
    void destroy_storage() {
        set_capacity(0, false);
        auto* a = arena();
        a->alloc = 0;
        a->grow = 0;
    }
};

Layout make_layout(int64_t inline_cap = 340000, int64_t tmpl_array = 0x280, int64_t span_arena = 0x2155e8) {
    Layout l{};
    l.tmpl_array = tmpl_array;
    l.span_arena = span_arena;
    l.tmplres_comp_count = 0x14;
    l.sarr_count = 8;
    l.sarr_cap = 16;
    l.sarr_grow = 24;
    l.sarr_alloc = 32;
    l.sarr_inline_buf = 40;
    l.entry_shift = 4;
    l.inline_cap = inline_cap;
    l.ts_span_arena = span_arena - tmpl_array;
    l.ts_span_grow = l.ts_span_arena + l.sarr_grow;
    l.ts_span_alloc = l.ts_span_arena + l.sarr_alloc;
    return l;
}

struct CountingAllocator {
    std::atomic<size_t> live_allocs{0};
    std::atomic<size_t> total_allocs{0};
    std::atomic<size_t> live_bytes{0};
    std::atomic<bool> fail_next{false};

    static void* do_alloc(size_t bytes, size_t align, void* user) {
        auto* self = static_cast<CountingAllocator*>(user);
        if (self->fail_next.load(std::memory_order_acquire)) return nullptr;
        void* p = kc::gd::span_arena::default_slab_allocator().alloc(bytes, align, nullptr);
        if (p) {
            assert((reinterpret_cast<uintptr_t>(p) % align) == 0);
            self->live_allocs.fetch_add(1, std::memory_order_relaxed);
            self->total_allocs.fetch_add(1, std::memory_order_relaxed);
            self->live_bytes.fetch_add(bytes, std::memory_order_relaxed);
        }
        return p;
    }

    static void do_free(void* ptr, size_t bytes, size_t align, void* user) {
        auto* self = static_cast<CountingAllocator*>(user);
        assert(ptr != nullptr);
        self->live_allocs.fetch_sub(1, std::memory_order_relaxed);
        self->live_bytes.fetch_sub(bytes, std::memory_order_relaxed);
        kc::gd::span_arena::default_slab_allocator().free(ptr, bytes, align, nullptr);
    }

    SlabAllocator ops() { return {&do_alloc, &do_free, this}; }
};

void verify_all_templates(const std::vector<FakeTemplateInfo>& infos) {
    for (const FakeTemplateInfo& info : infos) {
        for (uint64_t i = 0; i < info.template_spans.count; ++i) {
            const SpanEntry& e = info.template_spans.ptr[i];
            assert(e.type_index == static_cast<uint16_t>((info.id + i) & 0x3FFu));
            assert(e.data_ptr == ((static_cast<uintptr_t>(info.id) << 32) | 0x10000u | i));
        }
        for (uint64_t i = 0; i < info.dynamic_spans.count; ++i) {
            const SpanEntry& e = info.dynamic_spans.ptr[i];
            assert(e.type_index == static_cast<uint16_t>((info.id + 500 + i) & 0x3FFu));
            assert(e.data_ptr == ((static_cast<uintptr_t>(info.id) << 32) | 0x20000u | i));
        }
    }
}

void layout_validation_tests() {
    assert(make_layout(340000).valid());
    assert(make_layout(340, 0x40, 0x100).valid());

    auto bad = make_layout();
    bad.ts_span_arena += 8;
    assert(!bad.valid());

    bad = make_layout();
    bad.ts_span_grow += 8;
    assert(!bad.valid());

    bad = make_layout();
    bad.ts_span_alloc += 8;
    assert(!bad.valid());

    bad = make_layout();
    bad.sarr_alloc = 40;
    assert(!bad.valid());

    bad = make_layout();
    bad.entry_shift = 2;
    assert(!bad.valid());
    bad.entry_shift = 7;
    assert(!bad.valid());

    bad = make_layout();
    bad.inline_cap = 8;
    assert(!bad.valid());
    bad.inline_cap = (1ll << 24) + 1;
    assert(!bad.valid());

    bad = make_layout();
    bad.tmplres_comp_count = 3;
    assert(!bad.valid());

    bad = make_layout();
    bad.span_arena = bad.tmpl_array;
    assert(!bad.valid());
}

void repro_red_and_green_tests() {
    // Scaled model matching #272's ratio (331/340 vanilla + 85 creature templates), plus full 340,000 scale below.
    const Layout l = make_layout(340, 0x40, 0x100);
    FakeWorldStorage world(l);
    uintptr_t storage_ptr = world.base();
    const uintptr_t holder = reinterpret_cast<uintptr_t>(&storage_ptr);

    // 1. Prove RED without the fix: vanilla fills 331 of 340, then the first 12-entry creature hits BaseDynamicArray fatal.
    world.register_template(0, 166, 165);
    assert(world.arena()->count == 331);
    bool threw_base_dynamic_array = false;
    try {
        (void)world.register_template(1, 6, 6);
    } catch (const std::runtime_error& ex) {
        threw_base_dynamic_array = std::string(ex.what()).find("No allocator set in BaseDynamicArray") != std::string::npos;
    }
    assert(threw_base_dynamic_array && world.fatal_hit);

    // 2. Prove GREEN with the fix: 331 vanilla + 85 creatures (21 per 256-entry slab, then one more in a fifth slab).
    world.reset_ctor();
    CountingAllocator ca;
    Manager mgr(l, 256, kc::gd::span_arena::default_memory_ops(), ca.ops());

    std::vector<FakeTemplateInfo> all;
    // Vanilla fits in inline buffer -> zero slabs allocated!
    FakeTemplateResource res{};
    res.comp_count = 166;  // worst-case 332 <= 340
    const EnsureOutcome vanilla_o = mgr.ensure_room(holder, reinterpret_cast<uintptr_t>(&res));
    assert(vanilla_o.result == EnsureResult::OkFast);
    assert(ca.total_allocs.load() == 0);
    all.push_back(world.register_template(0, 166, 165));

    // Add 85 creature templates.
    for (uint32_t i = 1; i <= 85; ++i) {
        res.comp_count = 8;  // worst case 16, actual 6+6=12
        const EnsureOutcome o = mgr.ensure_room(holder, reinterpret_cast<uintptr_t>(&res));
        assert(o.result == EnsureResult::OkFast || o.result == EnsureResult::OkSwitched);
        assert(world.arena()->cap <= static_cast<uint64_t>(l.inline_cap));
        assert(world.arena()->alloc == 0);
        all.push_back(world.register_template(i, 6, 6));
    }
    assert(mgr.stats().active_worlds == 1);
    assert(mgr.stats().live_slabs == 5);
    assert(ca.live_allocs.load() == mgr.stats().live_slabs);

    // Every single TemplateInfo from vanilla (inline) through the last overflow slab must remain 100% intact.
    verify_all_templates(all);

    // World teardown: game's DestroyTemplateStorage resets via inline fast path without freeing Kiln slabs.
    world.destroy_storage();
    assert(!world.game_freed_heap && !world.fatal_hit);
    assert(world.arena()->data == nullptr && world.arena()->count == 0 && world.arena()->cap == 0);

    // Post-dtor releases every Kiln slab cleanly.
    const size_t freed = mgr.release_storage(world.ts_ptr());
    assert(freed == 5);
    assert(ca.live_allocs.load() == 0 && ca.live_bytes.load() == 0);
    assert(mgr.stats().active_worlds == 0 && mgr.stats().live_slabs == 0);

    // World reload at the exact same storage address works cleanly.
    world.reset_ctor();
    all.clear();
    all.push_back(world.register_template(100, 200, 135));
    res.comp_count = 10;
    const EnsureOutcome reload_o = mgr.ensure_room(holder, reinterpret_cast<uintptr_t>(&res));
    assert(reload_o.result == EnsureResult::OkSwitched);
    all.push_back(world.register_template(101, 10, 10));
    verify_all_templates(all);
    world.destroy_storage();
    assert(!world.game_freed_heap && !world.fatal_hit);
    assert(mgr.release_storage(world.ts_ptr()) == 1);
    assert(ca.live_allocs.load() == 0);
}

void full_scale_issue_272_test() {
    // Exact numbers from GitHub #272: inline_cap = 340,000, vanilla = 331,176, +85 creature templates @ 118 entries each
    // (= 10,030 extra -> 341,206 total), plus 460 more creature clones (54,280 entries) up to the 13,000 table cap.
    const Layout l = make_layout(340000, 0x280, 0x2155e8);
    FakeWorldStorage world(l);
    uintptr_t storage_ptr = world.base();
    const uintptr_t holder = reinterpret_cast<uintptr_t>(&storage_ptr);

    CountingAllocator ca;
    Manager mgr(l, Manager::kDefaultSlabCap, kc::gd::span_arena::default_memory_ops(), ca.ops());

    std::vector<FakeTemplateInfo> tracked;
    // Fast-fill vanilla 331,176 entries (keep first and last vanilla templates tracked).
    tracked.push_back(world.register_template(1, 50, 50));
    world.arena()->count = 331176 - 100;
    tracked.push_back(world.register_template(2, 50, 50));
    assert(world.arena()->count == 331176);

    // 85 Beastmaster creature templates + 460 more (= 545, filling nearly the entire remaining 13,000 table).
    FakeTemplateResource res{};
    res.comp_count = 64;  // worst case 128 entries, actual 59 + 59 = 118
    for (uint32_t i = 0; i < 545; ++i) {
        const EnsureOutcome o = mgr.ensure_room(holder, reinterpret_cast<uintptr_t>(&res));
        assert(o.result == EnsureResult::OkFast || o.result == EnsureResult::OkSwitched);
        tracked.push_back(world.register_template(1000 + i, 59, 59));
    }
    assert(mgr.stats().live_slabs == 1);  // 545 * 118 = 64,310; 74 fit inline -> 55,578 entries in one slab.
    assert(world.arena()->cap == 65536 && world.arena()->count == 55578);
    assert(ca.live_bytes.load() == 340000u * sizeof(SpanEntry));  // backs even the old cap during publication
    verify_all_templates(tracked);

    // Simulate heavier components filling the rest. The next ordinary spill only needs the active cap.
    world.arena()->count = world.arena()->cap;
    assert(mgr.ensure_room(holder, reinterpret_cast<uintptr_t>(&res)).result == EnsureResult::OkSwitched);
    assert(ca.live_bytes.load() == (340000u + 65536u) * sizeof(SpanEntry));
    tracked.push_back(world.register_template(2000, 59, 59));
    verify_all_templates(tracked);

    world.destroy_storage();
    assert(!world.game_freed_heap && !world.fatal_hit);
    assert(mgr.release_storage(world.ts_ptr()) == 2);
    assert(ca.live_allocs.load() == 0 && ca.live_bytes.load() == 0);
}

void hosted_concurrent_worlds_test() {
    // Hosted single-player loads server world + client world on two threads concurrently.
    const Layout l = make_layout(200, 0x40, 0x100);
    CountingAllocator ca;
    Manager mgr(l, 128, kc::gd::span_arena::default_memory_ops(), ca.ops());

    auto worker = [&](uint32_t seed) {
        for (int round = 0; round < 3; ++round) {
            FakeWorldStorage w(l);
            uintptr_t sp = w.base();
            const uintptr_t holder = reinterpret_cast<uintptr_t>(&sp);
            std::vector<FakeTemplateInfo> infos;
            FakeTemplateResource res{};
            res.comp_count = 12;
            for (uint32_t i = 0; i < 60; ++i) {
                const EnsureOutcome o = mgr.ensure_room(holder, reinterpret_cast<uintptr_t>(&res));
                assert(o.result == EnsureResult::OkFast || o.result == EnsureResult::OkSwitched);
                infos.push_back(w.register_template(seed * 1000u + static_cast<uint32_t>(round) * 100u + i, 8, 8));
            }
            verify_all_templates(infos);
            w.destroy_storage();
            assert(!w.game_freed_heap && !w.fatal_hit);
            assert(mgr.release_storage(w.ts_ptr()) >= 6);
        }
    };

    std::thread server_thread(worker, 1);
    std::thread client_thread(worker, 2);
    server_thread.join();
    client_thread.join();

    assert(ca.live_allocs.load() == 0 && ca.live_bytes.load() == 0);
    assert(mgr.stats().active_worlds == 0 && mgr.stats().live_slabs == 0);
}

void fail_closed_edge_tests() {
    const Layout l = make_layout(100, 0x40, 0x100);
    FakeWorldStorage w(l);
    uintptr_t sp = w.base();
    const uintptr_t holder = reinterpret_cast<uintptr_t>(&sp);
    CountingAllocator ca;
    Manager mgr(l, 64, kc::gd::span_arena::default_memory_ops(), ca.ops());

    // Exact boundary: cap - count == needed -> stays on fast path without switching.
    FakeTemplateResource res{};
    w.arena()->count = 90;
    res.comp_count = 5;  // needed = 10 == 100 - 90
    assert(mgr.ensure_room(holder, reinterpret_cast<uintptr_t>(&res)).result == EnsureResult::OkFast);
    assert(ca.total_allocs.load() == 0);

    // Zero-component template even when count == cap -> OkFast, 0 allocs.
    w.arena()->count = 100;
    res.comp_count = 0;
    assert(mgr.ensure_room(holder, reinterpret_cast<uintptr_t>(&res)).result == EnsureResult::OkFast);
    assert(ca.total_allocs.load() == 0);

    // Allocator already set (game or another mod handles growth) -> NoOp, untouched.
    w.arena()->alloc = 0x12345679ull;
    res.comp_count = 10;
    assert(mgr.ensure_room(holder, reinterpret_cast<uintptr_t>(&res)).result == EnsureResult::NoOp);
    assert(ca.total_allocs.load() == 0);
    w.arena()->alloc = 0;

    // Foreign relocated buffer -> Refused, untouched.
    SpanEntry foreign_buf[100]{};
    w.arena()->data = foreign_buf;
    assert(mgr.ensure_room(holder, reinterpret_cast<uintptr_t>(&res)).result == EnsureResult::Refused);
    assert(w.arena()->data == foreign_buf);
    assert(mgr.stats().foreign_skips == 1);
    w.arena()->data = w.inline_buf();

    // Oversized single template (2 * comp_count > inline_cap) -> Refused, untouched.
    res.comp_count = 60;  // needed = 120 > 100
    assert(mgr.ensure_room(holder, reinterpret_cast<uintptr_t>(&res)).result == EnsureResult::Refused);
    assert(mgr.stats().invalid_skips == 1);
    assert(ca.total_allocs.load() == 0);

    // OOM -> Refused, arena untouched.
    res.comp_count = 5;
    ca.fail_next.store(true);
    assert(mgr.ensure_room(holder, reinterpret_cast<uintptr_t>(&res)).result == EnsureResult::Refused);
    assert(mgr.stats().oom_failures == 1);
    assert(w.arena()->data == w.inline_buf() && w.arena()->count == 100);
    ca.fail_next.store(false);

    // Write failure -> slab freed immediately, zero leaks.
    MemoryOps fail_write = kc::gd::span_arena::default_memory_ops();
    fail_write.write = [](uintptr_t, const void*, size_t, void*) { return false; };
    Manager mgr_fw(l, 64, fail_write, ca.ops());
    assert(mgr_fw.ensure_room(holder, reinterpret_cast<uintptr_t>(&res)).result == EnsureResult::Refused);
    assert(ca.live_allocs.load() == 0);

    // A guarded copy can fault after writing a prefix. Never free the pointer left in the live arena.
    for (size_t prefix : {sizeof(uintptr_t), 2 * sizeof(uintptr_t)}) {
        fail_write.user = &prefix;
        fail_write.write = [](uintptr_t dst, const void* src, size_t n, void* user) {
            std::memcpy(reinterpret_cast<void*>(dst), src, std::min(n, *static_cast<size_t*>(user)));
            return false;
        };
        Manager partial(l, 64, fail_write, ca.ops());
        assert(partial.ensure_room(holder, reinterpret_cast<uintptr_t>(&res)).result == EnsureResult::Refused);
        assert(w.arena()->data == w.inline_buf() && w.arena()->count == 100 && w.arena()->cap == 100);
        assert(ca.live_allocs.load() == 0 && partial.stats().active_worlds == 0);
    }
    // A failed restore can leave the new pointer with the old count or capacity. The original still runs.
    for (size_t prefix : {8u, 16u, 24u}) {
        w.reset_ctor();
        const auto prior = w.register_template(6, 50, 45);
        fail_write.user = &prefix;
        fail_write.write = [](uintptr_t dst, const void* src, size_t n, void* user) {
            auto& left = *static_cast<size_t*>(user);
            const size_t copied = std::min(n, left);
            std::memcpy(reinterpret_cast<void*>(dst), src, copied);
            left -= copied;
            return left != 0;
        };
        Manager retained(l, 64, fail_write, ca.ops());
        assert(retained.ensure_room(holder, reinterpret_cast<uintptr_t>(&res)).result == EnsureResult::Refused);
        assert(w.arena()->data != w.inline_buf() && ca.live_allocs.load() == 1 && retained.stats().live_slabs == 1);
        assert(ca.live_bytes.load() >= w.arena()->cap * sizeof(SpanEntry));
        const auto after = w.register_template(7, 2, 2);
        // Registration continues after the fault. An arena still pointing at our allocation can spill again.
        w.arena()->count = w.arena()->cap;
        prefix = 32;
        assert(retained.ensure_room(holder, reinterpret_cast<uintptr_t>(&res)).result == EnsureResult::OkSwitched);
        verify_all_templates({prior, after, w.register_template(8, 5, 5)});
        w.destroy_storage();
        assert(retained.release_storage(w.ts_ptr()) == 2 && ca.live_allocs.load() == 0);
    }
    // A rollback must not point back at old spans with count zero. The capacity is writable, the count isn't.
    {
        w.reset_ctor();
        const auto prior = w.register_template(10, 50, 45);
        const uintptr_t cap_at = reinterpret_cast<uintptr_t>(&w.arena()->cap);
        struct Fault { uintptr_t cap; bool restoring; } fault{cap_at, false};
        fail_write.user = &fault;
        fail_write.write = [](uintptr_t dst, const void* src, size_t n, void* user) {
            auto& f = *static_cast<Fault*>(user);
            if (f.restoring && dst == f.cap - sizeof(uint64_t)) return false;
            std::memcpy(reinterpret_cast<void*>(dst), src, n);
            if (!f.restoring && dst == f.cap) { f.restoring = true; return false; }
            return true;
        };
        Manager partial(l, 64, fail_write, ca.ops());
        assert(partial.ensure_room(holder, reinterpret_cast<uintptr_t>(&res)).result == EnsureResult::Refused);
        assert(fault.restoring && w.arena()->data != w.inline_buf() && w.arena()->count == 0);
        verify_all_templates({prior, w.register_template(11, 5, 5)});
        w.destroy_storage();
        assert(partial.release_storage(w.ts_ptr()) == 1 && ca.live_allocs.load() == 0);
    }
}

// ---- Hook installation, original-byte verification and live callback harness (modeled on altar_ui_guard_test.cpp) ----
namespace arm_harness {

using namespace std::literals;

constexpr KilnOwner kOwner = 7;
constexpr uintptr_t kRegAddr = 0x1409d1ed0ull;
constexpr uintptr_t kAllocAddr = 0x1409e4ed0ull;
constexpr uintptr_t kDtorAddr = 0x140964730ull;
constexpr uintptr_t kSetCapAddr = 0x140a05340ull;
constexpr uintptr_t kEpAddr = kSetCapAddr + 0x174;  // matches 0x7f + 0xf5

KilnApi api{};
KilnCapsApi caps{};
KilnHooksApi hooks{};
uint32_t side = KILN_SIDE_CLIENT;
bool have_feature = true;
std::string held, missing, lost_const, report_detail;
uint32_t report_reason = UINT32_MAX;
uint32_t st_dtor = KILN_CODE_ORIGINAL, st_setcap = KILN_CODE_ORIGINAL, st_alloc = KILN_CODE_ORIGINAL, st_reg = KILN_CODE_ORIGINAL;
uint32_t post_dtor = KILN_CODE_MANAGED, post_reg = KILN_CODE_MANAGED, post_setcap = KILN_CODE_ORIGINAL, post_alloc = KILN_CODE_ORIGINAL;
bool fail_dtor_hook = false, fail_reg_hook = false;
int revokes = 0, installs = 0;

KilnTypedFn reg_cb = nullptr;
KilnTypedFn dtor_cb = nullptr;
FakeWorldStorage* active_world = nullptr;

uint8_t dtor_bytes[0x64]{};
uint8_t setcap_bytes[0x80]{};
uint8_t ep_bytes[26]{};
uint8_t alloc_bytes[0xb0]{};
Layout g_layout{};

std::string_view sv(KilnStr s) { return {s.ptr, s.len}; }

void reset_code_bytes(const Layout& l) {
    g_layout = l;
    std::memset(dtor_bytes, 0x90, sizeof dtor_bytes);
    // DestroyTemplateStorage critical checks
    dtor_bytes[0x1e] = 0x45; dtor_bytes[0x1f] = 0x33; dtor_bytes[0x20] = 0xc0;
    dtor_bytes[0x21] = 0x48; dtor_bytes[0x22] = 0x8d; dtor_bytes[0x23] = 0x8f;
    const uint32_t ts_arena = static_cast<uint32_t>(l.ts_span_arena);
    std::memcpy(dtor_bytes + 0x24, &ts_arena, 4);
    dtor_bytes[0x28] = 0x33; dtor_bytes[0x29] = 0xd2;
    dtor_bytes[0x2a] = 0xe8;
    const int32_t call_rel = static_cast<int32_t>(kSetCapAddr - (kDtorAddr + 0x2f));
    std::memcpy(dtor_bytes + 0x2b, &call_rel, 4);
    dtor_bytes[0x36] = 0x48; dtor_bytes[0x37] = 0x89; dtor_bytes[0x38] = 0xb7;
    const uint32_t ts_alloc = static_cast<uint32_t>(l.ts_span_alloc);
    std::memcpy(dtor_bytes + 0x39, &ts_alloc, 4);
    dtor_bytes[0x3d] = 0x48; dtor_bytes[0x3e] = 0x8b; dtor_bytes[0x3f] = 0xcf;
    dtor_bytes[0x40] = 0x48; dtor_bytes[0x41] = 0x89; dtor_bytes[0x42] = 0xb7;
    const uint32_t ts_grow = static_cast<uint32_t>(l.ts_span_grow);
    std::memcpy(dtor_bytes + 0x43, &ts_grow, 4);

    std::memset(setcap_bytes, 0x90, sizeof setcap_bytes);
    setcap_bytes[0x09] = 0x4c; setcap_bytes[0x0a] = 0x8b; setcap_bytes[0x0b] = 0x71; setcap_bytes[0x0c] = static_cast<uint8_t>(l.sarr_cap);
    setcap_bytes[0x0d] = 0x48; setcap_bytes[0x0e] = 0x8b; setcap_bytes[0x0f] = 0xf2;
    setcap_bytes[0x10] = 0x48; setcap_bytes[0x11] = 0x8b; setcap_bytes[0x12] = 0xf9;
    setcap_bytes[0x13] = 0x49; setcap_bytes[0x14] = 0x3b; setcap_bytes[0x15] = 0xd6;
    setcap_bytes[0x16] = 0x75; setcap_bytes[0x17] = 0x0b;
    setcap_bytes[0x2d] = 0x4d; setcap_bytes[0x2e] = 0x85; setcap_bytes[0x2f] = 0xf6;
    setcap_bytes[0x30] = 0x74; setcap_bytes[0x31] = 0x09;
    setcap_bytes[0x32] = 0xf6; setcap_bytes[0x33] = 0x41; setcap_bytes[0x34] = static_cast<uint8_t>(l.sarr_alloc); setcap_bytes[0x35] = 0x01;
    setcap_bytes[0x36] = 0x49; setcap_bytes[0x37] = 0x8b; setcap_bytes[0x38] = 0xd6;
    setcap_bytes[0x39] = 0x74; setcap_bytes[0x3a] = 0x05;
    setcap_bytes[0x3b] = 0xba;
    const uint32_t icap = static_cast<uint32_t>(l.inline_cap);
    std::memcpy(setcap_bytes + 0x3c, &icap, 4);
    setcap_bytes[0x54] = 0x49; setcap_bytes[0x55] = 0x81; setcap_bytes[0x56] = 0xfe;
    std::memcpy(setcap_bytes + 0x57, &icap, 4);
    setcap_bytes[0x5b] = 0x77; setcap_bytes[0x5c] = 0x22;
    setcap_bytes[0x5d] = 0x48; setcap_bytes[0x5e] = 0x3b; setcap_bytes[0x5f] = 0xf2;
    setcap_bytes[0x60] = 0x77; setcap_bytes[0x61] = 0x1d;
    setcap_bytes[0x62] = 0x33; setcap_bytes[0x63] = 0xdb;
    setcap_bytes[0x64] = 0x4c; setcap_bytes[0x65] = 0x89; setcap_bytes[0x66] = 0x79; setcap_bytes[0x67] = static_cast<uint8_t>(l.sarr_count);
    setcap_bytes[0x68] = 0x48; setcap_bytes[0x69] = 0x85; setcap_bytes[0x6a] = 0xf6;
    setcap_bytes[0x6b] = 0x48; setcap_bytes[0x6c] = 0x89; setcap_bytes[0x6d] = 0x71; setcap_bytes[0x6e] = static_cast<uint8_t>(l.sarr_cap);
    setcap_bytes[0x6f] = 0x48; setcap_bytes[0x70] = 0x8d; setcap_bytes[0x71] = 0x41; setcap_bytes[0x72] = static_cast<uint8_t>(l.sarr_inline_buf);
    setcap_bytes[0x73] = 0x48; setcap_bytes[0x74] = 0x0f; setcap_bytes[0x75] = 0x45; setcap_bytes[0x76] = 0xd8;
    setcap_bytes[0x77] = 0x48; setcap_bytes[0x78] = 0x89; setcap_bytes[0x79] = 0x19;
    setcap_bytes[0x7a] = 0xe9;
    const int32_t ep_rel = static_cast<int32_t>(kEpAddr - (kSetCapAddr + 0x7f));
    std::memcpy(setcap_bytes + 0x7b, &ep_rel, 4);

    std::memset(ep_bytes, 0x90, sizeof ep_bytes);
    ep_bytes[0] = 0xb0; ep_bytes[1] = 0x01;
    ep_bytes[25] = 0xc3;

    std::memset(alloc_bytes, 0x90, sizeof alloc_bytes);
    alloc_bytes[0x3d] = 0x48; alloc_bytes[0x3e] = 0x8b; alloc_bytes[0x3f] = 0x51; alloc_bytes[0x40] = static_cast<uint8_t>(l.sarr_count);
    alloc_bytes[0x41] = 0x4c; alloc_bytes[0x42] = 0x8d; alloc_bytes[0x43] = 0x41; alloc_bytes[0x44] = static_cast<uint8_t>(l.sarr_cap);
    alloc_bytes[0x45] = 0x48; alloc_bytes[0x46] = 0x03; alloc_bytes[0x47] = 0xd6;
    alloc_bytes[0x4d] = 0x49; alloc_bytes[0x4e] = 0x3b; alloc_bytes[0x4f] = 0x10;
    alloc_bytes[0x50] = 0x76; alloc_bytes[0x51] = 0x31;
    alloc_bytes[0x83] = 0x48; alloc_bytes[0x84] = 0x8b; alloc_bytes[0x85] = 0x4f; alloc_bytes[0x86] = static_cast<uint8_t>(l.sarr_count);
    alloc_bytes[0x94] = 0x48; alloc_bytes[0x95] = 0xc1; alloc_bytes[0x96] = 0xe1; alloc_bytes[0x97] = static_cast<uint8_t>(l.entry_shift);
    alloc_bytes[0x98] = 0x48; alloc_bytes[0x99] = 0x03; alloc_bytes[0x9a] = 0x0f;
    alloc_bytes[0x9b] = 0x48; alloc_bytes[0x9c] = 0x89; alloc_bytes[0x9d] = 0x47; alloc_bytes[0x9e] = static_cast<uint8_t>(l.sarr_count);
    alloc_bytes[0xaf] = 0xc3;
}

void reset_runtime_state() {
    auto& s = kc::gd::span_arena::state();
    delete s.manager;
    s.manager = nullptr;
    s.reg_hook = 0;
    s.dtor_hook = 0;
    s.has_readonly_layout = false;
    s.warned_refusal.clear();
    kc::gd::span_arena::runtime_bridge().active.store(false, std::memory_order_release);
    kc::gd::span_arena::runtime_bridge().prepare.store(nullptr, std::memory_order_release);
    reg_cb = nullptr;
    dtor_cb = nullptr;
    revokes = 0;
    installs = 0;
}

void setup_api() {
    api.size = sizeof api;
    api.side = [] { return side; };
    api.service = [](KilnStr n, uint32_t) -> const void* {
        if (sv(n) == KILN_CAPS_SERVICE) return &caps;
        if (sv(n) == KILN_HOOKS_SERVICE) return &hooks;
        return nullptr;
    };
    api.feature = [](KilnStr n) { return sv(n) == "gamedata.template_span_layout" && have_feature && held != sv(n); };
    api.symbol = [](KilnStr n, uintptr_t* out) -> KilnResult {
        if (sv(n) == "gamedata/RegisterTemplateInfo") { *out = kRegAddr; return KILN_OK; }
        if (sv(n) == "gamedata/SpanArenaAlloc") { *out = kAllocAddr; return KILN_OK; }
        if (sv(n) == "gamedata/DestroyTemplateStorage") { *out = kDtorAddr; return KILN_OK; }
        if (sv(n) == "gamedata/SpanArenaSetCapacity") { *out = kSetCapAddr; return KILN_OK; }
        return KILN_ERR_NOT_FOUND;
    };
    api.constant = [](KilnStr n, int64_t* out) -> KilnResult {
        if (!lost_const.empty() && sv(n) == lost_const) return KILN_ERR_NOT_FOUND;
        const std::pair<std::string_view, int64_t> rows[] = {
            {"gamedata/tmpl.array", g_layout.tmpl_array},
            {"gamedata/span.arena", g_layout.span_arena},
            {"gamedata/tmplres.comp_count", g_layout.tmplres_comp_count},
            {"gamedata/sarr.count", g_layout.sarr_count},
            {"gamedata/sarr.cap", g_layout.sarr_cap},
            {"gamedata/sarr.grow", g_layout.sarr_grow},
            {"gamedata/sarr.alloc", g_layout.sarr_alloc},
            {"gamedata/sarr.inline_buf", g_layout.sarr_inline_buf},
            {"gamedata/span.entry_shift", g_layout.entry_shift},
            {"gamedata/span.inline_cap", g_layout.inline_cap},
            {"gamedata/ts.span_arena", g_layout.ts_span_arena},
            {"gamedata/ts.span_grow", g_layout.ts_span_grow},
            {"gamedata/ts.span_alloc", g_layout.ts_span_alloc},
        };
        for (const auto& [k, v] : rows)
            if (sv(n) == k) { *out = v; return KILN_OK; }
        return KILN_ERR_NOT_FOUND;
    };
    api.log = [](KilnOwner, int32_t, KilnStr) {};

    caps.header = {sizeof caps, KILN_CAPS_VERSION};
    caps.find = [](KilnStr n, KilnCapRow* row) -> KilnResult {
        if (sv(n) == missing) return KILN_ERR_NOT_FOUND;
        if (sv(n) == held) {
            row->state = KILN_CAP_UNAVAILABLE;
            row->reason = KILN_CAP_REASON_POLICY;
            constexpr auto why = "game test pending: fixture"sv;
            row->text = {why.data(), why.size()};
        } else {
            row->state = KILN_CAP_AVAILABLE;
        }
        return KILN_OK;
    };
    caps.report = [](KilnOwner o, KilnStr n, uint32_t s, uint32_t r, KilnStr why) -> KilnResult {
        assert(o == kOwner && sv(n) == "gamedata.template_span_overflow");
        assert(s == (r == KILN_CAP_REASON_NONE ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE));
        report_reason = r;
        report_detail = std::string(sv(why));
        return KILN_OK;
    };

    hooks.header = {sizeof hooks, KILN_HOOKS_VERSION};
    hooks.read_original = [](uintptr_t at, void* dst, size_t sz) -> KilnResult {
        if (at == kDtorAddr && sz == sizeof dtor_bytes) { std::memcpy(dst, dtor_bytes, sz); return KILN_OK; }
        if (at == kSetCapAddr && sz == sizeof setcap_bytes) { std::memcpy(dst, setcap_bytes, sz); return KILN_OK; }
        if (at == kEpAddr && sz == sizeof ep_bytes) { std::memcpy(dst, ep_bytes, sz); return KILN_OK; }
        if (at == kAllocAddr && sz == sizeof alloc_bytes) { std::memcpy(dst, alloc_bytes, sz); return KILN_OK; }
        return KILN_ERR_NOT_FOUND;
    };
    hooks.code_state = [](uintptr_t at, size_t, uint32_t* st, uint64_t* gen) -> KilnResult {
        *gen = 1;
        if (at == kDtorAddr) *st = dtor_cb ? post_dtor : st_dtor;
        else if (at == kRegAddr) *st = reg_cb ? post_reg : st_reg;
        else if (at == kSetCapAddr) *st = (dtor_cb && reg_cb) ? post_setcap : st_setcap;
        else if (at == kAllocAddr) *st = (dtor_cb && reg_cb) ? post_alloc : st_alloc;
        else return KILN_ERR_NOT_FOUND;
        return KILN_OK;
    };
    hooks.detour_typed_checked = [](KilnOwner o, uintptr_t target, const KilnHookOrder* order, const KilnSig* sig,
                                    KilnTypedFn fn, void*, KilnHandle* out) -> KilnResult {
        assert(o == kOwner && order && sig && fn && out);
        ++installs;
        if (target == kDtorAddr) {
            assert(sig->argc == 1 && sig->ret_kind == KILN_SIG_VOID && order->priority > 0);
            if (fail_dtor_hook) return KILN_HOOKS_ERR_UNCHECKED;
            dtor_cb = fn;
            *out = 101;
            return KILN_OK;
        }
        if (target == kRegAddr) {
            assert(sig->argc == 4 && sig->ret_kind == KILN_SIG_PTR && order->priority < 0);
            if (fail_reg_hook) return KILN_HOOKS_ERR_UNCHECKED;
            reg_cb = fn;
            *out = 102;
            return KILN_OK;
        }
        return KILN_ERR_INVALID_ARGUMENT;
    };
    hooks.revoke = [](KilnHandle h) -> KilnResult {
        if (h == 101) dtor_cb = nullptr;
        if (h == 102) reg_cb = nullptr;
        ++revokes;
        return KILN_OK;
    };
    hooks.call_original_frame = [](KilnCallFrame* frame) -> KilnResult {
        assert(active_world && frame && frame->gpr[0] == active_world->ts_ptr());
        active_world->destroy_storage();
        return KILN_OK;
    };
}

void expect_arm(uint32_t expected) {
    report_reason = UINT32_MAX;
    kc::gd::span_arena::arm(&api, kOwner);
    if (report_reason != expected || report_detail.empty()) {
        std::fprintf(stderr, "expect_arm failed: expected=%u got=%u detail='%s'\n", expected, report_reason,
                     report_detail.c_str());
    }
    assert(report_reason == expected && !report_detail.empty());
}

void run() {
    reset_runtime_state();
    reset_code_bytes(make_layout(200, 0x40, 0x100));
    setup_api();

    // Policy hold and missing capabilities
    for (const char* cap : {"gamedata.template_span_overflow", "gamedata.template_span_layout", "kiln.hooks",
                            "hooks.read_original", "hooks.code_state"}) {
        held = cap;
        expect_arm(KILN_CAP_REASON_POLICY);
        assert(!kc::gd::span_arena::active());
    }
    // Even while held, runtime clones get read-only span headroom refusal!
    {
        FakeWorldStorage w(g_layout);
        uintptr_t sp = w.base();
        w.arena()->count = 195;
        FakeTemplateResource r{};
        r.comp_count = 4;  // needed 8 > 5 free
        std::string err;
        assert(!kc::gd::span_arena::prepare_for_runtime_clone(reinterpret_cast<uintptr_t>(&sp),
                                                              reinterpret_cast<uintptr_t>(&r), &err));
        assert(err.find("template span arena is full") != std::string::npos);
        r.comp_count = 2;  // needed 4 <= 5 free
        assert(kc::gd::span_arena::prepare_for_runtime_clone(reinterpret_cast<uintptr_t>(&sp),
                                                             reinterpret_cast<uintptr_t>(&r), &err));
        w.arena()->count = w.inline_cap;
        w.arena()->cap = w.inline_cap + 4;  // nominal space past the end of the inline buffer
        assert(!kc::gd::span_arena::prepare_for_runtime_clone(reinterpret_cast<uintptr_t>(&sp),
                                                              reinterpret_cast<uintptr_t>(&r), &err));
        w.reset_ctor();
        w.arena()->data = nullptr;
        w.arena()->alloc = 0x1234;  // an external allocator cannot make a null current buffer usable
        assert(!kc::gd::span_arena::prepare_for_runtime_clone(reinterpret_cast<uintptr_t>(&sp),
                                                              reinterpret_cast<uintptr_t>(&r), &err));
        sp = 0;
        assert(!kc::gd::span_arena::prepare_for_runtime_clone(reinterpret_cast<uintptr_t>(&sp),
                                                              reinterpret_cast<uintptr_t>(&r), &err));
    }
    held.clear();

    missing = "hooks.read_original";
    expect_arm(KILN_CAP_REASON_SERVICE_MISSING);
    missing.clear();

    have_feature = false;
    expect_arm(KILN_CAP_REASON_SYMBOL_MISSING);
    // ...and from a fresh process: an unverified layout gives no read-only refusal either (its offsets are not trusted)
    reset_runtime_state();
    expect_arm(KILN_CAP_REASON_SYMBOL_MISSING);
    {
        FakeWorldStorage w(g_layout);
        uintptr_t sp = w.base();
        w.arena()->count = 195;
        FakeTemplateResource r{};
        r.comp_count = 4;
        std::string err;
        assert(kc::gd::span_arena::prepare_for_runtime_clone(reinterpret_cast<uintptr_t>(&sp),
                                                             reinterpret_cast<uintptr_t>(&r), &err));
        assert(err.empty());
    }
    have_feature = true;

    lost_const = "gamedata/span.inline_cap";
    expect_arm(KILN_CAP_REASON_SYMBOL_MISSING);
    lost_const.clear();

    // Original-byte verification rejects tampered bytes
    dtor_bytes[0x24] ^= 1; expect_arm(KILN_CAP_REASON_FAULTED); dtor_bytes[0x24] ^= 1;
    setcap_bytes[0x57] ^= 1; expect_arm(KILN_CAP_REASON_FAULTED); setcap_bytes[0x57] ^= 1;
    ep_bytes[4] = 0xe8; expect_arm(KILN_CAP_REASON_FAULTED); ep_bytes[4] = 0x90;
    alloc_bytes[0x97] ^= 1; expect_arm(KILN_CAP_REASON_FAULTED); alloc_bytes[0x97] ^= 1;

    // Foreign code_state rejects
    st_setcap = KILN_CODE_FOREIGN; expect_arm(KILN_CAP_REASON_FAULTED); st_setcap = KILN_CODE_ORIGINAL;
    st_reg = KILN_CODE_FOREIGN; expect_arm(KILN_CAP_REASON_FAULTED); st_reg = KILN_CODE_ORIGINAL;

    // Second hook failure revokes first hook
    fail_reg_hook = true;
    expect_arm(KILN_CAP_REASON_FAULTED);
    assert(revokes == 1 && !dtor_cb && !reg_cb && !kc::gd::span_arena::active());
    fail_reg_hook = false;

    // Post-install code_state tamper revokes both hooks
    post_setcap = KILN_CODE_FOREIGN;
    expect_arm(KILN_CAP_REASON_FAULTED);
    assert(!dtor_cb && !reg_cb && !kc::gd::span_arena::active());
    post_setcap = KILN_CODE_ORIGINAL;

    // Clean arm on BOTH server and client sides (verify hosted-world & server parity)
    for (uint32_t s : {KILN_SIDE_SERVER, KILN_SIDE_CLIENT}) {
        reset_runtime_state();
        side = s;
        expect_arm(KILN_CAP_REASON_NONE);
        assert(kc::gd::span_arena::active() && dtor_cb && reg_cb);
        // Re-arming is idempotent
        const int before = installs;
        expect_arm(KILN_CAP_REASON_NONE);
        assert(installs == before);

        // Drive the real typed hook callbacks end-to-end across overflow + world destroy!
        FakeWorldStorage w(g_layout);
        active_world = &w;
        uintptr_t sp = w.base();
        const uintptr_t holder = reinterpret_cast<uintptr_t>(&sp);
        std::vector<FakeTemplateInfo> infos;
        FakeTemplateResource res{};
        res.comp_count = 15;
        std::string err;
        w.arena()->data = nullptr;
        assert(!kc::gd::span_arena::prepare_for_runtime_clone(holder, reinterpret_cast<uintptr_t>(&res), &err));
        w.arena()->alloc = 0x1234;
        assert(!kc::gd::span_arena::prepare_for_runtime_clone(holder, reinterpret_cast<uintptr_t>(&res), &err));
        w.reset_ctor();
        for (uint32_t i = 0; i < 40; ++i) {
            KilnCallFrame frame{};
            frame.gpr[0] = holder;
            frame.gpr[1] = reinterpret_cast<uintptr_t>(&res);
            assert(reg_cb(&frame, nullptr) == KILN_TYPED_CONTINUE);
            infos.push_back(w.register_template(i + 1, 10, 10));
        }
        verify_all_templates(infos);
        assert(kc::gd::span_arena::state().manager->stats().live_slabs >= 3);

        // Runtime clone path through prepare_for_runtime_clone also works seamlessly
        assert(kc::gd::span_arena::prepare_for_runtime_clone(holder, reinterpret_cast<uintptr_t>(&res), &err));

        // Trigger DestroyTemplateStorage typed hook
        KilnCallFrame dframe{};
        dframe.gpr[0] = w.ts_ptr();
        // A later link can return KILN_TYPED_SKIP. A successful continuation alone does not prove teardown.
        const auto destroy = hooks.call_original_frame;
        hooks.call_original_frame = [](KilnCallFrame*) -> KilnResult { return KILN_OK; };
        assert(dtor_cb(&dframe, nullptr) == KILN_TYPED_CONTINUE);
        assert(kc::gd::span_arena::state().manager->stats().live_slabs >= 3);
        verify_all_templates(infos);
        hooks.call_original_frame = destroy;
        assert(dtor_cb(&dframe, nullptr) == KILN_TYPED_CONTINUE);
        assert(!w.game_freed_heap && !w.fatal_hit);
        assert(kc::gd::span_arena::state().manager->stats().live_slabs == 0);
        assert(kc::gd::span_arena::state().manager->stats().active_worlds == 0);
        active_world = nullptr;
    }

    reset_runtime_state();
}

}  // namespace arm_harness

}  // namespace

int main() {
    layout_validation_tests();
    repro_red_and_green_tests();
    full_scale_issue_272_test();
    hosted_concurrent_worlds_test();
    fail_closed_edge_tests();
    arm_harness::run();
    std::puts("gamedata_span_arena_test: PASS");
    return 0;
}

// SPDX-License-Identifier: MIT
// Host unit & integration tests (ASan/UBSan + TSan) for startsOnGround:
//   - default mode: ground_start.{h,cpp} + real gamedata_span_arena.cpp RegisterTemplateInfo detour
//   - -DGROUND_START_CLONES_MODE: real gamedata_clones.cpp JSON parsing, registration, export, unload and rollback.
#ifndef GROUND_START_CLONES_MODE

#define __except(x) catch (...)
#include "../ground_start.cpp"
#include "../gamedata_span_arena.cpp"

#include "kiln_game_enum.hpp"

#include <algorithm>
#include <array>
#include <atomic>
#include <cassert>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>
#include <string_view>
#include <thread>
#include <vector>

namespace {

using kc::gd::ground_start::Controller;
using kc::gd::ground_start::Layout;
using kc::gd::ground_start::MemoryOps;
using kc::gd::ground_start::Outcome;
using kc::gd::ground_start::kBlockSize;
using kc::gd::ground_start::kEntryDataOffset;
using kc::gd::ground_start::kEntrySize;

constexpr uint32_t kHashDynamicFlying = 0x3abda023u;
constexpr uint32_t kHashFlying = 0x8f70babcu;

struct SpanEntry {
    uint16_t type_index = 0;
    uint16_t pad[3] = {};
    uintptr_t data_ptr = 0;
};
static_assert(sizeof(SpanEntry) == kEntrySize);
static_assert(offsetof(SpanEntry, data_ptr) == kEntryDataOffset);

struct FakeTemplateInfo {
    uint8_t head[0x78] = {};
    SpanEntry* dyn_data = nullptr;
    uint64_t dyn_count = 0;
    SpanEntry* tpl_data = nullptr;
    uint64_t tpl_count = 0;
};
static_assert(offsetof(FakeTemplateInfo, dyn_data) == 0x78);
static_assert(offsetof(FakeTemplateInfo, dyn_count) == 0x80);

struct FakeComponentMap {
    static constexpr uint64_t kCap = 64;
    alignas(8) uint8_t header[0x58] = {};
    uint64_t bits = 0;
    uint32_t keys[kCap] = {};
    uint16_t values[kCap] = {};
    uint32_t count = 0;

    FakeComponentMap() { sync(); }

    void sync() {
        const uint64_t cap = kCap;
        const uintptr_t b = reinterpret_cast<uintptr_t>(&bits);
        const uintptr_t k = reinterpret_cast<uintptr_t>(keys);
        const uintptr_t v = reinterpret_cast<uintptr_t>(values);
        std::memcpy(header + 8, &b, sizeof b);
        std::memcpy(header + 16, &cap, sizeof cap);
        std::memcpy(header + 40, &k, sizeof k);
        std::memcpy(header + 64, &v, sizeof v);
        std::memcpy(header + 84, &count, sizeof count);
    }

    void put(uint32_t hash, uint16_t idx) {
        uint64_t slot = hash & (kCap - 1);
        for (uint64_t n = 0; n < kCap; ++n) {
            if (((bits >> slot) & 1ull) == 0) {
                bits |= (1ull << slot);
                keys[slot] = hash;
                values[slot] = idx;
                ++count;
                sync();
                return;
            }
            if (keys[slot] == hash) {
                values[slot] = idx;
                sync();
                return;
            }
            slot = (slot + 1) & (kCap - 1);
        }
        assert(false && "FakeComponentMap full");
    }
};

struct FakeWorld {
    alignas(8) uint8_t storage[0x300] = {};
    FakeComponentMap templates_map;
    FakeComponentMap dynamic_map;
    uintptr_t storage_ptr = 0;

    FakeWorld(uint16_t dyn_flying_idx, bool put_dyn = true, bool put_tpl = true, uint16_t tpl_idx_override = UINT16_MAX) {
        if (put_dyn) dynamic_map.put(kHashDynamicFlying, dyn_flying_idx);
        if (put_tpl) templates_map.put(kHashFlying, tpl_idx_override == UINT16_MAX ? dyn_flying_idx : tpl_idx_override);
        std::memcpy(storage + 0x30, templates_map.header, sizeof templates_map.header);
        std::memcpy(storage + 0x88, dynamic_map.header, sizeof dynamic_map.header);
        storage_ptr = reinterpret_cast<uintptr_t>(storage);
    }

    uintptr_t holder() noexcept { return reinterpret_cast<uintptr_t>(&storage_ptr); }
};

std::array<uint8_t, kBlockSize> make_game_default(uint8_t state = 0) {
    // Matches real server-27410843 / client-27410447 DynamicFlying default bytes:
    // state=0 at +0, isFlappingAllowed=1 at +26, fallOnDeath=1 at +27.
    std::array<uint8_t, kBlockSize> b{};
    b[0] = state;
    b[26] = 1;
    b[27] = 1;
    return b;
}

Layout make_layout() {
    Layout l{};
    l.dyn_spans = 0x78;
    l.dyn_span_shift = 4;
    l.reg_components = 0x88;
    l.reg_templates = 0x30;
    l.hm_bits = 8;
    l.hm_cap = 16;
    l.hm_keys = 40;
    l.hm_values = 64;
    l.hm_count = 84;
    l.dynamic_flying_hash = kHashDynamicFlying;
    l.flying_hash = kHashFlying;
    l.dynamic_flying_size = 32;
    l.state_offset = 0;
    l.state_size = 1;
    l.state_none = 0;
    l.state_not_flying = 1;
    return l;
}

struct LogCapture {
    std::mutex mu;
    std::vector<std::string> lines;

    static void record(const char* msg, size_t len, void* user) noexcept {
        auto* self = static_cast<LogCapture*>(user);
        std::lock_guard lock(self->mu);
        self->lines.emplace_back(msg, len);
    }

    size_t count() {
        std::lock_guard lock(mu);
        return lines.size();
    }
};

struct WriteCounter {
    std::atomic<int> writes{0};
    bool fail_write = false;
    uintptr_t bad_read_addr = 0;
    uintptr_t bad_read_end = 0;

    static bool do_read(uintptr_t addr, void* dst, size_t n, void* user) noexcept {
        auto* self = static_cast<WriteCounter*>(user);
        if (!addr || !dst) return false;
        if (self->bad_read_addr && addr < self->bad_read_end && addr + n > self->bad_read_addr) return false;
        std::memcpy(dst, reinterpret_cast<const void*>(addr), n);
        return true;
    }

    static bool do_write(uintptr_t addr, const void* src, size_t n, void* user) noexcept {
        auto* self = static_cast<WriteCounter*>(user);
        if (!addr || !src || n != sizeof(uint64_t) || (addr % alignof(uint64_t)) != 0) return false;
        if (self->fail_write) return false;
        self->writes.fetch_add(1, std::memory_order_relaxed);
        std::memcpy(reinterpret_cast<void*>(addr), src, n);
        return true;
    }

    MemoryOps ops() noexcept { return {&do_read, &do_write, this}; }
};

void test_layout_and_happy_path() {
    std::printf("-- test_layout_and_happy_path\n");
    const Layout l = make_layout();
    assert(l.valid());

    // Wrong size or bad shift fails layout validation.
    auto bad = l;
    bad.dynamic_flying_size = 40;
    assert(!bad.valid());
    bad = l;
    bad.dyn_span_shift = 5;
    assert(!bad.valid());
    bad = l;
    bad.state_size = 4;
    assert(!bad.valid());
    bad = l;
    bad.state_not_flying = bad.state_none;
    assert(!bad.valid());

    LogCapture logs;
    WriteCounter wc;
    Controller ctrl;
    ctrl.configure(l, &LogCapture::record, &logs, wc.ops());
    assert(ctrl.ready());

    const uint8_t guid_marked[16] = {1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16};
    const uint8_t guid_plain[16] = {16, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1};
    assert(!ctrl.wants_guid_ptr(reinterpret_cast<uintptr_t>(guid_marked)));
    assert(ctrl.mark(guid_marked, true));
    assert(ctrl.wants_guid_ptr(reinterpret_cast<uintptr_t>(guid_marked)));
    assert(!ctrl.wants_guid_ptr(reinterpret_cast<uintptr_t>(guid_plain)));

    // World 1: DynamicFlying at type_index 42, surrounded by other components to prove order and length stay.
    FakeWorld world1(42);
    auto def_bytes = make_game_default(0);
    const auto def_snapshot = def_bytes;
    uint8_t other_a[16] = {0xAA};
    uint8_t other_b[16] = {0xBB};
    uint8_t other_c[16] = {0xCC};

    SpanEntry entries[4] = {
        {10, {}, reinterpret_cast<uintptr_t>(other_a)},
        {42, {}, reinterpret_cast<uintptr_t>(def_bytes.data())},
        {55, {}, reinterpret_cast<uintptr_t>(other_b)},
        {99, {}, reinterpret_cast<uintptr_t>(other_c)},
    };
    FakeTemplateInfo info{};
    info.dyn_data = entries;
    info.dyn_count = 4;

    const Outcome r1 = ctrl.apply(world1.holder(), reinterpret_cast<uintptr_t>(&info));
    assert(r1 == Outcome::Applied);
    assert(wc.writes.load() == 1);
    assert(logs.count() == 0);
    assert(info.dyn_count == 4);
    assert(entries[0].type_index == 10 && entries[0].data_ptr == reinterpret_cast<uintptr_t>(other_a));
    assert(entries[1].type_index == 42);
    assert(entries[1].data_ptr != reinterpret_cast<uintptr_t>(def_bytes.data()));
    assert(entries[2].type_index == 55 && entries[2].data_ptr == reinterpret_cast<uintptr_t>(other_b));
    assert(entries[3].type_index == 99 && entries[3].data_ptr == reinterpret_cast<uintptr_t>(other_c));

    // Pointed block differs from game default ONLY in byte 0 (state 0 -> 1); original default is untouched.
    const auto* pointed = reinterpret_cast<const uint8_t*>(entries[1].data_ptr);
    assert(pointed == ctrl.block());
    assert(pointed[0] == 1);
    assert(std::memcmp(pointed + 1, def_snapshot.data() + 1, kBlockSize - 1) == 0);
    assert(def_bytes == def_snapshot);

    // Registered twice: finds its own address there, zero second write, zero log, same block!
    const Outcome r2 = ctrl.apply(world1.holder(), reinterpret_cast<uintptr_t>(&info));
    assert(r2 == Outcome::AlreadyApplied);
    assert(wc.writes.load() == 1);
    assert(logs.count() == 0);
    assert(entries[1].data_ptr == reinterpret_cast<uintptr_t>(pointed));

    // Second world (different component index 77): gets the exact same static 32-byte block.
    FakeWorld world2(77);
    SpanEntry entries2[2] = {
        {77, {}, reinterpret_cast<uintptr_t>(def_bytes.data())},
        {120, {}, reinterpret_cast<uintptr_t>(other_b)},
    };
    FakeTemplateInfo info2{};
    info2.dyn_data = entries2;
    info2.dyn_count = 2;

    const Outcome r3 = ctrl.apply(world2.holder(), reinterpret_cast<uintptr_t>(&info2));
    assert(r3 == Outcome::Applied);
    assert(wc.writes.load() == 2);
    assert(logs.count() == 0);
    assert(entries2[0].data_ptr == reinterpret_cast<uintptr_t>(pointed));
    assert(entries2[1].type_index == 120 && entries2[1].data_ptr == reinterpret_cast<uintptr_t>(other_b));
}

void test_refusals_untouched_and_single_log() {
    std::printf("-- test_refusals_untouched_and_single_log\n");
    const Layout l = make_layout();
    FakeWorld world(42);
    auto def_bytes = make_game_default(0);
    uint8_t other[16] = {0x55};

    // 1. No DynamicFlying entry -> untouched, 1 log line.
    {
        LogCapture logs;
        WriteCounter wc;
        Controller ctrl;
        ctrl.configure(l, &LogCapture::record, &logs, wc.ops());
        SpanEntry entries[2] = {
            {10, {}, reinterpret_cast<uintptr_t>(other)},
            {55, {}, reinterpret_cast<uintptr_t>(other)},
        };
        const SpanEntry before[2] = {entries[0], entries[1]};
        FakeTemplateInfo info{};
        info.dyn_data = entries;
        info.dyn_count = 2;
        assert(ctrl.apply(world.holder(), reinterpret_cast<uintptr_t>(&info)) == Outcome::Refused);
        assert(std::memcmp(entries, before, sizeof entries) == 0);
        assert(wc.writes.load() == 0 && logs.count() == 1);
    }

    // 2. Two DynamicFlying entries -> untouched, 1 log line.
    {
        LogCapture logs;
        WriteCounter wc;
        Controller ctrl;
        ctrl.configure(l, &LogCapture::record, &logs, wc.ops());
        SpanEntry entries[3] = {
            {42, {}, reinterpret_cast<uintptr_t>(def_bytes.data())},
            {55, {}, reinterpret_cast<uintptr_t>(other)},
            {42, {}, reinterpret_cast<uintptr_t>(def_bytes.data())},
        };
        const SpanEntry before[3] = {entries[0], entries[1], entries[2]};
        FakeTemplateInfo info{};
        info.dyn_data = entries;
        info.dyn_count = 3;
        assert(ctrl.apply(world.holder(), reinterpret_cast<uintptr_t>(&info)) == Outcome::Refused);
        assert(std::memcmp(entries, before, sizeof entries) == 0);
        assert(wc.writes.load() == 0 && logs.count() == 1);
    }

    // 3. Another size (DynamicFlying 40 bytes instead of 32) -> untouched, 1 log line.
    {
        LogCapture logs;
        WriteCounter wc;
        Controller ctrl;
        Layout wrong_sz = l;
        wrong_sz.dynamic_flying_size = 40;
        ctrl.configure(wrong_sz, &LogCapture::record, &logs, wc.ops());
        assert(!ctrl.ready());
        SpanEntry entries[1] = {{42, {}, reinterpret_cast<uintptr_t>(def_bytes.data())}};
        const SpanEntry before[1] = {entries[0]};
        FakeTemplateInfo info{};
        info.dyn_data = entries;
        info.dyn_count = 1;
        assert(ctrl.apply(world.holder(), reinterpret_cast<uintptr_t>(&info)) == Outcome::Refused);
        assert(std::memcmp(entries, before, sizeof entries) == 0);
        assert(wc.writes.load() == 0 && logs.count() == 1);
    }

    // 4. State other than 0 (both state=2 Flying and foreign state=1 NotFlying) -> untouched, 1 log line.
    for (uint8_t bad_state : {uint8_t{1}, uint8_t{2}}) {
        LogCapture logs;
        WriteCounter wc;
        Controller ctrl;
        ctrl.configure(l, &LogCapture::record, &logs, wc.ops());
        auto non_zero = make_game_default(bad_state);
        SpanEntry entries[1] = {{42, {}, reinterpret_cast<uintptr_t>(non_zero.data())}};
        const SpanEntry before[1] = {entries[0]};
        FakeTemplateInfo info{};
        info.dyn_data = entries;
        info.dyn_count = 1;
        assert(ctrl.apply(world.holder(), reinterpret_cast<uintptr_t>(&info)) == Outcome::Refused);
        assert(std::memcmp(entries, before, sizeof entries) == 0);
        assert(wc.writes.load() == 0 && logs.count() == 1);
    }

    // 5. Unreadable default payload, unreadable span, unwritable slot -> untouched, 1 log line.
    {
        LogCapture logs;
        WriteCounter wc;
        wc.bad_read_addr = reinterpret_cast<uintptr_t>(def_bytes.data());
        wc.bad_read_end = wc.bad_read_addr + kBlockSize;
        Controller ctrl;
        ctrl.configure(l, &LogCapture::record, &logs, wc.ops());
        SpanEntry entries[1] = {{42, {}, reinterpret_cast<uintptr_t>(def_bytes.data())}};
        const SpanEntry before[1] = {entries[0]};
        FakeTemplateInfo info{};
        info.dyn_data = entries;
        info.dyn_count = 1;
        assert(ctrl.apply(world.holder(), reinterpret_cast<uintptr_t>(&info)) == Outcome::Refused);
        assert(std::memcmp(entries, before, sizeof entries) == 0);
        assert(wc.writes.load() == 0 && logs.count() == 1);
    }
    {
        LogCapture logs;
        WriteCounter wc;
        wc.fail_write = true;
        Controller ctrl;
        ctrl.configure(l, &LogCapture::record, &logs, wc.ops());
        SpanEntry entries[1] = {{42, {}, reinterpret_cast<uintptr_t>(def_bytes.data())}};
        const SpanEntry before[1] = {entries[0]};
        FakeTemplateInfo info{};
        info.dyn_data = entries;
        info.dyn_count = 1;
        assert(ctrl.apply(world.holder(), reinterpret_cast<uintptr_t>(&info)) == Outcome::Refused);
        assert(std::memcmp(entries, before, sizeof entries) == 0);
        assert(wc.writes.load() == 0 && logs.count() == 1);
    }

    // 6. Every other place the checks read is unreadable in turn -> untouched, 1 log line.
    {
        SpanEntry entries[2] = {{10, {}, reinterpret_cast<uintptr_t>(other)}, {42, {}, reinterpret_cast<uintptr_t>(def_bytes.data())}};
        FakeTemplateInfo info{};
        info.dyn_data = entries;
        info.dyn_count = 2;
        const std::pair<uintptr_t, size_t> places[] = {
            {world.holder(), 8},                                                  // the holder
            {world.storage_ptr + 0x88 + 84, 4},                                   // DynamicFlying's map: count
            {world.storage_ptr + 0x88 + 8, 8},                                    // its slots' pointer
            {reinterpret_cast<uintptr_t>(world.dynamic_map.keys), sizeof world.dynamic_map.keys},
            {world.storage_ptr + 0x30 + 84, 4},                                   // Flying's map
            {reinterpret_cast<uintptr_t>(&info) + 0x78, 16},                      // the list's {data, count}
            {reinterpret_cast<uintptr_t>(&entries[1]), sizeof entries[1]},        // the entry itself
        };
        for (const auto& [at, n] : places) {
            LogCapture logs;
            WriteCounter wc;
            wc.bad_read_addr = at;
            wc.bad_read_end = at + n;
            Controller ctrl;
            ctrl.configure(l, &LogCapture::record, &logs, wc.ops());
            assert(ctrl.apply(world.holder(), reinterpret_cast<uintptr_t>(&info)) == Outcome::Refused);
            assert(entries[1].data_ptr == reinterpret_cast<uintptr_t>(def_bytes.data()));
            assert(wc.writes.load() == 0 && logs.count() == 1);
        }
    }

    // 7. The world doesn't know DynamicFlying, or gives it another index than Flying; another default than the first world's.
    {
        FakeWorld no_dynamic(42, false, true), disagree(42, true, true, 43);
        for (FakeWorld* w : {&no_dynamic, &disagree}) {
            LogCapture logs;
            WriteCounter wc;
            Controller ctrl;
            ctrl.configure(l, &LogCapture::record, &logs, wc.ops());
            SpanEntry entries[1] = {{42, {}, reinterpret_cast<uintptr_t>(def_bytes.data())}};
            FakeTemplateInfo info{};
            info.dyn_data = entries;
            info.dyn_count = 1;
            assert(ctrl.apply(w->holder(), reinterpret_cast<uintptr_t>(&info)) == Outcome::Refused);
            assert(wc.writes.load() == 0 && logs.count() == 1);
        }
        LogCapture logs;
        WriteCounter wc;
        Controller ctrl;
        ctrl.configure(l, &LogCapture::record, &logs, wc.ops());
        auto other_default = make_game_default(0);
        other_default[26] = 0;
        SpanEntry first[1] = {{42, {}, reinterpret_cast<uintptr_t>(def_bytes.data())}};
        SpanEntry second[1] = {{42, {}, reinterpret_cast<uintptr_t>(other_default.data())}};
        FakeTemplateInfo info{};
        info.dyn_count = 1;
        info.dyn_data = first;
        assert(ctrl.apply(world.holder(), reinterpret_cast<uintptr_t>(&info)) == Outcome::Applied);
        info.dyn_data = second;
        assert(ctrl.apply(world.holder(), reinterpret_cast<uintptr_t>(&info)) == Outcome::Refused);
        assert(second[0].data_ptr == reinterpret_cast<uintptr_t>(other_default.data()));
        assert(ctrl.block()[26] == 1 && wc.writes.load() == 1 && logs.count() == 1);
    }

    // 8. Multiple distinct failures on ONE Controller emit ONLY ONE line in the log per process!
    {
        LogCapture logs;
        WriteCounter wc;
        Controller ctrl;
        ctrl.configure(l, &LogCapture::record, &logs, wc.ops());

        // Failure A: no entry
        SpanEntry no_entry[1] = {{10, {}, reinterpret_cast<uintptr_t>(other)}};
        FakeTemplateInfo info_a{};
        info_a.dyn_data = no_entry;
        info_a.dyn_count = 1;
        assert(ctrl.apply(world.holder(), reinterpret_cast<uintptr_t>(&info_a)) == Outcome::Refused);

        // Failure B: two entries
        SpanEntry two_entries[2] = {
            {42, {}, reinterpret_cast<uintptr_t>(def_bytes.data())},
            {42, {}, reinterpret_cast<uintptr_t>(def_bytes.data())},
        };
        FakeTemplateInfo info_b{};
        info_b.dyn_data = two_entries;
        info_b.dyn_count = 2;
        assert(ctrl.apply(world.holder(), reinterpret_cast<uintptr_t>(&info_b)) == Outcome::Refused);

        // Failure C: state != 0
        auto st2 = make_game_default(2);
        SpanEntry bad_st[1] = {{42, {}, reinterpret_cast<uintptr_t>(st2.data())}};
        FakeTemplateInfo info_c{};
        info_c.dyn_data = bad_st;
        info_c.dyn_count = 1;
        assert(ctrl.apply(world.holder(), reinterpret_cast<uintptr_t>(&info_c)) == Outcome::Refused);

        // Failure D: null holder / unreadable
        assert(ctrl.apply(0, reinterpret_cast<uintptr_t>(&info_c)) == Outcome::Refused);

        // Failure E: unreadable guid_ptr in wants_guid_ptr returns false without faulting
        {
            uint8_t g[16]{};
            g[0] = 0x55;
            ctrl.mark(g, true);
            WriteCounter fail_guid{};
            fail_guid.bad_read_addr = reinterpret_cast<uintptr_t>(g);
            fail_guid.bad_read_end = reinterpret_cast<uintptr_t>(g) + sizeof g;
            ctrl.configure(make_layout(), &LogCapture::record, &logs, fail_guid.ops());
            assert(!ctrl.wants_guid_ptr(reinterpret_cast<uintptr_t>(g)));
            assert(ctrl.wants_guid(g));
        }

        assert(logs.count() == 1);
        assert(wc.writes.load() == 0);
    }
}

// ---- End-to-end arm() + real gamedata_span_arena.cpp RegisterTemplateInfo detour harness ----
namespace detour_harness {

using namespace std::literals;

constexpr KilnOwner kOwner = 9;
constexpr uintptr_t kRegAddr = 0x14066aec0ull;
constexpr uintptr_t kAllocAddr = 0x14067deb0ull;
constexpr uintptr_t kDtorAddr = 0x1405fd260ull;
constexpr uintptr_t kSetCapAddr = 0x14069f370ull;
constexpr uintptr_t kEpAddr = kSetCapAddr + 0x174;

struct FakeType {
    const char* name = "";
    const char* qname = "";
    uint32_t size = 0;
    uint8_t kind = KILN_TYPE_STRUCT;
    uint32_t hash = 0;
    const KilnType* inner = nullptr;
    std::vector<std::pair<const char*, std::pair<const FakeType*, uint64_t>>> fields;
    std::vector<std::pair<const char*, int64_t>> enums;
};

FakeType ty_flying_state{};
FakeType ty_dynamic_flying{};
FakeType ty_flying{};

KilnApi api{};
KilnCapsApi caps{};
KilnHooksApi hooks{};
KilnTypesApi types{};

bool have_dyn_spans_feat = true;
bool have_types_svc = true;
uint32_t dynamic_flying_size_override = 32;
std::vector<std::string> warn_logs;

kc::gd::span_arena::Layout span_layout{};
uint8_t dtor_bytes[0x64]{};
uint8_t setcap_bytes[0x80]{};
uint8_t ep_bytes[26]{};
uint8_t alloc_bytes[0xb0]{};

KilnTypedFn reg_cb = nullptr;
KilnTypedFn dtor_cb = nullptr;
int call_orig_count = 0;      // how often the game's function ran
bool orig_called = false;     // in this dispatch
bool refuse_call_orig = false;

struct DetourWorld {
    std::vector<uint8_t> raw;
    FakeComponentMap templates_map;
    FakeComponentMap dynamic_map;
    uintptr_t storage_ptr = 0;
    std::array<uint8_t, kBlockSize> game_default = make_game_default(0);
    uint8_t other_data[16] = {0x42};
    std::vector<std::pair<std::array<uint8_t, 16>, FakeTemplateInfo*>> registered;
    std::vector<SpanEntry*> owned_spans;
    std::vector<FakeTemplateInfo*> owned_infos;

    DetourWorld(const kc::gd::span_arena::Layout& l, uint16_t df_idx) {
        const size_t total = static_cast<size_t>(l.span_arena) + static_cast<size_t>(l.sarr_inline_buf) +
                             static_cast<size_t>(l.inline_cap) * sizeof(SpanEntry);
        raw.assign(total, 0);
        dynamic_map.put(kHashDynamicFlying, df_idx);
        templates_map.put(kHashFlying, df_idx);
        std::memcpy(raw.data() + 0x30, templates_map.header, sizeof templates_map.header);
        std::memcpy(raw.data() + 0x88, dynamic_map.header, sizeof dynamic_map.header);
        // Set inline span arena header so span_arena::ensure_room takes fast path.
        uintptr_t inline_buf = reinterpret_cast<uintptr_t>(raw.data() + l.span_arena + l.sarr_inline_buf);
        uint64_t zero = 0, cap = static_cast<uint64_t>(l.inline_cap), grow = 0x140972100ull;
        std::memcpy(raw.data() + l.span_arena + 0, &inline_buf, 8);
        std::memcpy(raw.data() + l.span_arena + 8, &zero, 8);
        std::memcpy(raw.data() + l.span_arena + 16, &cap, 8);
        std::memcpy(raw.data() + l.span_arena + 24, &grow, 8);
        std::memcpy(raw.data() + l.span_arena + 32, &zero, 8);
        storage_ptr = reinterpret_cast<uintptr_t>(raw.data());
        df_index = df_idx;
    }
    ~DetourWorld() {
        for (auto* p : owned_spans) delete[] p;
        for (auto* p : owned_infos) delete p;
    }

    uint16_t df_index = 42;
    uintptr_t holder() noexcept { return reinterpret_cast<uintptr_t>(&storage_ptr); }

    FakeTemplateInfo* register_orig(const uint8_t guid[16]) {
        std::array<uint8_t, 16> k{};
        std::memcpy(k.data(), guid, 16);
        for (const auto& [g, info] : registered)
            if (g == k) return info;  // second registration returns existing TemplateInfo unchanged
        auto* sp = new SpanEntry[3];
        sp[0] = {10, {}, reinterpret_cast<uintptr_t>(other_data)};
        sp[1] = {df_index, {}, reinterpret_cast<uintptr_t>(game_default.data())};
        sp[2] = {90, {}, reinterpret_cast<uintptr_t>(other_data)};
        owned_spans.push_back(sp);
        auto* info = new FakeTemplateInfo{};
        info->dyn_data = sp;
        info->dyn_count = 3;
        owned_infos.push_back(info);
        registered.emplace_back(k, info);
        return info;
    }
};

DetourWorld* active_detour_world = nullptr;

std::string_view sv(KilnStr s) { return {s.ptr, s.len}; }

void run_original(KilnCallFrame* frame) {
    orig_called = true;
    ++call_orig_count;
    assert(active_detour_world && frame && frame->gpr[2]);
    frame->rax = reinterpret_cast<uintptr_t>(
        active_detour_world->register_orig(reinterpret_cast<const uint8_t*>(frame->gpr[2])));
}

// One call of the hooked function, as kiln.hooks runs it: the handler, then the original unless the handler ran it.
FakeTemplateInfo* dispatch(DetourWorld& w, const void* resource, const uint8_t guid[16]) {
    active_detour_world = &w;
    orig_called = false;
    KilnCallFrame f{};
    f.gpr[0] = w.holder();
    f.gpr[1] = reinterpret_cast<uintptr_t>(resource);
    f.gpr[2] = reinterpret_cast<uintptr_t>(guid);
    if (reg_cb(&f, nullptr) != KILN_TYPED_SKIP && !orig_called) run_original(&f);
    return reinterpret_cast<FakeTemplateInfo*>(f.rax);
}

void init_fake_types() {
    ty_flying_state = FakeType{};
    ty_flying_state.name = "FlyingState";
    ty_flying_state.qname = "keen::ecs::FlyingState";
    ty_flying_state.size = 1;
    ty_flying_state.kind = KILN_TYPE_ENUM;
    ty_flying_state.hash = 0x2465d381u;
    ty_flying_state.enums = {{"None", 0}, {"NotFlying", 1}, {"Flying", 2}};

    ty_dynamic_flying = FakeType{};
    ty_dynamic_flying.name = "DynamicFlying";
    ty_dynamic_flying.qname = "keen::ecs::DynamicFlying";
    ty_dynamic_flying.size = dynamic_flying_size_override;
    ty_dynamic_flying.kind = KILN_TYPE_STRUCT;
    ty_dynamic_flying.hash = kHashDynamicFlying;
    ty_dynamic_flying.fields = {{"state", {&ty_flying_state, 0}}};

    ty_flying = FakeType{};
    ty_flying.name = "Flying";
    ty_flying.qname = "keen::ecs::Flying";
    ty_flying.size = 176;
    ty_flying.kind = KILN_TYPE_STRUCT;
    ty_flying.hash = kHashFlying;
}

void init_span_code() {
    span_layout = {};
    span_layout.tmpl_array = 0x100;
    span_layout.span_arena = 0x180;
    span_layout.tmplres_comp_count = 0x14;
    span_layout.sarr_count = 8;
    span_layout.sarr_cap = 16;
    span_layout.sarr_grow = 24;
    span_layout.sarr_alloc = 32;
    span_layout.sarr_inline_buf = 40;
    span_layout.entry_shift = 4;
    span_layout.inline_cap = 200;
    span_layout.ts_span_arena = span_layout.span_arena - span_layout.tmpl_array;
    span_layout.ts_span_grow = span_layout.ts_span_arena + span_layout.sarr_grow;
    span_layout.ts_span_alloc = span_layout.ts_span_arena + span_layout.sarr_alloc;

    std::memset(dtor_bytes, 0x90, sizeof dtor_bytes);
    dtor_bytes[0x1e] = 0x45; dtor_bytes[0x1f] = 0x33; dtor_bytes[0x20] = 0xc0;
    dtor_bytes[0x21] = 0x48; dtor_bytes[0x22] = 0x8d; dtor_bytes[0x23] = 0x8f;
    const uint32_t ts_arena = static_cast<uint32_t>(span_layout.ts_span_arena);
    std::memcpy(dtor_bytes + 0x24, &ts_arena, 4);
    dtor_bytes[0x28] = 0x33; dtor_bytes[0x29] = 0xd2; dtor_bytes[0x2a] = 0xe8;
    const int32_t call_rel = static_cast<int32_t>(kSetCapAddr - (kDtorAddr + 0x2f));
    std::memcpy(dtor_bytes + 0x2b, &call_rel, 4);
    dtor_bytes[0x36] = 0x48; dtor_bytes[0x37] = 0x89; dtor_bytes[0x38] = 0xb7;
    const uint32_t ts_alloc = static_cast<uint32_t>(span_layout.ts_span_alloc);
    std::memcpy(dtor_bytes + 0x39, &ts_alloc, 4);
    dtor_bytes[0x3d] = 0x48; dtor_bytes[0x3e] = 0x8b; dtor_bytes[0x3f] = 0xcf;
    dtor_bytes[0x40] = 0x48; dtor_bytes[0x41] = 0x89; dtor_bytes[0x42] = 0xb7;
    const uint32_t ts_grow = static_cast<uint32_t>(span_layout.ts_span_grow);
    std::memcpy(dtor_bytes + 0x43, &ts_grow, 4);

    std::memset(setcap_bytes, 0x90, sizeof setcap_bytes);
    setcap_bytes[0x09] = 0x4c; setcap_bytes[0x0a] = 0x8b; setcap_bytes[0x0b] = 0x71; setcap_bytes[0x0c] = 16;
    setcap_bytes[0x0d] = 0x48; setcap_bytes[0x0e] = 0x8b; setcap_bytes[0x0f] = 0xf2;
    setcap_bytes[0x10] = 0x48; setcap_bytes[0x11] = 0x8b; setcap_bytes[0x12] = 0xf9;
    setcap_bytes[0x13] = 0x49; setcap_bytes[0x14] = 0x3b; setcap_bytes[0x15] = 0xd6;
    setcap_bytes[0x16] = 0x75; setcap_bytes[0x17] = 0x0b;
    setcap_bytes[0x2d] = 0x4d; setcap_bytes[0x2e] = 0x85; setcap_bytes[0x2f] = 0xf6;
    setcap_bytes[0x30] = 0x74; setcap_bytes[0x31] = 0x09;
    setcap_bytes[0x32] = 0xf6; setcap_bytes[0x33] = 0x41; setcap_bytes[0x34] = 32; setcap_bytes[0x35] = 0x01;
    setcap_bytes[0x36] = 0x49; setcap_bytes[0x37] = 0x8b; setcap_bytes[0x38] = 0xd6;
    setcap_bytes[0x39] = 0x74; setcap_bytes[0x3a] = 0x05; setcap_bytes[0x3b] = 0xba;
    const uint32_t icap = static_cast<uint32_t>(span_layout.inline_cap);
    std::memcpy(setcap_bytes + 0x3c, &icap, 4);
    setcap_bytes[0x54] = 0x49; setcap_bytes[0x55] = 0x81; setcap_bytes[0x56] = 0xfe;
    std::memcpy(setcap_bytes + 0x57, &icap, 4);
    setcap_bytes[0x5b] = 0x77; setcap_bytes[0x5c] = 0x22;
    setcap_bytes[0x5d] = 0x48; setcap_bytes[0x5e] = 0x3b; setcap_bytes[0x5f] = 0xf2;
    setcap_bytes[0x60] = 0x77; setcap_bytes[0x61] = 0x1d;
    setcap_bytes[0x62] = 0x33; setcap_bytes[0x63] = 0xdb;
    setcap_bytes[0x64] = 0x4c; setcap_bytes[0x65] = 0x89; setcap_bytes[0x66] = 0x79; setcap_bytes[0x67] = 8;
    setcap_bytes[0x68] = 0x48; setcap_bytes[0x69] = 0x85; setcap_bytes[0x6a] = 0xf6;
    setcap_bytes[0x6b] = 0x48; setcap_bytes[0x6c] = 0x89; setcap_bytes[0x6d] = 0x71; setcap_bytes[0x6e] = 16;
    setcap_bytes[0x6f] = 0x48; setcap_bytes[0x70] = 0x8d; setcap_bytes[0x71] = 0x41; setcap_bytes[0x72] = 40;
    setcap_bytes[0x73] = 0x48; setcap_bytes[0x74] = 0x0f; setcap_bytes[0x75] = 0x45; setcap_bytes[0x76] = 0xd8;
    setcap_bytes[0x77] = 0x48; setcap_bytes[0x78] = 0x89; setcap_bytes[0x79] = 0x19;
    setcap_bytes[0x7a] = 0xe9;
    const int32_t ep_rel = static_cast<int32_t>(kEpAddr - (kSetCapAddr + 0x7f));
    std::memcpy(setcap_bytes + 0x7b, &ep_rel, 4);

    std::memset(ep_bytes, 0x90, sizeof ep_bytes);
    ep_bytes[0] = 0xb0; ep_bytes[1] = 0x01; ep_bytes[25] = 0xc3;

    std::memset(alloc_bytes, 0x90, sizeof alloc_bytes);
    alloc_bytes[0x3d] = 0x48; alloc_bytes[0x3e] = 0x8b; alloc_bytes[0x3f] = 0x51; alloc_bytes[0x40] = 8;
    alloc_bytes[0x41] = 0x4c; alloc_bytes[0x42] = 0x8d; alloc_bytes[0x43] = 0x41; alloc_bytes[0x44] = 16;
    alloc_bytes[0x45] = 0x48; alloc_bytes[0x46] = 0x03; alloc_bytes[0x47] = 0xd6;
    alloc_bytes[0x4d] = 0x49; alloc_bytes[0x4e] = 0x3b; alloc_bytes[0x4f] = 0x10;
    alloc_bytes[0x50] = 0x76; alloc_bytes[0x51] = 0x31;
    alloc_bytes[0x83] = 0x48; alloc_bytes[0x84] = 0x8b; alloc_bytes[0x85] = 0x4f; alloc_bytes[0x86] = 8;
    alloc_bytes[0x94] = 0x48; alloc_bytes[0x95] = 0xc1; alloc_bytes[0x96] = 0xe1; alloc_bytes[0x97] = 4;
    alloc_bytes[0x98] = 0x48; alloc_bytes[0x99] = 0x03; alloc_bytes[0x9a] = 0x0f;
    alloc_bytes[0x9b] = 0x48; alloc_bytes[0x9c] = 0x89; alloc_bytes[0x9d] = 0x47; alloc_bytes[0x9e] = 8;
    alloc_bytes[0xaf] = 0xc3;
}

void setup_apis() {
    init_fake_types();
    init_span_code();

    types = {};
    types.header = {sizeof types, KILN_TYPES_VERSION};
    types.type_by_name = [](KilnStr n) -> const KilnType* {
        if (sv(n) == "keen::ecs::DynamicFlying") return reinterpret_cast<const KilnType*>(&ty_dynamic_flying);
        if (sv(n) == "keen::ecs::FlyingState") return reinterpret_cast<const KilnType*>(&ty_flying_state);
        if (sv(n) == "keen::ecs::Flying") return reinterpret_cast<const KilnType*>(&ty_flying);
        return nullptr;
    };
    types.type_info = [](const KilnType* ty, KilnTypeInfo* out) -> KilnResult {
        if (!ty || !out || out->size < sizeof(KilnTypeInfo)) return KILN_ERR_INVALID_ARGUMENT;
        const auto* f = reinterpret_cast<const FakeType*>(ty);
        out->name = {f->name, std::strlen(f->name)};
        out->qualified_name = {f->qname, std::strlen(f->qname)};
        out->type_size = f->size;
        out->kind = f->kind;
        out->hash = f->hash;
        out->field_count = f->kind == KILN_TYPE_STRUCT ? static_cast<uint32_t>(f->fields.size())
                                                       : static_cast<uint32_t>(f->enums.size());
        out->inner = f->inner;
        return KILN_OK;
    };
    types.type_field = [](const KilnType* ty, uint32_t idx, KilnTypeField* out) -> KilnResult {
        const auto* f = reinterpret_cast<const FakeType*>(ty);
        if (!f || idx >= f->fields.size()) return KILN_ERR_NOT_FOUND;
        out->name = {f->fields[idx].first, std::strlen(f->fields[idx].first)};
        out->type = reinterpret_cast<const KilnType*>(f->fields[idx].second.first);
        out->offset = f->fields[idx].second.second;
        return KILN_OK;
    };
    types.type_enum = [](const KilnType* ty, uint32_t idx, KilnStr* name, int64_t* value) -> KilnResult {
        const auto* f = reinterpret_cast<const FakeType*>(ty);
        if (!f || idx >= f->enums.size()) return KILN_ERR_NOT_FOUND;
        *name = {f->enums[idx].first, std::strlen(f->enums[idx].first)};
        *value = f->enums[idx].second;
        return KILN_OK;
    };

    caps = {};
    caps.header = {sizeof caps, KILN_CAPS_VERSION};
    caps.find = [](KilnStr, KilnCapRow* row) -> KilnResult {
        row->state = KILN_CAP_AVAILABLE;
        return KILN_OK;
    };
    caps.report = [](KilnOwner, KilnStr, uint32_t, uint32_t, KilnStr) -> KilnResult { return KILN_OK; };

    hooks = {};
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
        if (at == kDtorAddr) *st = dtor_cb ? KILN_CODE_MANAGED : KILN_CODE_ORIGINAL;
        else if (at == kRegAddr) *st = reg_cb ? KILN_CODE_MANAGED : KILN_CODE_ORIGINAL;
        else *st = KILN_CODE_ORIGINAL;
        return KILN_OK;
    };
    hooks.detour_typed_checked = [](KilnOwner, uintptr_t target, const KilnHookOrder*, const KilnSig*,
                                    KilnTypedFn fn, void*, KilnHandle* out) -> KilnResult {
        if (target == kDtorAddr) { dtor_cb = fn; *out = 1; return KILN_OK; }
        if (target == kRegAddr) { reg_cb = fn; *out = 2; return KILN_OK; }
        return KILN_ERR_INVALID_ARGUMENT;
    };
    hooks.revoke = [](KilnHandle) -> KilnResult { return KILN_OK; };
    hooks.call_original_frame = [](KilnCallFrame* frame) -> KilnResult {
        if (refuse_call_orig) return KILN_ERR_INVALID_ARGUMENT;
        if (!orig_called) run_original(frame);  // a second call does nothing (kiln_hooks.h)
        return KILN_OK;
    };

    api = {};
    api.size = sizeof api;
    api.side = [] { return static_cast<uint32_t>(KILN_SIDE_SERVER); };
    api.service = [](KilnStr n, uint32_t) -> const void* {
        if (sv(n) == KILN_CAPS_SERVICE) return &caps;
        if (sv(n) == KILN_HOOKS_SERVICE) return &hooks;
        if (sv(n) == KILN_TYPES_SERVICE && have_types_svc) return &types;
        return nullptr;
    };
    api.feature = [](KilnStr n) {
        if (sv(n) == "gamedata.template_span_layout") return true;
        if (sv(n) == "gamedata.template_dynamic_spans") return have_dyn_spans_feat;
        return false;
    };
    api.symbol = [](KilnStr n, uintptr_t* out) -> KilnResult {
        if (sv(n) == "gamedata/RegisterTemplateInfo") { *out = kRegAddr; return KILN_OK; }
        if (sv(n) == "gamedata/SpanArenaAlloc") { *out = kAllocAddr; return KILN_OK; }
        if (sv(n) == "gamedata/DestroyTemplateStorage") { *out = kDtorAddr; return KILN_OK; }
        if (sv(n) == "gamedata/SpanArenaSetCapacity") { *out = kSetCapAddr; return KILN_OK; }
        return KILN_ERR_NOT_FOUND;
    };
    api.constant = [](KilnStr n, int64_t* out) -> KilnResult {
        const std::pair<std::string_view, int64_t> rows[] = {
            {"gamedata/tmpl.array", span_layout.tmpl_array},
            {"gamedata/span.arena", span_layout.span_arena},
            {"gamedata/tmplres.comp_count", span_layout.tmplres_comp_count},
            {"gamedata/sarr.count", span_layout.sarr_count},
            {"gamedata/sarr.cap", span_layout.sarr_cap},
            {"gamedata/sarr.grow", span_layout.sarr_grow},
            {"gamedata/sarr.alloc", span_layout.sarr_alloc},
            {"gamedata/sarr.inline_buf", span_layout.sarr_inline_buf},
            {"gamedata/span.entry_shift", span_layout.entry_shift},
            {"gamedata/span.inline_cap", span_layout.inline_cap},
            {"gamedata/ts.span_arena", span_layout.ts_span_arena},
            {"gamedata/ts.span_grow", span_layout.ts_span_grow},
            {"gamedata/ts.span_alloc", span_layout.ts_span_alloc},
            {"gamedata/tmplinfo.dyn_spans", 0x78},
            {"gamedata/tmplinfo.dyn_span_shift", 4},
            {"world/registry.components", 0x88},
            {"world/registry.templates", 0x30},
            {"content/hmap.bits", 8},
            {"content/hmap.capacity", 16},
            {"content/hmap.keys", 40},
            {"content/hmap.values", 64},
            {"content/hmap.count", 84},
        };
        for (const auto& [k, v] : rows)
            if (sv(n) == k) { *out = v; return KILN_OK; }
        return KILN_ERR_NOT_FOUND;
    };
    api.log = [](KilnOwner, int32_t level, KilnStr msg) {
        if (level == KILN_LOG_WARN) warn_logs.emplace_back(msg.ptr, msg.len);
    };
}

void reset_detour() {
    auto& s = kc::gd::span_arena::state();
    delete s.manager;
    s.manager = nullptr;
    s.reg_hook = 0;
    s.dtor_hook = 0;
    s.has_readonly_layout = false;
    s.warned_refusal.clear();
    kc::gd::span_arena::runtime_bridge().active.store(false, std::memory_order_release);
    kc::gd::span_arena::runtime_bridge().prepare.store(nullptr, std::memory_order_release);
    kc::gd::ground_start::global().reset_for_test();
    reg_cb = nullptr;
    dtor_cb = nullptr;
    call_orig_count = 0;
    refuse_call_orig = false;
    warn_logs.clear();
}

void run_detour_tests() {
    std::printf("-- test_detour_end_to_end_and_second_world\n");
    reset_detour();
    have_dyn_spans_feat = true;
    have_types_svc = true;
    dynamic_flying_size_override = 32;
    setup_apis();

    kc::gd::span_arena::arm(&api, kOwner);
    assert(kc::gd::span_arena::active() && reg_cb != nullptr);
    assert(kc::gd::ground_start::global().ready());

    const uint8_t guid_marked[16] = {0x11, 0x22, 0x33, 0x44, 0, 0, 0x40, 0, 0x80, 0, 0, 0, 0, 0, 0, 1};
    const uint8_t guid_stock[16] = {0x99, 0x88, 0x77, 0x66, 0, 0, 0x40, 0, 0x80, 0, 0, 0, 0, 0, 0, 2};
    assert(kc::gd::ground_start::mark(guid_marked, true));

    // World 1 (server)
    DetourWorld w1(span_layout, 42);
    uint8_t fake_tmpl_res[32]{};
    const uint32_t comp_cnt = 4;
    std::memcpy(fake_tmpl_res + 0x14, &comp_cnt, 4);

    // 1. Stock template: the game's function runs once, and its list stays as the game made it.
    {
        const auto* info = dispatch(w1, fake_tmpl_res, guid_stock);
        assert(call_orig_count == 1 && info);
        assert(info->dyn_data[1].data_ptr == reinterpret_cast<uintptr_t>(w1.game_default.data()));
        assert(w1.game_default[0] == 0);
    }

    // 2. Marked template: the game's function runs once too, and entry 1 points at the static 32-byte block with state=1.
    uintptr_t first_block = 0;
    {
        const auto* info = dispatch(w1, fake_tmpl_res, guid_marked);
        assert(call_orig_count == 2 && info);
        assert(info->dyn_count == 3);
        assert(info->dyn_data[0].type_index == 10 && info->dyn_data[2].type_index == 90);
        assert(info->dyn_data[1].type_index == 42);
        first_block = info->dyn_data[1].data_ptr;
        assert(first_block != reinterpret_cast<uintptr_t>(w1.game_default.data()));
        const auto* b = reinterpret_cast<const uint8_t*>(first_block);
        assert(b[0] == 1 && b[26] == 1 && b[27] == 1);
        assert(w1.game_default[0] == 0);
        assert(warn_logs.empty());
    }

    // 3. Second registration in World 1: same TemplateInfo returned, same block, zero warnings.
    {
        const auto* info = dispatch(w1, fake_tmpl_res, guid_marked);
        assert(call_orig_count == 3 && info);
        assert(info->dyn_data[1].data_ptr == first_block);
        assert(warn_logs.empty());
    }

    // 4. Second world (e.g. client world / next world in same process) registering served clone by itself!
    {
        DetourWorld w2(span_layout, 83);
        const auto* info2 = dispatch(w2, fake_tmpl_res, guid_marked);
        assert(call_orig_count == 4 && info2);
        assert(info2->dyn_data[1].type_index == 83);
        assert(info2->dyn_data[1].data_ptr == first_block);
        assert(warn_logs.empty());

        // kiln.hooks refuses the frame: the game's function still runs once, and nothing is written.
        const uint8_t guid_refused[16] = {0x11, 0x22, 0x33, 0x44, 0, 0, 0x40, 0, 0x80, 0, 0, 0, 0, 0, 0, 3};
        assert(kc::gd::ground_start::mark(guid_refused, true));
        refuse_call_orig = true;
        const auto* info3 = dispatch(w2, fake_tmpl_res, guid_refused);
        refuse_call_orig = false;
        assert(call_orig_count == 5 && info3);
        assert(info3->dyn_data[1].data_ptr == reinterpret_cast<uintptr_t>(w2.game_default.data()));
    }

    // 5. Missing feature / wrong DynamicFlying size in arm(): fails closed, untouched, 1 warning per process.
    for (int mode = 0; mode < 2; ++mode) {
        reset_detour();
        have_dyn_spans_feat = (mode != 0);
        dynamic_flying_size_override = (mode == 1) ? 40u : 32u;
        setup_apis();
        kc::gd::span_arena::arm(&api, kOwner);
        assert(!kc::gd::ground_start::global().ready());
        assert(kc::gd::ground_start::mark(guid_marked, true));

        DetourWorld w3(span_layout, 42);
        for (int attempt = 0; attempt < 3; ++attempt) {
            const auto* info3 = dispatch(w3, fake_tmpl_res, guid_marked);
            assert(info3->dyn_data[1].data_ptr == reinterpret_cast<uintptr_t>(w3.game_default.data()));
        }
        assert(warn_logs.size() == 1);
    }

    active_detour_world = nullptr;
    reset_detour();
}

}  // namespace detour_harness

void test_concurrent_worlds_tsan() {
    std::printf("-- test_concurrent_worlds_tsan\n");
    LogCapture logs;
    Controller ctrl;
    ctrl.configure(make_layout(), &LogCapture::record, &logs);

    uint8_t base_guid[16] = {0x50, 0, 0, 0, 0, 0, 0x40, 0, 0x80, 0, 0, 0, 0, 0, 0, 0};
    for (int i = 0; i < 8; ++i) {
        base_guid[15] = static_cast<uint8_t>(i + 1);
        assert(ctrl.mark(base_guid, true));
    }

    auto world_worker = [&](uint16_t df_idx) {
        FakeWorld w(df_idx);
        auto def = make_game_default(0);
        uint8_t other[16] = {0x77};
        for (int iter = 0; iter < 50; ++iter) {
            uint8_t g[16];
            std::memcpy(g, base_guid, 16);
            g[15] = static_cast<uint8_t>((iter % 16) + 1);
            SpanEntry entries[2] = {
                {11, {}, reinterpret_cast<uintptr_t>(other)},
                {df_idx, {}, reinterpret_cast<uintptr_t>(def.data())},
            };
            FakeTemplateInfo info{};
            info.dyn_data = entries;
            info.dyn_count = 2;
            if (ctrl.wants_guid_ptr(reinterpret_cast<uintptr_t>(g))) {
                const Outcome o = ctrl.apply(w.holder(), reinterpret_cast<uintptr_t>(&info));
                assert(o == Outcome::Applied);
                const auto* b = reinterpret_cast<const uint8_t*>(entries[1].data_ptr);
                assert(b[0] == 1 && b[26] == 1 && b[27] == 1);
            }
        }
    };

    std::thread t1(world_worker, 42);
    std::thread t2(world_worker, 79);
    std::thread t3([&] {
        uint8_t g[16];
        std::memcpy(g, base_guid, 16);
        for (int i = 20; i < 60; ++i) {
            g[15] = static_cast<uint8_t>(i);
            ctrl.mark(g, true);
        }
    });
    t1.join();
    t2.join();
    t3.join();
    assert(logs.count() == 0);
}

}  // namespace

int main() {
    test_layout_and_happy_path();
    test_refusals_untouched_and_single_log();
    detour_harness::run_detour_tests();
    test_concurrent_worlds_tsan();
    std::puts("ground_start_test (unit+detour): PASS");
    return 0;
}

#else  // GROUND_START_CLONES_MODE: real gamedata_clones.cpp JSON parsing, export, unload and rollback

#include <windows.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <cassert>
#include <cctype>
#include <chrono>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "../gamedata.h"
#include "../ground_start.h"
#include "services/kiln_capacity_util.hpp"
#undef __try
#define __try if (true)
#define __except(x) else if (false)
inline long long _InterlockedOr64(volatile long long* p, long long v) {
    auto old = *p;
    *p = old | v;
    return old;
}
inline long long _InterlockedExchange64(volatile long long* p, long long v) {
    auto old = *p;
    *p = v;
    return old;
}
#include "../gamedata_clones.cpp"

namespace fake {
using namespace kc::gd;

constexpr uint32_t kHashDynamicFlying = 0x3abda023u;
constexpr uint32_t kHashFlying = 0x8f70babcu;

struct SpanEntry {
    uint16_t type_index = 0;
    uint16_t pad[3] = {};
    uintptr_t data_ptr = 0;
};
struct FakeTemplateInfo {
    uint8_t head[0x78] = {};
    SpanEntry* dyn_data = nullptr;
    uint64_t dyn_count = 0;
};
struct FakeComponentMap {
    static constexpr uint64_t kCap = 64;
    alignas(8) uint8_t header[0x58] = {};
    uint64_t bits = 0;
    uint32_t keys[kCap] = {};
    uint16_t values[kCap] = {};
    uint32_t count = 0;
    FakeComponentMap() { sync(); }
    void sync() {
        const uint64_t cap = kCap;
        const uintptr_t b = reinterpret_cast<uintptr_t>(&bits);
        const uintptr_t k = reinterpret_cast<uintptr_t>(keys);
        const uintptr_t v = reinterpret_cast<uintptr_t>(values);
        std::memcpy(header + 8, &b, sizeof b);
        std::memcpy(header + 16, &cap, sizeof cap);
        std::memcpy(header + 40, &k, sizeof k);
        std::memcpy(header + 64, &v, sizeof v);
        std::memcpy(header + 84, &count, sizeof count);
    }
    void put(uint32_t hash, uint16_t idx) {
        uint64_t slot = hash & (kCap - 1);
        while ((bits >> slot) & 1ull) slot = (slot + 1) & (kCap - 1);
        bits |= (1ull << slot);
        keys[slot] = hash;
        values[slot] = idx;
        ++count;
        sync();
    }
};

struct WorldStorage {
    alignas(8) uint8_t raw[0x300] = {};
    FakeComponentMap tpl_map;
    FakeComponentMap dyn_map;
    uint64_t t_count = 10;
    uint64_t t_cap = 1000;
    std::array<uint8_t, 32> game_default{};
    uint8_t other_data[16] = {0x33};
    std::map<std::array<uint8_t, 16>, std::unique_ptr<FakeTemplateInfo>> infos;
    std::vector<std::unique_ptr<SpanEntry[]>> spans;

    WorldStorage() {
        game_default[0] = 0;
        game_default[26] = 1;
        game_default[27] = 1;
        dyn_map.put(kHashDynamicFlying, 42);
        tpl_map.put(kHashFlying, 42);
        std::memcpy(raw + 0x30, tpl_map.header, sizeof tpl_map.header);
        std::memcpy(raw + 0x88, dyn_map.header, sizeof dyn_map.header);
        // Template array count (+8) and cap (+16) at tmpl.array = 0x100
        std::memcpy(raw + 0x108, &t_count, 8);
        std::memcpy(raw + 0x110, &t_cap, 8);
    }
};

WorldStorage* g_world_storage = nullptr;
uintptr_t g_world_storage_ptr = 0;
uintptr_t g_world_ptr = 0;
bool g_detour = true;  // the RegisterTemplateInfo hook is in
std::map<std::pair<std::array<uint8_t, 16>, uint32_t>, std::vector<uint8_t>> game_res;
std::map<std::pair<std::array<uint8_t, 16>, uint32_t>, std::unique_ptr<std::vector<uint8_t>>> served_res;
std::map<KilnOwner, std::string> labels = {{1, "kiln"}, {2, "gamedata definitions"}, {10, "pack mod_fly"}, {11, "mod mod_fly"}};

TType t_template, t_perk;

// Simulates the game's RegisterTemplateInfo + the span_arena detour calling ground_start right after!
uintptr_t __fastcall fake_register_with_detour(uintptr_t holder, const void*, const uint8_t* guid, uint8_t) {
    assert(g_world_storage != nullptr);
    std::array<uint8_t, 16> g{};
    std::memcpy(g.data(), guid, 16);
    FakeTemplateInfo* info = nullptr;
    auto it = g_world_storage->infos.find(g);
    if (it != g_world_storage->infos.end()) {
        info = it->second.get();
    } else {
        auto sp = std::make_unique<SpanEntry[]>(2);
        sp[0] = {10, {}, reinterpret_cast<uintptr_t>(g_world_storage->other_data)};
        sp[1] = {42, {}, reinterpret_cast<uintptr_t>(g_world_storage->game_default.data())};
        auto ti = std::make_unique<FakeTemplateInfo>();
        ti->dyn_data = sp.get();
        ti->dyn_count = 2;
        info = ti.get();
        g_world_storage->spans.push_back(std::move(sp));
        g_world_storage->infos.emplace(g, std::move(ti));
        ++g_world_storage->t_count;
        std::memcpy(g_world_storage->raw + 0x108, &g_world_storage->t_count, 8);
    }
    if (g_detour && kc::gd::ground_start::wants_guid_ptr(reinterpret_cast<uintptr_t>(guid))) {
        kc::gd::ground_start::after_register(holder, reinterpret_cast<uintptr_t>(info));
    }
    return reinterpret_cast<uintptr_t>(info);
}

KilnResult KILN_CALL assets_put(KilnOwner, const KilnAssetKey* key, const void* data, size_t size, uint32_t) {
    std::array<uint8_t, 16> g{};
    std::memcpy(g.data(), key->guid, 16);
    auto buf = std::make_unique<std::vector<uint8_t>>(size);
    std::memcpy(buf->data(), data, size);
    served_res[{g, key->type}] = std::move(buf);
    return KILN_OK;
}
KilnResult KILN_CALL assets_data(const KilnAssetKey* key, const void** data, size_t* size) {
    std::array<uint8_t, 16> g{};
    std::memcpy(g.data(), key->guid, 16);
    auto it = served_res.find({g, key->type});
    if (it == served_res.end()) return KILN_ERR_NOT_FOUND;
    if (data) *data = it->second->data();
    if (size) *size = it->second->size();
    return KILN_OK;
}
KilnAssetsApi assets = [] {
    KilnAssetsApi a{};
    a.header.size = sizeof a;
    a.resource_put = &assets_put;
    a.resource_data = &assets_data;
    return a;
}();
KilnHooksApi hooks = [] {
    KilnHooksApi h{};
    h.header = {sizeof h, KILN_HOOKS_VERSION};
    h.call_with_frame = [](uintptr_t fn, KilnCallFrame* f, uint32_t) -> KilnResult {
        using Fn = uintptr_t(__fastcall*)(uintptr_t, const void*, const uint8_t*, uint8_t);
        f->rax = reinterpret_cast<Fn>(fn)(f->gpr[0], reinterpret_cast<const void*>(f->gpr[1]),
                                          reinterpret_cast<const uint8_t*>(f->gpr[2]), static_cast<uint8_t>(f->gpr[3]));
        return KILN_OK;
    };
    return h;
}();

// The world the process has now (nullptr: none).
void enter(WorldStorage* w) {
    g_world_storage = w;
    g_world_storage_ptr = w ? reinterpret_cast<uintptr_t>(w->raw) : 0;
    g_world_ptr = w ? reinterpret_cast<uintptr_t>(&g_world_storage_ptr) : 0;
}

}  // namespace fake

namespace kc {
KilnOwner g_owner = 1;
Engine E{};
StoreMutex g_sm;
StoreMutex& store_mutex() { return g_sm; }
void StoreMutex::lock() { m_.lock(); }
void StoreMutex::unlock() { m_.unlock(); }
bool StoreMutex::try_lock() { return m_.try_lock(); }
StoreLeafPuts::StoreLeafPuts() {}
StoreLeafPuts::~StoreLeafPuts() {}
PhaseTimer::PhaseTimer(Phase) {}
PhaseTimer::~PhaseTimer() {}
LayerModScope::LayerModScope(const std::string&) {}
LayerModScope::~LayerModScope() {}

KilnApi g_fake_api = [] {
    KilnApi a{};
    a.size = sizeof a;
    a.side = [] { return static_cast<uint32_t>(KILN_SIDE_SERVER); };
    a.world = [](uint32_t k) { return k == KILN_WORLD_SERVER ? fake::g_world_ptr : uintptr_t{0}; };
    a.on_world_thread = [](uint32_t) { return true; };
    a.owner_create = [](KilnStr) -> KilnOwner { return 2; };
    a.feature = [](KilnStr n) { return std::string_view(n.ptr, n.len) == "gamedata.template_clones"; };
    a.symbol = [](KilnStr n, uintptr_t* out) -> KilnResult {
        if (std::string_view(n.ptr, n.len) == "gamedata/RegisterTemplateInfo") {
            *out = reinterpret_cast<uintptr_t>(&fake::fake_register_with_detour);
            return KILN_OK;
        }
        return KILN_ERR_NOT_FOUND;
    };
    a.constant = [](KilnStr n, int64_t* out) -> KilnResult {
        const std::string_view s(n.ptr, n.len);
        if (s == "world.storage") { *out = 0; return KILN_OK; }
        if (s == "gamedata/tmpl.array") { *out = 0x100; return KILN_OK; }
        if (s == "gamedata/tarr.count") { *out = 8; return KILN_OK; }
        if (s == "gamedata/tarr.cap") { *out = 16; return KILN_OK; }
        return KILN_ERR_NOT_FOUND;
    };
    a.service = [](KilnStr n, uint32_t) -> const void* {
        if (std::string_view(n.ptr, n.len) == KILN_HOOKS_SERVICE) return &fake::hooks;
        return nullptr;
    };
    a.log = [](KilnOwner, int32_t, KilnStr) {};
    return a;
}();
const KilnApi* g_api = &g_fake_api;
const KilnAssetsApi* assets_api() { return &fake::assets; }
uintptr_t active_world() { return fake::g_world_ptr; }
uint32_t active_kind() { return KILN_WORLD_SERVER; }
bool rd(uintptr_t p, void* out, size_t n) {
    if (!p) return false;
    std::memcpy(out, reinterpret_cast<const void*>(p), n);
    return true;
}
uint32_t fnv1a(const void* p, size_t n) {
    uint32_t h = 2166136261u;
    for (size_t i = 0; i < n; ++i) h = (h ^ static_cast<const uint8_t*>(p)[i]) * 16777619u;
    return h;
}
bool guid_parse(const std::string& s, uint8_t out[16]) {
    std::string hex;
    for (char c : s) if (c != '-') hex += c;
    if (hex.size() != 32) return false;
    for (int i = 0; i < 16; ++i) out[i] = static_cast<uint8_t>(std::strtoul(hex.substr(i * 2, 2).c_str(), nullptr, 16));
    return true;
}
std::string guid_text(const uint8_t* g) {
    char b[40];
    std::snprintf(b, sizeof b, "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x",
                  g[0], g[1], g[2], g[3], g[4], g[5], g[6], g[7], g[8], g[9], g[10], g[11], g[12], g[13], g[14], g[15]);
    return b;
}
std::string owner_label(KilnOwner o) {
    auto it = fake::labels.find(o);
    return it == fake::labels.end() ? "kiln" : it->second;
}
void set_owner_label(KilnOwner o, const std::string& l) { fake::labels[o] = l; }
void logf(int, const char*, ...) {}
bool map_read(uintptr_t, std::vector<uint32_t>*, std::vector<uint64_t>*) { return false; }
std::string data_dir() { return "/nonexistent/kiln/data"; }
uint64_t store_failed_flush_revision() { return 0; }
bool store_drop(KilnOwner, uintptr_t) { return false; }
size_t store_flush(std::string*) { return 0; }
void store_for_each(const std::function<void(uintptr_t, const Slot&)>&) {}
void store_originals(uintptr_t, size_t, uint8_t*) {}
void near_alloc_add(uintptr_t, size_t) {}
void* near_alloc(uintptr_t, size_t) { return nullptr; }
Registry g_items_reg;
Registry& reg(uint32_t) { return g_items_reg; }
const Entry* Registry::lookup(const std::string&) const { return nullptr; }
const Field* Schema::find(const std::string&) const { return nullptr; }
extern "C" void kc_nc_set_texts(uint32_t, const char*, size_t) {}
extern "C" void kc_nc_set_text_fallback(uint32_t, uint32_t) {}
std::string lower(std::string s) {
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}

namespace gd {
GRegistry g_regs[9];
GRegistry& greg(uint32_t s) { return g_regs[s < 9 ? s : 0]; }
void GRegistry::add(GEntry e) {
    const uint32_t idx = static_cast<uint32_t>(entries.size());
    by_id[e.id] = idx;
    by_name[e.name] = idx;
    by_lower[lower(e.name)] = idx;
    entries.push_back(std::move(e));
}
void GRegistry::rename(uint32_t id, const std::string& name) {
    auto it = by_id.find(id);
    if (it != by_id.end()) entries[it->second].name = name;
}
const GEntry* GRegistry::get(uint32_t id) const {
    auto it = by_id.find(id);
    return it == by_id.end() ? nullptr : &entries[it->second];
}
const GEntry* GRegistry::lookup(const std::string& k) const {
    auto it = by_name.find(k);
    if (it != by_name.end()) return &entries[it->second];
    auto il = by_lower.find(lower(k));
    return il == by_lower.end() ? nullptr : &entries[il->second];
}
const char* section_name(uint32_t s) {
    if (s == KILN_GD_TEMPLATES) return "templates";
    if (s == KILN_GD_PERKS) return "perks";
    return "other";
}
bool res_ready() { return true; }
uintptr_t res_data(const uint8_t guid[16], uint32_t type, uint64_t* size) {
    std::array<uint8_t, 16> g{};
    std::memcpy(g.data(), guid, 16);
    if (auto it = fake::served_res.find({g, type}); it != fake::served_res.end()) {
        if (size) *size = it->second->size();
        return reinterpret_cast<uintptr_t>(it->second->data());
    }
    if (auto it = fake::game_res.find({g, type}); it != fake::game_res.end()) {
        if (size) *size = it->second.size();
        return reinterpret_cast<uintptr_t>(it->second.data());
    }
    return 0;
}
const TType* type_named(const std::string&) { return nullptr; }
const TType* type_hash(uint32_t) { return nullptr; }
const TType* TType::resolved() const { return this; }
const TType* TType::inner() const { return nullptr; }
const TType* TField::type() const { return reinterpret_cast<const TType*>(type_rec); }
const TField* TType::field(const std::string&) const { return nullptr; }
bool blob_array(uintptr_t, uintptr_t*, uint32_t*) { return false; }
bool blob_variant(uintptr_t, uint32_t*, uintptr_t*, uint32_t*) { return false; }
bool resolve(Root, Node, const std::string&, std::vector<Resolved>*, std::string*, bool*) { return false; }
uint32_t apply_value(KilnOwner, uint64_t, uint32_t, const GEntry&, const std::string&, const gjson&, const std::string&,
                     std::vector<std::string>*) { return 0; }
void forget_added(KilnOwner, uintptr_t) {}
void after_changes() {}
void sync_template_fields(const GEntry&, gjson&, const std::string&) {}
void sequence_clone_entries(GRegistry&, const uint8_t[16], const std::string&, uintptr_t, uint32_t, size_t) {}
bool boot_copy_components(const TType*, const std::vector<CopySource>&, std::vector<uint8_t>*, size_t*, std::string*, size_t) {
    return true;
}
}  // namespace gd
}  // namespace kc

int main() {
    std::printf("-- test_clones_starts_on_ground_json_and_lifecycle\n");
    fake::WorldStorage ws;
    fake::enter(&ws);

    // Configure global ground_start controller.
    kc::gd::ground_start::Layout gl{};
    gl.dyn_spans = 0x78;
    gl.dyn_span_shift = 4;
    gl.reg_components = 0x88;
    gl.reg_templates = 0x30;
    gl.hm_bits = 8;
    gl.hm_cap = 16;
    gl.hm_keys = 40;
    gl.hm_values = 64;
    gl.hm_count = 84;
    gl.dynamic_flying_hash = fake::kHashDynamicFlying;
    gl.flying_hash = fake::kHashFlying;
    gl.dynamic_flying_size = 32;
    gl.state_offset = 0;
    gl.state_size = 1;
    gl.state_none = 0;
    gl.state_not_flying = 1;
    kc::gd::ground_start::global().configure(gl);
    assert(kc::gd::ground_start::global().ready());

    // Set up base template in registry + game_res (same KilnGateFunctionsApi binding as clone_components_test.cpp).
    fake::t_template.name = "keen::ecs::TemplateResource";
    fake::t_template.hash = 0x39768775u;
    fake::t_template.size = 32;
    fake::t_template.kind = kc::gd::K_STRUCT;
    auto& T = kc::gd::greg(KILN_GD_TEMPLATES);
    T.section = KILN_GD_TEMPLATES;
    T.label = "templates";
    T.type = &fake::t_template;
    T.root = kc::gd::Root::Template;
    T.available = true;
    kc::gd::greg(KILN_GD_PERKS).section = KILN_GD_PERKS;
    kc::gd::greg(KILN_GD_PERKS).label = "perks";
    kc::gd::greg(KILN_GD_PERKS).type = &fake::t_perk;
    kc::gd::g_templates = true;
    kc::gd::g_storage = 0;
    kc::gd::g_tarr = 0x100;
    kc::gd::g_tcount = 8;
    kc::gd::g_tcap = 16;
    kc::gd::g_defs_owner = 2;
    static KilnGateFunctionsApi fake_gf = [] {
        KilnGateFunctionsApi a{};
        a.header = {sizeof a, KILN_GATE_FUNCTIONS_VERSION};
        a.call = [](KilnOwner, uint32_t sid, KilnCallFrame* f) -> KilnResult {
            if (sid != kiln::gate::functions::gamedata::registerTemplateInfo::kStableId) return KILN_ERR_NOT_FOUND;
            f->rax = static_cast<uint64_t>(fake::fake_register_with_detour(
                static_cast<uintptr_t>(f->gpr[0]), reinterpret_cast<const void*>(static_cast<uintptr_t>(f->gpr[1])),
                reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(f->gpr[2])), static_cast<uint8_t>(f->gpr[3])));
            return KILN_OK;
        };
        return a;
    }();
    kiln::gate::functions::bind(&fake_gf);

    kc::gd::GEntry base{};
    assert(kc::guid_parse("10000000-0000-4000-8000-000000000001", base.guid));
    base.id = kc::fnv1a(base.guid, 16);
    base.name = "Base_Horse";
    std::vector<uint8_t> base_bytes(64, 0);
    std::array<uint8_t, 16> base_k{};
    std::memcpy(base_k.data(), base.guid, 16);
    fake::game_res[{base_k, fake::t_template.hash}] = base_bytes;
    base.addr = reinterpret_cast<uintptr_t>(fake::game_res[{base_k, fake::t_template.hash}].data());
    kc::gd::greg(KILN_GD_TEMPLATES).add(base);

    // 1. Non-boolean startsOnGround values are refused with an error naming "startsOnGround".
    const kc::gjson bad_values[] = {"true", 1, 0, nullptr, kc::gjson::array(), kc::gjson::object()};
    for (int i = 0; i < 6; ++i) {
        kc::gjson def = {
            {"guid", "20000000-0000-4000-8000-00000000000" + std::to_string(i + 1)},
            {"name", "Bad_Ground_" + std::to_string(i)},
            {"base", "Base_Horse"},
            {"startsOnGround", bad_values[i]},
        };
        std::string rep;
        const KilnResult rc = kc::gd::clones_define(10, KILN_GD_TEMPLATES, def.dump(), true, "pack", &rep);
        const kc::gjson r = kc::gjson::parse(rep);
        assert(rc == KILN_ERR_INVALID_ARGUMENT);
        assert(!r.value("ok", true));
        assert(r.value("error", "").find("startsOnGround") != std::string::npos);
    }

    // 2. startsOnGround: false is accepted and leaves TemplateInfo untouched.
    {
        kc::gjson def = {
            {"guid", "30000000-0000-4000-8000-000000000001"},
            {"name", "Flyer_False"},
            {"base", "Base_Horse"},
            {"startsOnGround", false},
        };
        std::string rep;
        const KilnResult rc = kc::gd::clones_define(10, KILN_GD_TEMPLATES, def.dump(), true, "pack", &rep);
        if (rc != KILN_OK) std::fprintf(stderr, "define Flyer_False failed: %s\n", rep.c_str());
        assert(rc == KILN_OK);
        uint8_t g[16]{};
        assert(kc::guid_parse("30000000-0000-4000-8000-000000000001", g));
        assert(!kc::gd::ground_start::wants_guid(g));
        std::array<uint8_t, 16> gk{};
        std::memcpy(gk.data(), g, 16);
        auto* info = ws.infos.at(gk).get();
        assert(info->dyn_data[1].data_ptr == reinterpret_cast<uintptr_t>(ws.game_default.data()));
    }

    // 3. startsOnGround: true is noted BEFORE RegisterTemplateInfo, points entry at static block with state=1,
    //    and survives export AND mod unload!
    const char* marked_guid_str = "30000000-0000-4000-8000-000000000002";
    uint8_t marked_guid[16]{};
    assert(kc::guid_parse(marked_guid_str, marked_guid));
    std::array<uint8_t, 16> marked_k{};
    std::memcpy(marked_k.data(), marked_guid, 16);
    {
        kc::gd::clones_packs_begin();
        kc::gjson def = {
            {"guid", marked_guid_str},
            {"name", "Pegasus_GroundStart"},
            {"base", "Base_Horse"},
            {"startsOnGround", true},
        };
        std::string rep;
        const KilnResult rc = kc::gd::clones_define(10, KILN_GD_TEMPLATES, def.dump(), true, "pack", &rep);
        if (rc != KILN_OK) std::fprintf(stderr, "define Pegasus_GroundStart failed: %s\n", rep.c_str());
        assert(rc == KILN_OK);
        kc::gd::clones_packs_end();

        assert(kc::gd::ground_start::wants_guid(marked_guid));
        auto* info = ws.infos.at(marked_k).get();
        assert(info->dyn_count == 2);
        assert(info->dyn_data[0].type_index == 10 &&
               info->dyn_data[0].data_ptr == reinterpret_cast<uintptr_t>(ws.other_data));
        assert(info->dyn_data[1].type_index == 42);
        assert(info->dyn_data[1].data_ptr != reinterpret_cast<uintptr_t>(ws.game_default.data()));
        const auto* b = reinterpret_cast<const uint8_t*>(info->dyn_data[1].data_ptr);
        assert(b[0] == 1 && b[26] == 1 && b[27] == 1);
        assert(ws.game_default[0] == 0);

        // Export preserves "startsOnGround": true for joined clients.
        const kc::gjson exp = kc::gd::clones_export(KILN_GD_TEMPLATES);
        bool found_in_export = false;
        for (const auto& item : exp)
            if (item.value("guid", "") == marked_guid_str) {
                assert(item.contains("startsOnGround") && item["startsOnGround"] == true);
                found_in_export = true;
            }
        assert(found_in_export);

        // After the mod unloads (owner revoked + pack gone), the entry STILL points at readable, unchanged bytes!
        const uintptr_t ptr_before_unload = info->dyn_data[1].data_ptr;
        kc::gd::clones_owner_revoked(10);
        kc::gd::clones_packs_begin();
        kc::gd::clones_packs_end();
        assert(info->dyn_data[1].data_ptr == ptr_before_unload);
        const auto* after = reinterpret_cast<const uint8_t*>(info->dyn_data[1].data_ptr);
        assert(after[0] == 1 && after[26] == 1 && after[27] == 1);

        // Second world in the same process: game self-registers the served clone before Kiln looks.
        fake::WorldStorage ws2;
        fake::enter(&ws2);
        const uintptr_t info2_addr =
            fake::fake_register_with_detour(fake::g_world_ptr, nullptr, marked_guid, 0);
        auto* info2 = reinterpret_cast<fake::FakeTemplateInfo*>(info2_addr);
        assert(info2 != nullptr);
        assert(info2->dyn_data[1].data_ptr == ptr_before_unload);
        assert(ws2.game_default[0] == 0);
        // Restore world 1 pointer for remaining tests.
        fake::enter(&ws);
    }

    const auto define = [](KilnOwner owner, const char* guid, const char* name, int key, bool pack) {  // key: -1 none, 0, 1
        kc::gjson def = {{"guid", guid}, {"name", name}, {"base", "Base_Horse"}};
        if (key >= 0) def["startsOnGround"] = key != 0;
        std::string rep;
        return kc::gd::clones_define(owner, KILN_GD_TEMPLATES, def.dump(), pack, pack ? "pack" : "mod", &rep);
    };
    const auto bytes_of = [](const char* guid) {
        std::array<uint8_t, 16> k{};
        assert(kc::guid_parse(guid, k.data()));
        return k;
    };
    // What a world of its own gets for the GUID when the game registers it there by itself: true = the ground block.
    const auto next_world_grounds = [&](const std::array<uint8_t, 16>& k) {
        fake::WorldStorage next;
        fake::enter(&next);
        const auto* info = reinterpret_cast<fake::FakeTemplateInfo*>(
            fake::fake_register_with_detour(fake::g_world_ptr, nullptr, k.data(), 0));
        const bool ours = info->dyn_data[1].data_ptr != reinterpret_cast<uintptr_t>(next.game_default.data());
        assert(!ours || info->dyn_data[1].data_ptr == reinterpret_cast<uintptr_t>(kc::gd::ground_start::global().block()));
        fake::enter(&ws);
        return ours;
    };

    // 4. A definition made before a world is there, under a game template's GUID: the game's own creature stays as it is, before
    //    Kiln refuses the definition and after.
    {
        const char* stock = "10000000-0000-4000-8000-000000000001";  // Base_Horse
        fake::enter(nullptr);
        assert(define(11, stock, "Not_Mine", 1, false) == KILN_OK);
        assert(!next_world_grounds(bytes_of(stock)));
        assert(define(11, stock, "Not_Mine", 1, false) == KILN_ERR_INVALID_ARGUMENT);
        assert(!next_world_grounds(bytes_of(stock)));
        assert(kc::gd::clones_forget_unbound(11) == 1);
    }

    // 5. The mark follows the definition, also between two worlds (the next one registers the clone before Kiln looks): redefined
    //    without the key by the same mod, with it by another one, and a pack taken back.
    {
        const char* guid = "30000000-0000-4000-8000-000000000003";
        const char* added = "30000000-0000-4000-8000-000000000006";
        const auto k = bytes_of(guid);
        const auto between = [&](KilnOwner owner, int key, bool pack) {
            fake::enter(nullptr);
            return define(owner, guid, "Changing_Flyer", key, pack) == KILN_OK;
        };
        assert(define(10, guid, "Changing_Flyer", 1, true) == KILN_OK && next_world_grounds(k));
        assert(between(10, -1, true) && !next_world_grounds(k));
        assert(between(11, 1, false) && next_world_grounds(k));
        assert(between(11, 0, false) && !next_world_grounds(k));

        kc::gd::clones_pack_mark(10);
        assert(define(10, added, "Added_Flyer", 1, true) == KILN_OK);
        assert(between(10, 1, true) && next_world_grounds(k));
        fake::enter(nullptr);
        assert(kc::gd::clones_pack_rollback(10) == 2);
        kc::gd::clones_pack_unmark();
        assert(!next_world_grounds(k));                 // back to what it was before the pack
        assert(next_world_grounds(bytes_of(added)));    // its resource stays served, so its bodies still start on the ground
    }

    // 6. Defined without a world: no mark until Kiln has built the clone, so nothing stays behind when it is forgotten.
    {
        const char* guid = "30000000-0000-4000-8000-000000000004";
        fake::enter(nullptr);
        assert(define(11, guid, "Unbound_Flyer", 1, false) == KILN_OK);
        assert(!kc::gd::ground_start::wants_guid(bytes_of(guid).data()));
        assert(kc::gd::clones_forget_unbound(11) == 1);
        assert(!next_world_grounds(bytes_of(guid)));
    }

    // 7. The hook is not in: Kiln's own registration still gives the clone its start.
    {
        const char* guid = "30000000-0000-4000-8000-000000000007";
        fake::g_detour = false;
        assert(define(11, guid, "Unhooked_Flyer", 1, false) == KILN_OK);
        fake::g_detour = true;
        assert(ws.infos.at(bytes_of(guid))->dyn_data[1].data_ptr ==
               reinterpret_cast<uintptr_t>(kc::gd::ground_start::global().block()));
    }

    // 8. startsOnGround on a non-template section emits a warning note and does NOT mark the GUID.
    {
        fake::enter(nullptr);  // no perk registry here: only the definition is looked at
        const char* perk_guid_str = "30000000-0000-4000-8000-000000000005";
        uint8_t perk_guid[16]{};
        assert(kc::guid_parse(perk_guid_str, perk_guid));
        kc::gjson def = {
            {"guid", perk_guid_str},
            {"name", "Perk_With_Key"},
            {"base", "Some_Perk"},
            {"startsOnGround", true},
        };
        std::string rep;
        assert(kc::gd::clones_define(11, KILN_GD_PERKS, def.dump(), false, "mod", &rep) == KILN_OK);
        const kc::gjson r = kc::gjson::parse(rep);
        assert(r.contains("warnings") && !r["warnings"].empty());
        assert(r["warnings"][0].get<std::string>().find("startsOnGround") != std::string::npos);
        assert(!kc::gd::ground_start::wants_guid(perk_guid));
    }

    std::puts("ground_start_test (clones): PASS");
    return 0;
}
#endif

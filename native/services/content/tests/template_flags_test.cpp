// SPDX-License-Identifier: MIT
// Host unit & integration tests (ASan/UBSan + TSan) for Layer 1 template replication-flag sync
// (farCulling TemplateResource+0x0a -> TemplateInfo+0xa5; omitTransformReplication +0x0b -> +0xa7):
//   - default mode: template_flags.{h,cpp} unit + hosted-world + unavailable-once + concurrency tests
//   - -DTEMPLATE_FLAGS_CLONES_MODE: real store.cpp + real gamedata_clones.cpp end-to-end integration tests
//     covering Kiln template clones, creature block tweak/data-pack rules, runtime gamedata edits, reverts,
//     transaction rollback, hosted server+client worlds, and exact game-byte preservation on untouched templates.
#ifndef TEMPLATE_FLAGS_CLONES_MODE

#define __except(x) catch (...)
#include "../template_flags.cpp"

#include <array>
#include <cassert>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

namespace {

using namespace kc::gd::template_flags;

struct FakeTemplateTable {
    static constexpr uint64_t kCap = 64;
    static constexpr size_t kRecordSize = 0xA8;

    alignas(8) uint8_t storage[0x300] = {};
    alignas(16) uint8_t records[kCap * kRecordSize] = {};
    uint64_t count = 0;
    uintptr_t storage_ptr = 0;
    uintptr_t world_storage_slot = 0;

    FakeTemplateTable() {
        std::memset(records, 0x5A, sizeof records);
        sync();
    }

    void sync() {
        const uintptr_t data = reinterpret_cast<uintptr_t>(records);
        const uint64_t cap = kCap;
        std::memcpy(storage + 0x100, &data, sizeof data);
        std::memcpy(storage + 0x108, &count, sizeof count);
        std::memcpy(storage + 0x110, &cap, sizeof cap);
        storage_ptr = reinterpret_cast<uintptr_t>(storage);
        world_storage_slot = storage_ptr;
    }

    uint8_t* add(const Guid& guid, uint8_t always_rel, uint8_t far_cull, uint8_t omit_tx) {
        assert(count < kCap);
        uint8_t* rec = records + count * kRecordSize;
        // Deterministic distinct pattern per slot so untouched-byte checks catch any stray write.
        for (size_t i = 0; i < kRecordSize; ++i) rec[i] = static_cast<uint8_t>((count * 31 + i) & 0xFF);
        std::memcpy(rec, guid.data(), guid.size());
        rec[0xA4] = always_rel;
        rec[0xA5] = far_cull;
        rec[0xA7] = omit_tx;
        ++count;
        sync();
        return rec;
    }

    uintptr_t world() noexcept { return reinterpret_cast<uintptr_t>(&world_storage_slot); }
};

Layout make_layout() {
    Layout l{};
    l.world_storage = 0;
    l.tmpl_array = 0x100;
    l.tarr_count = 8;
    l.tarr_cap = 16;
    l.tinfo_size = 0xA8;
    l.tinfo_always_relevant = 0xA4;
    l.tinfo_far_culling = 0xA5;
    l.tinfo_omit_transform = 0xA7;
    l.tmplres_far_culling = 0x0A;
    l.tmplres_omit_transform = 0x0B;
    l.reflected_far_culling = 0x0A;
    l.reflected_omit_transform = 0x0B;
    return l;
}

Guid make_guid(uint8_t tag) {
    return {0x10, 0x20, 0x30, 0x40, 0, 0, 0x40, 0, 0x80, 0, 0, 0, 0, 0, 0, tag};
}

struct CountingMem {
    size_t writes = 0;
    bool fail_read = false;
    bool fail_write = false;

    static bool read(uintptr_t addr, void* dst, size_t n, void* u) noexcept {
        auto* self = static_cast<CountingMem*>(u);
        if (self->fail_read || !addr || !dst) return false;
        std::memcpy(dst, reinterpret_cast<const void*>(addr), n);
        return true;
    }
    static bool write(uintptr_t addr, const void* src, size_t n, void* u) noexcept {
        auto* self = static_cast<CountingMem*>(u);
        if (self->fail_write || !addr || !src) return false;
        ++self->writes;
        std::memcpy(reinterpret_cast<void*>(addr), src, n);
        return true;
    }
    MemoryOps ops() noexcept { return {&read, &write, this}; }
};

struct LogCapture {
    std::mutex mu;
    std::vector<std::string> lines;
    static void record(const char* msg, size_t len, void* u) noexcept {
        auto* self = static_cast<LogCapture*>(u);
        std::lock_guard lock(self->mu);
        self->lines.emplace_back(msg, len);
    }
    size_t count() {
        std::lock_guard lock(mu);
        return lines.size();
    }
};

void test_sync_revert_and_untouched_bytes() {
    std::puts("-- test_sync_revert_and_untouched_bytes");
    FakeTemplateTable w;
    const Guid g_untouched0 = make_guid(1);
    const Guid g_changed = make_guid(2);
    const Guid g_untouched1 = make_guid(3);

    uint8_t* r0 = w.add(g_untouched0, 0, 0, 0);
    uint8_t* r1 = w.add(g_changed, 0, 0, 0);
    uint8_t* r2 = w.add(g_untouched1, 1, 1, 1);

    std::array<uint8_t, FakeTemplateTable::kRecordSize> snap0{}, snap1{}, snap2{};
    std::memcpy(snap0.data(), r0, snap0.size());
    std::memcpy(snap1.data(), r1, snap1.size());
    std::memcpy(snap2.data(), r2, snap2.size());

    CountingMem cm;
    LogCapture logs;
    Manager mgr;
    mgr.configure(make_layout(), &LogCapture::record, &logs, cm.ops());
    assert(mgr.ready());

    // Set farCulling=1 on g_changed: only byte 0xA5 of r1 changes!
    Change c1{g_changed, kFlagFarCulling, 1, 0};
    assert(mgr.sync_world(w.world(), &c1, 1) == 1);
    assert(cm.writes == 1);
    assert(r1[0xA5] == 1);
    assert(r1[0xA4] == snap1[0xA4] && r1[0xA7] == snap1[0xA7]);
    // Every other byte of r1, and EVERY byte of r0 and r2, stays exact.
    for (size_t i = 0; i < snap1.size(); ++i) {
        if (i != 0xA5) assert(r1[i] == snap1[i]);
    }
    assert(std::memcmp(r0, snap0.data(), snap0.size()) == 0);
    assert(std::memcmp(r2, snap2.data(), snap2.size()) == 0);

    // Idempotent repeat performs zero writes.
    assert(mgr.sync_world(w.world(), &c1, 1) == 0);
    assert(cm.writes == 1);

    // Set omitTransformReplication=1 on g_changed.
    Change c2{g_changed, kFlagOmitTransform, 0, 1};
    assert(mgr.sync_world(w.world(), &c2, 1) == 1);
    assert(cm.writes == 2);
    assert(r1[0xA5] == 1 && r1[0xA7] == 1);

    // Revert both flags back to exact game bytes (0, 0).
    Change rev{g_changed, static_cast<uint8_t>(kFlagFarCulling | kFlagOmitTransform), 0, 0};
    assert(mgr.sync_world(w.world(), &rev, 1) == 2);
    assert(std::memcmp(r1, snap1.data(), snap1.size()) == 0);
    assert(std::memcmp(r0, snap0.data(), snap0.size()) == 0);
    assert(std::memcmp(r2, snap2.data(), snap2.size()) == 0);
    assert(logs.count() == 0);
}

void test_hosted_client_queue_and_world_lifecycle() {
    std::puts("-- test_hosted_client_queue_and_world_lifecycle");
    FakeTemplateTable server, client;
    const Guid g_target = make_guid(10);
    const Guid g_other = make_guid(11);

    uint8_t* s_target = server.add(g_target, 0, 0, 0);
    uint8_t* s_other = server.add(g_other, 0, 0, 0);
    uint8_t* c_target = client.add(g_target, 0, 0, 0);
    uint8_t* c_other = client.add(g_other, 0, 1, 0);

    std::array<uint8_t, FakeTemplateTable::kRecordSize> s_other_snap{}, c_other_snap{};
    std::memcpy(s_other_snap.data(), s_other, s_other_snap.size());
    std::memcpy(c_other_snap.data(), c_other, c_other_snap.size());

    Manager mgr;
    mgr.configure(make_layout());
    assert(!mgr.has_pending_client());

    // Server syncs immediately and queues pending client sync.
    Change set_far{g_target, kFlagFarCulling, 1, 0};
    assert(mgr.sync_world(server.world(), &set_far, 1) == 1);
    mgr.queue_client(&set_far, 1);
    assert(s_target[0xA5] == 1);
    assert(c_target[0xA5] == 0);
    assert(mgr.has_pending_client());

    // Client thread drains queue.
    assert(mgr.flush_client(client.world()) == 1);
    assert(!mgr.has_pending_client());
    assert(c_target[0xA5] == 1);

    // Server reverts before client ticks again: later write wins in coalesced queue.
    Change set_omit{g_target, kFlagOmitTransform, 0, 1};
    Change rev_far{g_target, kFlagFarCulling, 0, 0};
    mgr.queue_client(&set_omit, 1);
    mgr.queue_client(&rev_far, 1);
    assert(mgr.flush_client(client.world()) == 2);
    assert(c_target[0xA5] == 0 && c_target[0xA7] == 1);

    // Untouched templates keep exact bytes on both worlds.
    assert(std::memcmp(s_other, s_other_snap.data(), s_other_snap.size()) == 0);
    assert(std::memcmp(c_other, c_other_snap.data(), c_other_snap.size()) == 0);

    // Unready client world (tcount == 0): flush_client must NOT drain pending_client_ until templates exist.
    FakeTemplateTable unready_client;
    Change pending_ch{g_target, kFlagFarCulling, 1, 0};
    mgr.queue_client(&pending_ch, 1);
    assert(mgr.has_pending_client());
    assert(mgr.flush_client(unready_client.world()) == 0);
    assert(mgr.has_pending_client() && "unready client world must keep pending_client_ queued");
    uint8_t* uc_target = unready_client.add(g_target, 0, 0, 0);
    assert(mgr.flush_client(unready_client.world()) == 1);
    assert(!mgr.has_pending_client());
    assert(uc_target[0xA5] == 1);

    // Forget client world, reuse address cleanly.
    mgr.forget_world(client.world());
    mgr.reset_worlds();
    assert(!mgr.has_pending_client());
}

void test_fail_closed_and_validation() {
    std::puts("-- test_fail_closed_and_validation");
    // Layout validation rejects sigdb/reflection mismatch or bad offsets.
    {
        Layout bad = make_layout();
        bad.reflected_far_culling = 0x0C;
        assert(!bad.valid());
    }
    {
        Layout bad = make_layout();
        bad.tinfo_far_culling = bad.tinfo_omit_transform;
        assert(!bad.valid());
    }
    {
        Layout bad = make_layout();
        bad.tinfo_far_culling = 4;  // inside GUID!
        assert(!bad.valid());
    }

    FakeTemplateTable w;
    const Guid g = make_guid(20);
    uint8_t* rec = w.add(g, 0, 0, 0);
    CountingMem cm;
    LogCapture logs;
    Manager mgr;
    Layout bad = make_layout();
    bad.reflected_omit_transform = 0x09;
    mgr.configure(bad, &LogCapture::record, &logs, cm.ops());
    assert(!mgr.ready());
    Change ch{g, kFlagFarCulling, 1, 0};
    assert(mgr.sync_world(w.world(), &ch, 1) == 0);
    assert(rec[0xA5] == 0 && cm.writes == 0);
    assert(logs.count() == 1);  // logged once

    // Unverifiable build (set_unavailable): behaves as today (0 writes) and logs once.
    {
        LogCapture unavail_logs;
        Manager unavail_mgr;
        unavail_mgr.set_unavailable("sigdb feature gamedata.template_flags did not resolve on this game build",
                                    &LogCapture::record, &unavail_logs);
        assert(!unavail_mgr.ready());
        assert(unavail_logs.count() == 1);
        unavail_mgr.set_unavailable("repeated failure must not spam log", &LogCapture::record, &unavail_logs);
        assert(unavail_logs.count() == 1);
        assert(unavail_mgr.sync_world(w.world(), &ch, 1) == 0);
        assert(rec[0xA5] == 0 && cm.writes == 0);
    }

    // arm() with missing sigdb feature logs once via KilnApi::log and leaves TemplateInfo untouched.
    {
        static std::vector<std::string> api_logs;
        static uint32_t cap_reports = 0;
        static uint32_t last_cap_state = 99;
        static uint32_t last_cap_reason = 99;
        api_logs.clear();
        cap_reports = 0;
        last_cap_state = 99;
        last_cap_reason = 99;

        static KilnCapsApi fake_caps = [] {
            KilnCapsApi c{};
            c.header = {sizeof c, KILN_CAPS_VERSION};
            c.report = [](KilnOwner, KilnStr, uint32_t state, uint32_t reason, KilnStr) -> KilnResult {
                ++cap_reports;
                last_cap_state = state;
                last_cap_reason = reason;
                return KILN_OK;
            };
            return c;
        }();
        KilnApi api{};
        api.size = sizeof api;
        api.feature = [](KilnStr) { return false; };
        api.constant = [](KilnStr, int64_t*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
        api.service = [](KilnStr n, uint32_t) -> const void* {
            if (std::string_view(n.ptr, n.len) == KILN_CAPS_SERVICE) return &fake_caps;
            return nullptr;
        };
        api.log = [](KilnOwner, int32_t, KilnStr m) { api_logs.emplace_back(m.ptr, m.len); };

        global().reset_for_test();
        assert(!arm(&api, 1));
        assert(!active());
        assert(api_logs.size() == 1);
        assert(cap_reports == 1 && last_cap_state == KILN_CAP_UNAVAILABLE &&
               last_cap_reason == KILN_CAP_REASON_SYMBOL_MISSING);
        assert(sync_world(w.world(), &ch, 1) == 0);
        assert(rec[0xA5] == 0);
        // Repeated arm() does not spam the log.
        assert(!arm(&api, 1));
        assert(api_logs.size() == 1);
        global().reset_for_test();
    }

    // Valid layout, unreadable memory -> fails closed with zero writes.
    mgr.reset_for_test();
    cm.fail_read = true;
    mgr.configure(make_layout(), &LogCapture::record, &logs, cm.ops());
    assert(mgr.sync_world(w.world(), &ch, 1) == 0);
    assert(rec[0xA5] == 0 && cm.writes == 0);
}

void test_concurrent_hosted_tsan() {
    std::puts("-- test_concurrent_hosted_tsan");
    FakeTemplateTable server, client;
    std::vector<Guid> guids;
    for (uint8_t i = 1; i <= 16; ++i) {
        Guid g = make_guid(i);
        guids.push_back(g);
        server.add(g, 0, 0, 0);
        client.add(g, 0, 0, 0);
    }

    Manager mgr;
    mgr.configure(make_layout());

    std::thread t_srv([&] {
        for (int iter = 0; iter < 60; ++iter) {
            Change ch{guids[iter % guids.size()], kFlagFarCulling, static_cast<uint8_t>(iter & 1), 0};
            mgr.sync_world(server.world(), &ch, 1);
            mgr.queue_client(&ch, 1);
        }
    });
    std::thread t_cli([&] {
        for (int iter = 0; iter < 60; ++iter) {
            if (mgr.has_pending_client()) mgr.flush_client(client.world());
        }
    });
    t_srv.join();
    t_cli.join();
    mgr.flush_client(client.world());
    // Final parity check on every template between server and client.
    for (size_t i = 0; i < guids.size(); ++i) {
        const uint8_t sv = server.records[i * FakeTemplateTable::kRecordSize + 0xA5];
        const uint8_t cv = client.records[i * FakeTemplateTable::kRecordSize + 0xA5];
        assert(sv == cv);
    }
}

}  // namespace

int main() {
    test_sync_revert_and_untouched_bytes();
    test_hosted_client_queue_and_world_lifecycle();
    test_fail_closed_and_validation();
    test_concurrent_hosted_tsan();
    std::puts("template_flags_test (unit): PASS");
    return 0;
}

#else  // TEMPLATE_FLAGS_CLONES_MODE: real store.cpp + real gamedata_clones.cpp end-to-end integration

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
#if __has_include("../template_flags.h")
#include "../template_flags.h"
#define HAVE_TEMPLATE_FLAGS 1
#else
#define HAVE_TEMPLATE_FLAGS 0
#endif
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

#include "../store.cpp"
#include "../gamedata_clones.cpp"
#if HAVE_TEMPLATE_FLAGS
#include "../template_flags.cpp"
#endif

namespace fake {
using namespace kc::gd;

constexpr size_t kRecordSize = 0xA8;
constexpr size_t kMaxTemplates = 64;

struct FakeWorld {
    alignas(8) uint8_t storage[0x300] = {};
    alignas(16) uint8_t records[kMaxTemplates * kRecordSize] = {};
    uint64_t count = 0;
    uintptr_t storage_ptr = 0;
    uintptr_t world_slot = 0;

    FakeWorld() { sync(); }

    void sync() {
        const uintptr_t data = reinterpret_cast<uintptr_t>(records);
        const uint64_t cap = kMaxTemplates;
        std::memcpy(storage + 0x100, &data, sizeof data);
        std::memcpy(storage + 0x108, &count, sizeof count);
        std::memcpy(storage + 0x110, &cap, sizeof cap);
        storage_ptr = reinterpret_cast<uintptr_t>(storage);
        world_slot = storage_ptr;
    }

    uintptr_t world() noexcept { return reinterpret_cast<uintptr_t>(&world_slot); }

    uint8_t* find_info(const uint8_t guid[16]) {
        for (uint64_t i = 0; i < count; ++i) {
            uint8_t* rec = records + i * kRecordSize;
            if (std::memcmp(rec, guid, 16) == 0) return rec;
        }
        return nullptr;
    }

    // Faithful replica of engine RegisterTemplateInfo's flag copy (0x66b152..0x66b174):
    // copies TemplateResource+0x0a -> TemplateInfo+0xa5 and TemplateResource+0x0b -> TemplateInfo+0xa7 ONCE.
    uint8_t* register_info(const void* tmpl_res, const uint8_t guid[16]) {
        if (uint8_t* existing = find_info(guid)) return existing;
        assert(count < kMaxTemplates);
        uint8_t* rec = records + count * kRecordSize;
        for (size_t i = 0; i < kRecordSize; ++i) rec[i] = static_cast<uint8_t>((count * 29 + i) & 0xFF);
        std::memcpy(rec, guid, 16);
        const auto* bytes = static_cast<const uint8_t*>(tmpl_res);
        rec[0xA4] = 0;
        rec[0xA5] = bytes[0x0A];
        rec[0xA7] = bytes[0x0B];
        ++count;
        sync();
        return rec;
    }
};

FakeWorld* g_srv = nullptr;
FakeWorld* g_cli = nullptr;
std::map<std::pair<std::array<uint8_t, 16>, uint32_t>, std::vector<uint8_t>> game_res;
std::map<std::pair<std::array<uint8_t, 16>, uint32_t>, std::unique_ptr<std::vector<uint8_t>>> served_res;
std::map<KilnOwner, std::string> labels = {{1, "kiln"}, {2, "gamedata definitions"}, {10, "mod flyer"}, {11, "mod runtime"}};

TType t_template, t_bool, t_string;
std::vector<std::string> g_slot_paths;

int32_t slot_path_id(const std::string& p) {
    for (size_t i = 0; i < g_slot_paths.size(); ++i)
        if (g_slot_paths[i] == p) return static_cast<int32_t>(i);
    g_slot_paths.push_back(p);
    return static_cast<int32_t>(g_slot_paths.size() - 1);
}

uintptr_t __fastcall fake_register_template_info(uintptr_t holder, const void* tmpl_res, const uint8_t* guid, uint8_t) {
    if (g_srv && holder == g_srv->world()) return reinterpret_cast<uintptr_t>(g_srv->register_info(tmpl_res, guid));
    if (g_cli && holder == g_cli->world()) return reinterpret_cast<uintptr_t>(g_cli->register_info(tmpl_res, guid));
    assert(false && "unknown world holder");
    return 0;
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
    return h;
}();

KilnGateFunctionsApi gate_fns = [] {
    KilnGateFunctionsApi a{};
    a.header = {sizeof a, KILN_GATE_FUNCTIONS_VERSION};
    a.state = [](uint32_t sid) -> uint32_t {
        return sid == kiln::gate::functions::gamedata::registerTemplateInfo::kStableId ? KILN_GF_STATE_RESOLVED : KILN_GF_STATE_UNRESOLVED;
    };
    a.address = [](uint32_t sid) -> uintptr_t {
        return sid == kiln::gate::functions::gamedata::registerTemplateInfo::kStableId
                   ? reinterpret_cast<uintptr_t>(&fake_register_template_info)
                   : uintptr_t{0};
    };
    a.call = [](KilnOwner, uint32_t sid, KilnCallFrame* f) -> KilnResult {
        if (sid != kiln::gate::functions::gamedata::registerTemplateInfo::kStableId) return KILN_ERR_NOT_FOUND;
        f->rax = static_cast<uint64_t>(fake_register_template_info(
            static_cast<uintptr_t>(f->gpr[0]), reinterpret_cast<const void*>(static_cast<uintptr_t>(f->gpr[1])),
            reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(f->gpr[2])), static_cast<uint8_t>(f->gpr[3])));
        return KILN_OK;
    };
    return a;
}();

// Fake kiln.types exposing keen::ecs::TemplateResource.{farCulling, omitTransformReplication}
struct FakeTypeObj {
    const char* name;
    uint32_t size;
    uint8_t kind;
};
FakeTypeObj ty_tmpl{"keen::ecs::TemplateResource", 32, KILN_TYPE_STRUCT};
FakeTypeObj ty_bool{"keen::bool", 1, KILN_TYPE_BOOL};
KilnTypesApi types_api = [] {
    KilnTypesApi t{};
    t.header = {sizeof t, KILN_TYPES_VERSION};
    t.type_by_name = [](KilnStr n) -> const KilnType* {
        if (std::string_view(n.ptr, n.len) == "keen::ecs::TemplateResource")
            return reinterpret_cast<const KilnType*>(&ty_tmpl);
        return nullptr;
    };
    t.type_info = [](const KilnType* ty, KilnTypeInfo* out) -> KilnResult {
        if (!ty || !out) return KILN_ERR_NOT_FOUND;
        const auto* obj = reinterpret_cast<const FakeTypeObj*>(ty);
        out->kind = obj->kind;
        out->type_size = obj->size;
        out->field_count = (obj == &ty_tmpl) ? 2u : 0u;
        out->inner = nullptr;
        return KILN_OK;
    };
    t.type_field = [](const KilnType* ty, uint32_t index, KilnTypeField* out) -> KilnResult {
        if (ty != reinterpret_cast<const KilnType*>(&ty_tmpl) || !out) return KILN_ERR_NOT_FOUND;
        if (index == 0) {
            out->name = KilnStr{"farCulling", 10};
            out->type = reinterpret_cast<const KilnType*>(&ty_bool);
            out->offset = 0x0A;
            return KILN_OK;
        }
        if (index == 1) {
            out->name = KilnStr{"omitTransformReplication", 24};
            out->type = reinterpret_cast<const KilnType*>(&ty_bool);
            out->offset = 0x0B;
            return KILN_OK;
        }
        return KILN_ERR_NOT_FOUND;
    };
    t.type_enum = [](const KilnType*, uint32_t, KilnStr*, int64_t*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    return t;
}();

}  // namespace fake

namespace kc {
KilnOwner g_owner = 1;
Engine E{};

KilnApi g_fake_api = [] {
    KilnApi a{};
    a.size = sizeof a;
    a.side = [] { return static_cast<uint32_t>(KILN_SIDE_SERVER); };
    a.world = [](uint32_t k) {
        if (k == KILN_WORLD_SERVER) return fake::g_srv ? fake::g_srv->world() : uintptr_t{0};
        if (k == KILN_WORLD_CLIENT) return fake::g_cli ? fake::g_cli->world() : uintptr_t{0};
        return uintptr_t{0};
    };
    a.on_world_thread = [](uint32_t) { return true; };
    a.owner_create = [](KilnStr) -> KilnOwner { return 2; };
    a.feature = [](KilnStr n) {
        const std::string_view s(n.ptr, n.len);
        return s == "gamedata.template_clones" || s == "gamedata.template_records" || s == "gamedata.template_flags";
    };
    a.symbol = [](KilnStr n, uintptr_t* out) -> KilnResult {
        if (std::string_view(n.ptr, n.len) == "gamedata/RegisterTemplateInfo") {
            *out = reinterpret_cast<uintptr_t>(&fake::fake_register_template_info);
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
        if (s == "gamedata/tinfo.size") { *out = 0xA8; return KILN_OK; }
        if (s == "gamedata/tinfo.always_relevant") { *out = 0xA4; return KILN_OK; }
        if (s == "gamedata/tinfo.far_culling") { *out = 0xA5; return KILN_OK; }
        if (s == "gamedata/tinfo.omit_transform") { *out = 0xA7; return KILN_OK; }
        if (s == "gamedata/tmplres.far_culling") { *out = 0x0A; return KILN_OK; }
        if (s == "gamedata/tmplres.omit_transform") { *out = 0x0B; return KILN_OK; }
        return KILN_ERR_NOT_FOUND;
    };
    a.service = [](KilnStr n, uint32_t) -> const void* {
        const std::string_view s(n.ptr, n.len);
        if (s == KILN_GATE_FUNCTIONS_SERVICE) return &fake::gate_fns;
        if (s == KILN_HOOKS_SERVICE) return &fake::hooks;
        if (s == KILN_TYPES_SERVICE) return &fake::types_api;
        return nullptr;
    };
    a.log = [](KilnOwner, int32_t, KilnStr) {};
    return a;
}();
const KilnApi* g_api = &g_fake_api;
const KilnAssetsApi* assets_api() { return &fake::assets; }
uintptr_t active_world() { return fake::g_srv ? fake::g_srv->world() : 0; }
uint32_t active_kind() { return KILN_WORLD_SERVER; }

bool rd(uintptr_t p, void* out, size_t n) {
    if (!p) return false;
    std::memcpy(out, reinterpret_cast<const void*>(p), n);
    return true;
}
size_t write_batch(std::vector<Write>& ws, uintptr_t* failed) {
    if (failed) *failed = 0;
    for (const Write& w : ws) std::memcpy(reinterpret_cast<void*>(w.addr), w.bytes, w.n);
    return ws.size();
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
void logf(int, const char*, ...) {}
bool map_read(uintptr_t, std::vector<uint32_t>*, std::vector<uint64_t>*) { return false; }
std::string data_dir() { return "/nonexistent/kiln/data"; }
void near_alloc_add(uintptr_t, size_t) {}
void* near_alloc(uintptr_t, size_t) { return nullptr; }
bool gd_balance_progression_field(int32_t) { return false; }
bool gd_balance_items_field(int32_t) { return false; }
void gd_section_written(uint32_t) {}
void gd_balance_items_written() {}
std::string gd_slot_what(const Slot&, std::string*) { return {}; }
std::string gd_layer_value(const Slot&, const uint8_t*) { return {}; }
bool nc_drop_is_live_copy(uintptr_t) { return false; }
bool registry_live_active() { return false; }

Registry g_items_reg;
Registry& reg(uint32_t) { return g_items_reg; }
const Entry* Registry::lookup(const std::string&) const { return nullptr; }
const Field* Schema::find(const std::string&) const { return nullptr; }
bool same_text(const std::string& a, const std::string& b) {
    if (a.size() != b.size()) return false;
    for (size_t i = 0; i < a.size(); ++i)
        if (std::tolower(static_cast<unsigned char>(a[i])) != std::tolower(static_cast<unsigned char>(b[i]))) return false;
    return true;
}
std::string lower(std::string s) {
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}
const std::vector<std::filesystem::path>& mod_folder_list() {
    static const std::vector<std::filesystem::path> empty;
    return empty;
}
bool nc_register_text(KilnOwner, uint32_t, const std::string&, const std::string&) { return true; }
void nc_drop_texts_owner(KilnOwner) {}
void nc_drop_texts(uint32_t) {}
void reg_publish_text(const std::string&, const std::string&) {}
void reg_unpublish_text(const std::string&) {}
namespace codefront {
void gate_write_record(uintptr_t, uint8_t, const uint8_t*) {}
bool in_look() { return false; }
}  // namespace codefront
void store_on_gate_write(uintptr_t, uint8_t, const uint8_t*) {}

extern "C" void kc_nc_set_texts(uint32_t, const char*, size_t) {}
extern "C" void kc_nc_set_text_fallback(uint32_t, uint32_t) {}

namespace gd {
const char* section_name(uint32_t s) {
    switch (s) {
        case KILN_GD_TEMPLATES: return "templates";
        case KILN_GD_ARSENALS: return "arsenals";
        case KILN_GD_SEQUENCES: return "sequences";
        case KILN_GD_BUFFS: return "buffs";
        case KILN_GD_PERKS: return "perks";
        case KILN_GD_SKILLS: return "skills";
        case KILN_GD_ITEMS: return "itemdata";
        case KILN_GD_BALANCE: return "balance";
        default: return "?";
    }
}
bool res_list(uint32_t, std::vector<std::array<uint8_t, 16>>*) { return false; }
GRegistry g_regs[KILN_GD_BALANCE + 1];
GRegistry& greg(uint32_t s) { return g_regs[s]; }
void GRegistry::add(GEntry e) {
    by_id[e.id] = entries.size();
    by_name[lower(e.name)] = entries.size();
    entries.push_back(std::move(e));
}
const GEntry* GRegistry::get(uint32_t id) const {
    auto it = by_id.find(id);
    return it == by_id.end() ? nullptr : &entries[it->second];
}
const GEntry* GRegistry::lookup(const std::string& k) const {
    auto it = by_name.find(lower(k));
    return it == by_name.end() ? nullptr : &entries[it->second];
}
void GRegistry::rename(uint32_t id, const std::string& n) {
    auto it = by_id.find(id);
    if (it != by_id.end()) entries[it->second].name = n;
}
const TType* TField::type() const { return reinterpret_cast<const TType*>(type_rec); }
const TType* TType::inner() const { return nullptr; }
const TType* TType::resolved() const { return this; }
const TField* TType::field(const std::string& n) const {
    for (const auto& f : fields) if (same_text(f.name, n)) return &f;
    return nullptr;
}
const TType* type_hash(uint32_t) { return nullptr; }
const TType* type_named(const std::string&) { return nullptr; }
bool blob_array(uintptr_t, uintptr_t*, uint32_t*) { return false; }
bool res_ready() { return true; }
uintptr_t res_data(const uint8_t g[16], uint32_t type, uint64_t* size) {
    std::array<uint8_t, 16> k{};
    std::memcpy(k.data(), g, 16);
    if (auto it = fake::served_res.find({k, type}); it != fake::served_res.end()) {
        if (size) *size = it->second->size();
        return reinterpret_cast<uintptr_t>(it->second->data());
    }
    if (auto it = fake::game_res.find({k, type}); it != fake::game_res.end()) {
        if (size) *size = it->second.size();
        return reinterpret_cast<uintptr_t>(it->second.data());
    }
    return 0;
}
bool resolve(Root, Node, const std::string&, std::vector<Resolved>*, std::string*, bool*) { return false; }
bool boot_copy_components(const TType*, const std::vector<CopySource>&, std::vector<uint8_t>*, size_t*, std::string*, size_t) { return true; }
void configs_scan() {}
void forget_added(KilnOwner, uintptr_t) {}
void forget_named_ids(KilnOwner) {}
void after_changes() {
    std::string err;
    store_flush(&err);
    assert(err.empty());
}
// Mirrors gamedata_packs.cpp apply_value for top-level TemplateResource bool fields (farCulling, omitTransformReplication).
uint32_t apply_value(KilnOwner owner, uint64_t seq, uint32_t section, const GEntry& e, const std::string& path,
                     const gjson& val, const std::string& source, std::vector<std::string>* errs) {
    if (section != KILN_GD_TEMPLATES) return 0;
    const TField* f = fake::t_template.field(path);
    if (!f || !val.is_boolean()) {
        if (errs) errs->push_back("bad field " + path);
        return 0;
    }
    const uint8_t byte = val.get<bool>() ? 1 : 0;
    const uintptr_t addr = e.addr + f->offset;
    const int32_t fid = fake::slot_path_id(f->name);
    return store_put(owner, seq, GD_KIND_BASE + section, e.id, fid, 0, addr, 1, &byte, source) ? 1u : 0u;
}
std::string slot_path(int32_t field) {
    return field >= 0 && static_cast<size_t>(field) < fake::g_slot_paths.size() ? fake::g_slot_paths[static_cast<size_t>(field)] : "?";
}
}  // namespace gd
}  // namespace kc

#if HAVE_TEMPLATE_FLAGS
// Same wiring that gamedata_packs.cpp registers in changes_boot().
static void on_store_template_flags(const kc::StoreTemplateFlagWrite* writes, size_t count) {
    using namespace kc::gd;
    std::vector<template_flags::Change> changes;
    changes.reserve(count);
    const GRegistry& T = greg(KILN_GD_TEMPLATES);
    for (size_t i = 0; i < count; ++i) {
        const std::string path = kc::lower(slot_path(writes[i].field));
        uint8_t mask = 0;
        if (path == "farculling") mask = template_flags::kFlagFarCulling;
        else if (path == "omittransformreplication") mask = template_flags::kFlagOmitTransform;
        else continue;
        const GEntry* e = T.get(writes[i].template_id);
        if (!e) continue;
        template_flags::Change ch{};
        std::memcpy(ch.guid.data(), e->guid, 16);
        ch.mask = mask;
        if (mask == template_flags::kFlagFarCulling) ch.far_culling = writes[i].value ? 1u : 0u;
        else ch.omit_transform = writes[i].value ? 1u : 0u;
        changes.push_back(ch);
    }
    if (changes.empty()) return;
    if (const uintptr_t w = kc::active_world()) {
        template_flags::sync_world(w, changes.data(), changes.size());
        if (kc::active_kind() == KILN_WORLD_SERVER) template_flags::queue_client(changes.data(), changes.size());
    }
}
#endif

int main() {
    using namespace kc;
    using namespace kc::gd;

    fake::t_string = {};
    fake::t_string.name = "keen::string";
    fake::t_string.kind = K_BLOBSTRING;
    fake::t_string.size = 8;
    fake::t_bool = {};
    fake::t_bool.name = "keen::bool";
    fake::t_bool.kind = K_BOOL;
    fake::t_bool.size = 1;
    fake::t_template = {};
    fake::t_template.name = "keen::ecs::TemplateResource";
    fake::t_template.hash = 0x11112222u;
    fake::t_template.size = 32;
    fake::t_template.kind = K_STRUCT;
    fake::t_template.fields = {
        {"name", reinterpret_cast<uintptr_t>(&fake::t_string), 0},
        {"farCulling", reinterpret_cast<uintptr_t>(&fake::t_bool), 0x0A},
        {"omitTransformReplication", reinterpret_cast<uintptr_t>(&fake::t_bool), 0x0B},
    };

    GRegistry& T = greg(KILN_GD_TEMPLATES);
    T.type = &fake::t_template;
    T.available = true;

    fake::FakeWorld server, client;
    fake::g_srv = &server;
    fake::g_cli = &client;

    // Seed three vanilla game templates:
    //   1. Enemy_Vukah_Melee (farCulling=0, omitTransformReplication=0) — base for clones & runtime edit
    //   2. Enemy_Untouched (farCulling=0, omitTransformReplication=0) — nobody ever edits it
    //   3. Enemy_Far_Base (farCulling=1, omitTransformReplication=0) — base for clone turning farCulling OFF
    auto seed_vanilla = [&](const char* name, uint8_t tag, uint8_t far_cull, uint8_t omit_tx) {
        std::array<uint8_t, 16> g{0xAA, 0xBB, 0xCC, 0xDD, 0, 0, 0x40, 0, 0x80, 0, 0, 0, 0, 0, 0, tag};
        std::vector<uint8_t> bytes(32, 0);
        bytes[0x0A] = far_cull;
        bytes[0x0B] = omit_tx;
        auto& stored = fake::game_res[{g, fake::t_template.hash}] = std::move(bytes);
        GEntry e{};
        e.id = fnv1a(g.data(), 16);
        e.name = name;
        e.addr = reinterpret_cast<uintptr_t>(stored.data());
        std::memcpy(e.guid, g.data(), 16);
        T.add(e);
        server.register_info(stored.data(), g.data());
        client.register_info(stored.data(), g.data());
        return g;
    };

    const auto g_vukah = seed_vanilla("Enemy_Vukah_Melee", 1, 0, 0);
    const auto g_untouched = seed_vanilla("Enemy_Untouched", 2, 0, 0);
    const auto g_far_base = seed_vanilla("Enemy_Far_Base", 3, 1, 0);

    std::array<uint8_t, fake::kRecordSize> untouched_srv_snap{}, untouched_cli_snap{};
    std::memcpy(untouched_srv_snap.data(), server.find_info(g_untouched.data()), untouched_srv_snap.size());
    std::memcpy(untouched_cli_snap.data(), client.find_info(g_untouched.data()), untouched_cli_snap.size());

    clones_boot();
#if HAVE_TEMPLATE_FLAGS
    assert(template_flags::arm(g_api, g_owner));
    store_set_template_flag_hook(&on_store_template_flags);
#endif

    // 1. Kiln template clone with farCulling:true and omitTransformReplication:true in its definition fields.
    std::string rep;
    const std::string clone_json = R"({
        "guid": "11111111-2222-4333-8444-555555555501",
        "name": "mod.sky_flyer",
        "base": "Enemy_Vukah_Melee",
        "fields": { "farCulling": true, "omitTransformReplication": true }
    })";
    const KilnResult r1 = clones_define(10, KILN_GD_TEMPLATES, clone_json, false, "test", &rep);
    if (r1 != KILN_OK) { std::fprintf(stderr, "clones_define 1 failed: %s\n", rep.c_str()); return 1; }
    uint8_t g_clone1[16]{};
    assert(guid_parse("11111111-2222-4333-8444-555555555501", g_clone1));
    const GEntry* e_clone1 = T.get(fnv1a(g_clone1, 16));
    assert(e_clone1 != nullptr);
    assert(reinterpret_cast<const uint8_t*>(e_clone1->addr)[0x0A] == 1);
    assert(reinterpret_cast<const uint8_t*>(e_clone1->addr)[0x0B] == 1);
    uint8_t* ti_clone1 = server.find_info(g_clone1);
    assert(ti_clone1 != nullptr);
    assert(ti_clone1[0xA5] == 1 && "clone farCulling must reach server TemplateInfo+0xa5");
    assert(ti_clone1[0xA7] == 1 && "clone omitTransformReplication must reach server TemplateInfo+0xa7");

    // 2. Clone of a farCulling=1 base that explicitly turns farCulling OFF.
    const std::string clone_off_json = R"({
        "guid": "11111111-2222-4333-8444-555555555502",
        "name": "mod.near_bird",
        "base": "Enemy_Far_Base",
        "fields": { "farCulling": false }
    })";
    assert(clones_define(10, KILN_GD_TEMPLATES, clone_off_json, false, "test", &rep) == KILN_OK);
    uint8_t g_clone2[16]{};
    assert(guid_parse("11111111-2222-4333-8444-555555555502", g_clone2));
    uint8_t* ti_clone2 = server.find_info(g_clone2);
    assert(ti_clone2 != nullptr);
    assert(ti_clone2[0xA5] == 0 && "clone farCulling:false must clear server TemplateInfo+0xa5");
    assert(server.find_info(g_far_base.data())[0xA5] == 1 && "base template must keep farCulling=1");

    // 3. CreatureBlock tweak path: clone registered first with farCulling=0, then a data-pack/tweak rule sets farCulling=true.
    const std::string block_clone_json = R"({
        "guid": "11111111-2222-4333-8444-555555555503",
        "name": "mod.block_creature",
        "base": "Enemy_Vukah_Melee",
        "fields": {}
    })";
    assert(clones_define(10, KILN_GD_TEMPLATES, block_clone_json, false, "block", &rep) == KILN_OK);
    uint8_t g_clone3[16]{};
    assert(guid_parse("11111111-2222-4333-8444-555555555503", g_clone3));
    const GEntry* e_clone3 = T.get(fnv1a(g_clone3, 16));
    assert(server.find_info(g_clone3)[0xA5] == 0);
    std::vector<std::string> errs;
    assert(apply_value(10, 100, KILN_GD_TEMPLATES, *e_clone3, "farCulling", gjson(true), "blocks:tweak", &errs) == 1);
    after_changes();
    assert(server.find_info(g_clone3)[0xA5] == 1 && "creature block tweak farCulling must reach server TemplateInfo+0xa5");

    // 4. Runtime gamedata edit on vanilla Enemy_Vukah_Melee (and hosted client world sync + unload revert).
    const GEntry* e_vukah = T.get(fnv1a(g_vukah.data(), 16));
    assert(server.find_info(g_vukah.data())[0xA5] == 0);
    const uint64_t keys_before = store_buff_revision(true), defs_before = store_buff_revision(false);
    assert(apply_value(11, 200, KILN_GD_TEMPLATES, *e_vukah, "farCulling", gjson(true), "runtime", &errs) == 1);
    assert(apply_value(11, 201, KILN_GD_TEMPLATES, *e_vukah, "omitTransformReplication", gjson(true), "runtime", &errs) == 1);
    after_changes();
    assert(store_buff_revision(true) == keys_before + 1 && "a changed template moves the player Buff room's keys, once per batch");
    assert(store_buff_revision(false) == defs_before && "and not its buff definitions");
    after_changes();
    assert(apply_value(11, 202, KILN_GD_TEMPLATES, *e_vukah, "farCulling", gjson(true), "runtime", &errs) == 1);
    after_changes();
    assert(store_buff_revision(true) == keys_before + 1 && "a batch that changes nothing moves nothing");
    assert(server.find_info(g_vukah.data())[0xA5] == 1 && "runtime gamedata farCulling must reach server TemplateInfo+0xa5");
    assert(server.find_info(g_vukah.data())[0xA7] == 1 && "runtime gamedata omitTransformReplication must reach server TemplateInfo+0xa7");

#if HAVE_TEMPLATE_FLAGS
    // Hosted client world catches up on its own Pre tick.
    assert(template_flags::has_pending_client());
    assert(template_flags::flush_client(client.world()) >= 2);
    assert(client.find_info(g_vukah.data())[0xA5] == 1);
    assert(client.find_info(g_vukah.data())[0xA7] == 1);
#endif

    // Unload owner 11 -> reverts runtime edits to exact original game bytes on both server and client!
    store_drop_owner(11);
    after_changes();
    assert(server.find_info(g_vukah.data())[0xA5] == 0 && "unload must restore server TemplateInfo+0xa5");
    assert(server.find_info(g_vukah.data())[0xA7] == 0 && "unload must restore server TemplateInfo+0xa7");
#if HAVE_TEMPLATE_FLAGS
    assert(template_flags::flush_client(client.world()) >= 2);
    assert(client.find_info(g_vukah.data())[0xA5] == 0);
    assert(client.find_info(g_vukah.data())[0xA7] == 0);
#endif

    // 4b. Two mods editing farCulling on one template: conflicting override and sequential unloads.
    assert(apply_value(21, 300, KILN_GD_TEMPLATES, *e_vukah, "farCulling", gjson(true), "modA", &errs) == 1);
    after_changes();
    assert(server.find_info(g_vukah.data())[0xA5] == 1);
    // Second mod overrides back to false (higher seq wins).
    assert(apply_value(22, 301, KILN_GD_TEMPLATES, *e_vukah, "farCulling", gjson(false), "modB", &errs) == 1);
    after_changes();
    assert(server.find_info(g_vukah.data())[0xA5] == 0 && "higher-seq modB must override modA in TemplateInfo");
    // Unload modB -> modA's farCulling=true must come back!
    store_drop_owner(22);
    after_changes();
    assert(server.find_info(g_vukah.data())[0xA5] == 1 && "unloading modB must restore modA farCulling=true");
    // Unload modA -> game's original 0 must come back!
    store_drop_owner(21);
    after_changes();
    assert(server.find_info(g_vukah.data())[0xA5] == 0 && "unloading last mod must restore original 0");
#if HAVE_TEMPLATE_FLAGS
    template_flags::flush_client(client.world());
    assert(client.find_info(g_vukah.data())[0xA5] == 0);
#endif

    // 4c. Single-slot revert (store_drop) and content transaction rollback mirror back to original 0.
    uint64_t txn = 0;
    assert(store_txn_begin(23, &txn));
    assert(apply_value(23, 400, KILN_GD_TEMPLATES, *e_vukah, "farCulling", gjson(true), "txn", &errs) == 1);
    after_changes();
    assert(server.find_info(g_vukah.data())[0xA5] == 1);
    std::string why;
    assert(store_txn_rollback(txn, &after_changes, nullptr, nullptr, &why) == TxnOutcome::Restored);
    assert(server.find_info(g_vukah.data())[0xA5] == 0 && "txn rollback must restore server TemplateInfo+0xa5");
#if HAVE_TEMPLATE_FLAGS
    template_flags::flush_client(client.world());
    assert(client.find_info(g_vukah.data())[0xA5] == 0);
#endif

    // 5. Untouched template kept 100% exact game bytes on BOTH worlds throughout.
    assert(std::memcmp(server.find_info(g_untouched.data()), untouched_srv_snap.data(), untouched_srv_snap.size()) == 0);
    assert(std::memcmp(client.find_info(g_untouched.data()), untouched_cli_snap.data(), untouched_cli_snap.size()) == 0);

    std::puts("template_flags_test (clones+store integration): PASS");
    return 0;
}

#endif

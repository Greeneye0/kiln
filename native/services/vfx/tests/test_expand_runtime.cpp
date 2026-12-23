// SPDX-License-Identifier: MIT
// expand_runtime.{h,cpp}: when the larger VFX table is written, what the read at VfxInitResources makes of it and what a
// mod can read about it. The real runtime and writer; only the game's memory and Kiln's service tables are stood in for.
#include "expand_runtime.h"

#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <set>
#include <string>
#include <utility>
#include <vector>

#include "../../../core/src/hooks_protect_internal.h"
#include "expand.h"
#include "kiln_hook.hpp"
#include "services/kiln_assets.h"
#include "services/kiln_assets_vfx.h"
#include "services/kiln_caps.h"

namespace {

using namespace kvx;
namespace ex = kvx::expansion;

int failures = 0, passes = 0;
void check(bool ok, const std::string& what) {
    if (ok) {
        ++passes;
        return;
    }
    ++failures;
    std::fprintf(stderr, "FAIL: %s\n", what.c_str());
}

constexpr uintptr_t kImage = 0x140000000, kSys = 0x600000000, kFrom = kImage + 0x19b800;
constexpr uintptr_t kMapSite = kImage + 0x19b873, kTableSite = kImage + 0x19b8ac, kPendingSite = kImage + 0x19b9f2;
constexpr uintptr_t kInit = kImage + 0x1b0ed0;
constexpr int64_t kState = 0x1b00;  // where this test's VFX system keeps its initialisation state
constexpr size_t kSysBytes = 0x2200;
constexpr uintptr_t kSecond = kSys + kSysBytes;  // another renderer's VFX system

struct World {
    std::vector<uint8_t> code = std::vector<uint8_t>(0x300, 0xcc), sys = std::vector<uint8_t>(2 * kSysBytes, 0);
    std::map<std::string, uintptr_t> symbols{{"caps/VfxMapReserveSite", kMapSite},
                                             {"caps/VfxTableAllocationSite", kTableSite},
                                             {"caps/VfxPendingResizeSite", kPendingSite},
                                             {"caps/VfxInitResources", kInit}};
    std::map<std::string, int64_t> constants{{"caps/vfx.table_stride", 0xc0}, {"caps/vfx.table_bytes", 0x60000},
                                             {"caps/vfx.pending_bits", 0x800}, {"caps/vfx.table_init_count", 0x800},
                                             {"caps/vfx.table_capacity", 0x800}, {"caps/vfx.map_limit_request", 0x800},
                                             {"caps/vfx.map", 0x1bd8}, {"caps/vfx.map_limit_relative", 0x50},
                                             {"vfx/map.cap", 0x1be8}, {"caps/vfx.table_capacity_offset", 0x1c40},
                                             {"caps/vfx.pending_count", 0x2100}, {"caps/vfx.table", 0x1c38},
                                             {"caps/vfx.alias", 0x2118}, {"caps/vfx.init_state", kState}};
    std::set<std::string> features{"caps.vfx.expansion_sites", "qualified/caps.vfx.expansion_sites"};
    std::map<KilnHandle, std::pair<uintptr_t, std::vector<uint8_t>>> backups;
    KilnHandle next = 1;
    int raw_patches = 0, code_patches = 0, patch_fail_at = -1;
    bool stuck = false;  // nothing that was written comes back: unpatch claims success, write refuses
    bool internal_hooks = true, assets_vfx = true, resources_started = false, hook_refused = false, held = false, guard = true;
    KilnMidFn mid = nullptr;
    void* mid_user = nullptr;
    bool state_unreadable = false;
    uintptr_t mid_target = 0;
    uint32_t (*room)(void*, uint32_t) = nullptr;
    void* room_user = nullptr;
    int room_registrations = 0;
    void (*ready)(void*) = nullptr;  // when_resources_ready
    void* ready_user = nullptr;
    bool ready_refused = false;
    int hooks = 0;  // hooks installed
    std::vector<uint32_t> live;                   // set_live_capacity
    std::vector<std::pair<uint32_t, bool>> read;  // Start::table_read
    uint32_t state = 0, reason = 0;               // the capability row
    std::string text;
    std::vector<std::string> log;

    int patches() const { return raw_patches + code_patches; }
    uint8_t* at(uintptr_t a, size_t n) {
        std::vector<uint8_t>& v = a >= kSys ? sys : code;
        const uintptr_t from = a >= kSys ? kSys : kFrom;
        if (a < from || a - from > v.size() || n > v.size() - (a - from)) return nullptr;
        return v.data() + (a - from);
    }
    void put(uintptr_t where, const char* hex) {
        uint8_t* out = at(where, 1);
        for (const char* p = hex; *p;) {
            if (*p == ' ') {
                ++p;
                continue;
            }
            unsigned v = 0;
            std::sscanf(p, "%2x", &v);
            *out++ = static_cast<uint8_t>(v);
            p += 2;
        }
    }
} w;

std::string s_of(KilnStr s) { return std::string(s.ptr, s.len); }

KilnResult read_mem(uintptr_t a, void* out, size_t n) {
    if (w.state_unreadable && a == kSys + kState) return KILN_ERR_NOT_FOUND;
    const uint8_t* p = w.at(a, n);
    if (!p) return KILN_ERR_NOT_FOUND;
    std::memcpy(out, p, n);
    return KILN_OK;
}
KilnResult write_mem(uintptr_t a, const void* in, size_t n) {
    if (w.stuck) return KILN_ERR_INTERNAL;
    uint8_t* p = w.at(a, n);
    if (!p) return KILN_ERR_NOT_FOUND;
    std::memcpy(p, in, n);
    return KILN_OK;
}
KilnResult do_patch(uintptr_t a, const void* in, size_t n, KilnHandle* out) {
    if (w.patches() - 1 == w.patch_fail_at) return KILN_ERR_INTERNAL;
    uint8_t* p = w.at(a, n);
    if (!p) return KILN_ERR_NOT_FOUND;
    w.backups[w.next] = {a, std::vector<uint8_t>(p, p + n)};
    std::memcpy(p, in, n);
    *out = w.next++;
    return KILN_OK;
}
KilnResult do_unpatch(KilnHandle h) {
    if (w.stuck) return KILN_OK;
    const auto it = w.backups.find(h);
    if (it == w.backups.end()) return KILN_ERR_NOT_FOUND;
    std::memcpy(w.at(it->second.first, it->second.second.size()), it->second.second.data(), it->second.second.size());
    w.backups.erase(it);
    return KILN_OK;
}

KilnHooksApi g_hooks_api{};
KilnHooksInternalApi g_internal_api{};
KilnAssetsApi g_assets_api{};
KilnAssetsVfxApi g_vfx_api{};
KilnCapsApi g_caps_api{};
KilnApi g_api{};

void tables() {
    g_hooks_api.header = {sizeof g_hooks_api, 2};
    g_hooks_api.read = &read_mem;
    g_hooks_api.write = &write_mem;
    g_hooks_api.patch = [](KilnOwner, uintptr_t a, const void* in, size_t n, KilnHandle* out) {
        ++w.raw_patches;
        return do_patch(a, in, n, out);
    };
    g_hooks_api.unpatch = &do_unpatch;
    g_hooks_api.mid2 = [](KilnOwner, uintptr_t target, const KilnHookOrder*, KilnMidFn fn, void* user, KilnHandle* out) -> KilnResult {
        if (w.hook_refused) return KILN_ERR_UNAVAILABLE;
        ++w.hooks;
        w.mid = fn, w.mid_user = user, w.mid_target = target;
        *out = 100;
        return KILN_OK;
    };
    g_hooks_api.revoke = [](KilnHandle) -> KilnResult { return KILN_OK; };
    g_internal_api.header = {sizeof g_internal_api, 2};
    g_internal_api.patch_code = [](uint64_t, uintptr_t a, const void* in, size_t n, KilnHandle* out) {
        ++w.code_patches;
        return do_patch(a, in, n, out);
    };
    g_internal_api.unpatch_code = &do_unpatch;
    g_assets_api.header = {sizeof g_assets_api, 1};
    g_assets_api.when_resources_ready = [](void (*fn)(void*), void* user) -> KilnResult {
        if (w.ready_refused) return KILN_ERR_UNAVAILABLE;
        w.ready = fn, w.ready_user = user;
        if (w.resources_started) fn(user);
        return KILN_OK;
    };
    g_vfx_api.header = {sizeof g_vfx_api, 1};
    g_vfx_api.set_room_request = [](KilnOwner, uint32_t (*fn)(void*, uint32_t), void* user) -> KilnResult {
        ++w.room_registrations;
        w.room = fn, w.room_user = user;
        return KILN_OK;
    };
    g_vfx_api.set_live_capacity = [](KilnOwner, uint32_t n) -> KilnResult {
        w.live.push_back(n);
        return KILN_OK;
    };
    g_caps_api.header = {sizeof g_caps_api, 1};
    g_caps_api.find = [](KilnStr, KilnCapRow* row) -> KilnResult {
        if (!w.held) return KILN_ERR_NOT_FOUND;
        row->state = KILN_CAP_UNAVAILABLE;
        row->reason = KILN_CAP_REASON_POLICY;
        row->text = KilnStr{KILN_CAP_GATE_TEXT "17a", sizeof(KILN_CAP_GATE_TEXT "17a") - 1};
        return KILN_OK;
    };
    g_caps_api.report = [](KilnOwner, KilnStr name, uint32_t state, uint32_t reason, KilnStr text) -> KilnResult {
        check(s_of(name) == "vfx.expanded_room", "only the expanded room's row is reported");
        w.state = state, w.reason = reason, w.text = s_of(text);
        return KILN_OK;
    };
    g_api.size = sizeof g_api;
    g_api.feature = [](KilnStr name) { return w.features.count(s_of(name)) != 0; };
    g_api.symbol = [](KilnStr name, uintptr_t* out) -> KilnResult {
        const auto it = w.symbols.find(s_of(name));
        if (it == w.symbols.end()) return KILN_ERR_NOT_FOUND;
        *out = it->second;
        return KILN_OK;
    };
    g_api.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        const auto it = w.constants.find(s_of(name));
        if (it == w.constants.end()) return KILN_ERR_NOT_FOUND;
        *out = it->second;
        return KILN_OK;
    };
    g_api.service = [](KilnStr name, uint32_t) -> const void* {
        const std::string n = s_of(name);
        if (n == KILN_HOOKS_SERVICE) return &g_hooks_api;
        if (n == KILN_HOOKS_INTERNAL_SERVICE) return w.internal_hooks ? &g_internal_api : nullptr;
        if (n == KILN_ASSETS_SERVICE) return &g_assets_api;
        if (n == KILN_ASSETS_VFX_SERVICE) return w.assets_vfx ? &g_vfx_api : nullptr;
        if (n == KILN_CAPS_SERVICE) return &g_caps_api;
        return nullptr;
    };
}

// A new process: the runtime forgets everything, the game has its stock code and an empty table.
void fresh() {
    ex::reset_for_test();
    w = World{};
    w.put(kMapSite, "48 8d 8b d8 1b 00 00 44 89 ab 68 1b 00 00 45 33 c9 41 b8 00 08 00 00 48 8b d6 e8 2e d5 ff ff");
    w.put(kTableSite,
          "ba 00 00 06 00 44 88 ad 90 08 00 00 41 b8 08 00 00 00 48 8b ce e8 ba 1b 6f 00 48 89 83 38 1c 00 00 b9 00 08 00 00 "
          "48 c7 83 40 1c 00 00 00 08 00 00");
    w.put(kPendingSite, "45 33 c9 44 88 6c 24 20 41 b8 00 08 00 00 48 8d 8b f8 20 00 00 48 8b d6 e8 71 9c ea ff");
}

void start(bool enabled = true) {
    ex::Start s;
    s.api = &g_api;
    s.owner = 7;
    s.enabled = enabled;
    s.guard_on = [] { return w.guard; };
    s.table_read = [](uint32_t limit, bool failed) { w.read.emplace_back(limit, failed); };
    ex::start(s);
}

// What the game's VFX system holds, as the constructor leaves it for a table of n.
void table(uint32_t n, uintptr_t sys = kSys) {
    const auto field = [sys](size_t offset, uint64_t v, size_t size) { std::memcpy(w.sys.data() + (sys - kSys) + offset, &v, size); };
    field(0x1c28, n, 4), field(0x1c40, n, 8), field(0x2100, n, 8), field(0x1be8, 2 * n, 8);
    field(0x1c38, 0xabc000, 8), field(0x2118, 0xabc000, 8);
}

// One of the five values as the constructor's code has it now.
void code_value(uintptr_t at, uint32_t v) { std::memcpy(w.at(at, sizeof v), &v, sizeof v); }

// The game's resource service is up: kiln.assets says so once, before the game makes its VFX system.
void resources() {
    if (!w.ready) return check(false, "nobody asked when the resources start");
    w.resources_started = true;
    w.ready(w.ready_user);
}
int times(const char* part) {
    int n = 0;
    for (const auto& line : w.log) n += line.find(part) != std::string::npos;
    return n;
}

// One call of VfxInitResources with the system in state `state`.
void frame(uint8_t state, uintptr_t sys = kSys) {
    if (!w.mid) {
        check(false, "no read is installed");
        return;
    }
    w.sys[(sys - kSys) + kState] = state;
    KilnRegisters r{};
    r.rcx = sys;
    w.mid(&r, w.mid_user);
}

bool logged(const char* part) {
    for (const auto& line : w.log)
        if (line.find(part) != std::string::npos) return true;
    return false;
}
bool has(const std::string& s, const char* part) { return s.find(part) != std::string::npos; }

void test_ready_and_written() {
    fresh();
    start();
    check(w.hooks == 0 && w.room && w.room_registrations == 1, "the room request is registered, and the game's code is as it was: no hook");
    check(w.patches() == 0 && ex::growable() == kExpandedResources, "nothing is written before a mod needs it");
    check(w.state == KILN_CAP_AVAILABLE && w.reason == KILN_CAP_REASON_NONE &&
              has(w.text, "this start's effect table holds 2048, the next start can hold 4096"),
          "the row names this start's 2048 and the next start's 4096: " + w.text);
    check(ex::room_for(2048) == kStockResources && w.patches() == 0 && w.hooks == 0, "what the game's table holds needs no write and no hook");
    check(ex::places() == kStockResources, "the table of this start: 2,048");
    ex::note_game(1611);
    check(w.room(w.room_user, 2049) == kExpandedResources && w.code_patches == 5 && w.raw_patches == 0,
          "one more writes the five values, through kiln.internal.hooks");
    check(w.hooks == 1 && w.mid_target == kInit, "and installs the read of the table at VfxInitResources");
    check(has(w.text, "holds 4096, the next start can hold 4096") && w.state == KILN_CAP_AVAILABLE, "the row then says 4096: " + w.text);
    check(ex::places() == kExpandedResources, "and 4,096 once it is written: what the effect data store gives blocks for");
    check(ex::room_for(3000) == kExpandedResources && ex::room_for(5) == kExpandedResources && w.patches() == 5,
          "once written it stays, and is not written again");
    check(w.hooks == 1, "nor hooked again");
    resources();
    check(w.hooks == 1 && !logged("the game's effect table holds"), "the resources start: the read will say what the table holds");

    table(4096);
    frame(0);
    check(w.live == std::vector<uint32_t>{4096} && w.read == std::vector<std::pair<uint32_t, bool>>{{4096, false}},
          "the live table is handed to kiln.assets and the ledger");
    check(logged("the game's effect table holds 4096 (2048 without Kiln): 1611 the game's, 2485 for mods"), "the counts are logged");
    frame(0);
    check(w.live.size() == 1, "one read for one renderer");
    frame(1);
    frame(2);
    check(w.live.size() == 1, "other states read nothing");
    frame(0);
    check(w.live.size() == 2, "a new renderer is read again");
}

void test_no_internal_hooks() {
    fresh();
    w.internal_hooks = false;
    start();
    check(ex::room_for(2049) == kExpandedResources && w.raw_patches == 5 && w.code_patches == 0, "without it kiln.hooks patches");
}

// An ordinary start: at most 437 mod effects, no other loader. Nothing is hooked and nothing written, as before the larger table was
// there, and everything that is told about the table is settled once the game's resources start.
void test_not_needed() {
    fresh();
    const auto original = w.code;
    start();
    ex::note_game(1611);
    check(ex::room_for(1611 + 437) == kStockResources, "437 mod effects fit the game's table");
    check(!logged("the game's effect table holds"), "a mod can still ask for more: nothing is said yet");
    resources();
    check(w.hooks == 0 && w.patches() == 0 && w.code == original, "no hook, no write");
    check(w.live.empty() && w.read.empty(), "kiln.assets and the ledger keep their own number, the one of the game's code");
    check(ex::places() == kStockResources, "the store's allocator keeps the game's number");
    check(times("the game's effect table holds") == 1, "the line comes once");
    w.ready(w.ready_user);
    check(times("the game's effect table holds") == 1, "and not again");
    check(ex::room_for(3000) == kStockResources && w.hooks == 0 && w.patches() == 0, "after that nothing is written or hooked any more");
    check(ex::growable() == kExpandedResources && w.state == KILN_CAP_AVAILABLE && has(w.text, "holds 2048, the next start can hold 4096"),
          "the next start can still be larger: " + w.text);
    check(logged("holds 2048: 1611 the game's, 437 for mods (Kiln makes it 4096 when mods need more)"), "the counts are logged");
}

void test_live_check_fails() {
    fresh();
    start();
    ex::note_game(1611);
    check(ex::room_for(2500) == kExpandedResources, "written");
    table(2048);  // the game did not build the table Kiln asked for
    frame(0);
    check(w.live == std::vector<uint32_t>{2048} && w.read == std::vector<std::pair<uint32_t, bool>>{{2048, true}},
          "kiln.assets and the ledger get the number the game really holds");
    check(ex::growable() == 0 && ex::room_for(3000) == kStockResources, "no larger table in this process after that");
    check(w.state == KILN_CAP_UNAVAILABLE && w.reason == KILN_CAP_REASON_FAULTED &&
              has(w.text, "holds 2048, the next start can hold 2048"),
          "the row says so: " + w.text);
    check(logged("the larger effect table is off") && logged("room for 437 mod effects"), "and so does the log");
}

// A second renderer is read on its own, also while the first is still waiting for its lists.
void test_two_renderers() {
    fresh();
    start();
    ex::room_for(2500);
    table(4096), table(2048, kSecond);
    frame(0);
    frame(0, kSecond);
    check(w.live == std::vector<uint32_t>{4096, 2048}, "the second renderer's own table is what its list is cut to");
    frame(0, kSecond);
    check(w.live.size() == 2, "each once");
    frame(2);  // the first is ready; the second still waits
    frame(0, kSecond);
    check(w.live.size() == 2, "another renderer past its listing changes nothing");
}

// The state byte cannot be read: the table is still answered for, so what is left out has its line.
void test_state_unreadable() {
    fresh();
    start();
    ex::room_for(2500);
    table(4096);
    w.state_unreadable = true;
    frame(0);
    frame(0);
    check(w.live == std::vector<uint32_t>{4096} && w.read.size() == 1, "read once, as a system that has not listed yet");
}

// Another module changed the constructor's code after Kiln, or before it: no more is listed than the records it makes, although
// the system says 4,096 everywhere.
void test_code_changed() {
    for (const uintptr_t at : {kTableSite + 0x22, kTableSite + 0x01}) {
        fresh();
        start();
        check(ex::room_for(2500) == kExpandedResources, "written");
        code_value(at, at == kTableSite + 0x22 ? 0x800 : 0x60000);
        table(4096);
        frame(0);
        check(w.live == std::vector<uint32_t>{2048} && w.read == std::vector<std::pair<uint32_t, bool>>{{2048, true}} && ex::growable() == 0,
              "a value put back after Kiln: the table counts as the stock one, and as a failed check");
        check(ex::places() == kStockResources, "and the store's allocator gets the game's number");
    }
    fresh();  // another loader's own table of 4,096, there before Kiln
    for (const uintptr_t at : {kPendingSite + 0x0a, kTableSite + 0x22, kTableSite + 0x2d, kMapSite + 0x13}) code_value(at, 0x1000);
    code_value(kTableSite + 0x01, 0xc0000);
    start();
    check(w.hooks == 1 && w.mid_target == kInit, "a table that is not the game's own is read, also when no mod needs more");
    check(ex::room_for(2500) == kStockResources && w.patches() == 0, "a table another loader made is not written over");
    resources();
    check(w.hooks == 1 && !logged("the game's effect table holds"), "read once, and what it holds is said by the read");
    check(ex::places() == kExpandedResources, "the store's allocator needs a block for each of its places too");
    table(4096);
    frame(0);
    check(w.live == std::vector<uint32_t>{4096} && w.read == std::vector<std::pair<uint32_t, bool>>{{0, true}, {4096, false}},
          "and is used as it is: Kiln makes no larger one, and what it holds is read");
}

// Every one of the five values counts, also one that is changed only after Kiln's start.
void test_foreign_value() {
    for (const uintptr_t at : {kTableSite + 0x01, kPendingSite + 0x0a, kTableSite + 0x22, kTableSite + 0x2d, kMapSite + 0x13}) {
        for (const bool later : {false, true}) {
            fresh();
            const auto change = [&] { code_value(at, at == kTableSite + 0x01 ? 0x90000 : 0xc00); };
            if (!later) change();
            start();
            check(w.hooks == (later ? 0 : 1), "changed before Kiln: read from the start on");
            if (later) change();
            resources();
            check(w.hooks == 1 && w.patches() == 0, std::string("one value that is not the game's: the table is read, ") + (later ? "changed after" : "before") + " Kiln");
            table(2048);
            frame(0);
            check(w.live == std::vector<uint32_t>{2048} && w.read.size() == 1 && times("the game's effect table holds") == 1, "and said once");
        }
    }
    fresh();
    code_value(kMapSite + 0x13, 0x1000);
    start(false);
    check(w.hooks == 1, "\"expandedRoom\": false: another loader's table is read all the same");
    fresh();
    w.symbols.erase("caps/VfxTableAllocationSite");
    start();
    resources();
    check(w.hooks == 0 && logged("the game's effect table holds"), "values that do not resolve say nothing about another loader: no hook");
}

// The larger table without its read is not written: Kiln would list effects by a number nobody looked at.
void test_read_refused() {
    fresh();
    const auto original = w.code;
    w.hook_refused = true;
    start();
    ex::note_game(1611);
    check(ex::growable() == kExpandedResources && w.state == KILN_CAP_AVAILABLE, "nobody asked yet: possible");
    check(ex::room_for(3000) == kStockResources && w.patches() == 0 && w.code == original, "the read is refused: nothing is written");
    check(ex::growable() == 0 && w.state == KILN_CAP_UNAVAILABLE && w.reason == KILN_CAP_REASON_FAULTED && has(w.text, "could not be installed") &&
              has(w.text, "holds 2048, the next start can hold 2048"),
          "and why: " + w.text);
    check(w.read == std::vector<std::pair<uint32_t, bool>>{{0, true}}, "the ledger hears that no larger table comes");
    resources();
    check(logged("the larger effect table is off") && logged("the larger effect table is off: the read of the game's VFX table could not be installed; room for"),
          "and the log says what is left");
}

// What the effect data store's allocator is made for: the table the game's code makes, whoever wrote it, never below the game's
// number and never above what Kiln knows.
void test_places() {
    const uintptr_t counts[] = {kPendingSite + 0x0a, kTableSite + 0x22, kTableSite + 0x2d, kMapSite + 0x13};
    const auto all = [&](uint32_t n) {
        for (const uintptr_t at : counts) code_value(at, n);
        code_value(kTableSite + 0x01, n * 0xc0);
    };
    fresh();
    all(0x1000);
    check(ex::places() == kStockResources, "before start(): the game's number");
    start();
    all(0x2000);
    check(ex::places() == kExpandedResources, "another loader's 8,192: what Kiln knows");
    all(0x400);
    check(ex::places() == kStockResources, "a smaller table: the game's number");
    for (const uintptr_t at : counts) {
        all(0x1000);
        code_value(at, 0x800);
        check(ex::places() == kStockResources, "one value left at the game's: the game's number");
    }
    fresh();
    w.symbols.erase("caps/VfxTableAllocationSite");
    start();
    check(ex::places() == kStockResources, "code that cannot be read: the game's number");
    fresh();
    start();
    ex::room_for(2500);
    w.symbols.erase("caps/VfxTableAllocationSite");
    check(ex::places() == kExpandedResources, "the same once Kiln wrote it: Kiln's");
}

// An older kiln.assets, whose table ends before the members the larger table needs: nothing past its end is touched, and the start's
// own build still has the larger table.
void test_older_assets() {
    for (const size_t size : {offsetof(KilnAssetsVfxApi, set_room_request), offsetof(KilnAssetsVfxApi, set_live_capacity)}) {
        fresh();
        g_vfx_api.header.size = static_cast<uint32_t>(size);
        const bool room = size > offsetof(KilnAssetsVfxApi, set_room_request);
        start();
        check(w.room_registrations == (room ? 1 : 0) && ex::register_room_request() == room, "the room request only where the table has it");
        table(4096);
        check(ex::room_for(2500) == kExpandedResources, "the table is still written for the start's build");
        frame(0);
        check(w.live.empty() && w.read == std::vector<std::pair<uint32_t, bool>>{{4096, false}}, "the live number goes to the ledger only");
    }
    g_vfx_api.header.size = sizeof g_vfx_api;
}

void test_env_lowers_only() {
    fresh();
    start();
    ex::room_for(2500);
    table(4096);
    setenv("KILN_VFX_TEST_LIVE_LIMIT", "9000", 1);
    frame(0);
    check(w.live == std::vector<uint32_t>{4096}, "the test variable never raises the number");
    frame(1);
    setenv("KILN_VFX_TEST_LIVE_LIMIT", "3000", 1);
    frame(0);
    unsetenv("KILN_VFX_TEST_LIVE_LIMIT");
    check(w.live.back() == 3000 && w.read.back() == std::pair<uint32_t, bool>{3000, true}, "it lowers it, as a failed check");
}

void test_late() {
    for (const bool known : {true, false}) {
        fresh();
        w.resources_started = known, w.ready_refused = !known;
        start();
        check(ex::room_for(3000) == kStockResources && w.patches() == 0 && w.hooks == 0,
              known ? "the game's resources are starting: nothing is written or hooked"
                    : "kiln.assets cannot say when they start: nothing is written or hooked");
        check(ex::growable() == kExpandedResources, "the next start still can");
        check(ex::places() == kStockResources, "the store's allocator keeps the game's number");
    }
}

void test_off() {
    struct Case {
        const char* what;
        void (*set)();
        bool enabled;
        uint32_t reason;
        const char* text;
    };
    const Case cases[] = {
        {"the player's switch", [] {}, false, KILN_CAP_REASON_POLICY, "\"expandedRoom\" is false"},
        {"held by the gate", [] { w.held = true; }, true, KILN_CAP_REASON_POLICY, "held by the client gate"},
        {"the sites do not resolve", [] { w.features.erase("caps.vfx.expansion_sites"); }, true, KILN_CAP_REASON_SYMBOL_MISSING,
         "did not resolve"},
        {"the build is not checked", [] { w.features.erase("qualified/caps.vfx.expansion_sites"); }, true, KILN_CAP_REASON_POLICY,
         "not checked on this game build"},
        {"no guard", [] { w.guard = false; }, true, KILN_CAP_REASON_FAULTED, "the VFX guard is off"},
        {"no init symbol", [] { w.symbols.erase("caps/VfxInitResources"); }, true, KILN_CAP_REASON_SYMBOL_MISSING, "cannot be read"},
        {"no state offset", [] { w.constants.erase("caps/vfx.init_state"); }, true, KILN_CAP_REASON_SYMBOL_MISSING, "cannot be read"},
    };
    for (const Case& c : cases) {
        fresh();
        c.set();
        start(c.enabled);
        const std::string name = c.what;
        check(ex::room_for(3000) == kStockResources && w.patches() == 0 && ex::growable() == 0, name + ": nothing is written");
        check(ex::places() == kStockResources, name + ": the store's allocator keeps the game's number");
        check(w.state == KILN_CAP_UNAVAILABLE && w.reason == c.reason && has(w.text, c.text) &&
                  has(w.text, "holds 2048, the next start can hold 2048"),
              name + ": the row says why: " + w.text);
        check(logged("the larger effect table is off"), name + ": logged");
        check(w.room != nullptr, name + ": the request is still answered");
        ex::note_game(1611);
        resources();
        check(w.hooks == 0 && w.live.empty() && w.read.empty(), name + ": no hook, also when mods want more");
        check(logged(("the larger effect table is off: " + w.text.substr(0, w.text.find(": this start's")) + "; room for 437 mod effects").c_str()),
              name + ": the line says what is left");
    }
}

void test_write_refused() {
    fresh();
    w.put(kPendingSite, "45 33 c9 44 88 6c 24 20 41 b8 00 09 00 00 48 8d 8b f8 20 00 00 48 8b d6 e8 71 9c ea ff");
    const auto before = w.code;
    start();
    check(ex::room_for(3000) == kStockResources && w.patches() == 0 && w.code == before, "bytes that are not stock: nothing is written");
    check(ex::growable() == 0 && w.reason == KILN_CAP_REASON_FAULTED && has(w.text, "is not the stock value"), "and why: " + w.text);
    for (int k = 0; k < static_cast<int>(ex::kSiteCount); ++k) {
        fresh();
        const auto original = w.code;
        w.patch_fail_at = k;
        start();
        check(ex::room_for(3000) == kStockResources && w.code == original && ex::growable() == 0 &&
                  has(w.text, "could not be written"),
              "write " + std::to_string(k + 1) + " fails: undone, and no larger table");
        check(ex::places() == kStockResources, "write " + std::to_string(k + 1) + " fails: the store's allocator keeps the game's number");
        check(w.read == std::vector<std::pair<uint32_t, bool>>{{0, true}}, "write " + std::to_string(k + 1) + " fails: the ledger hears that no larger table comes");
        w.patch_fail_at = -1;
        check(ex::room_for(3000) == kStockResources && w.code == original, "it is not tried again");
    }
    // A write fails and nothing written before it comes back: the map's own number is written last, so the table still takes 2,048.
    for (int k = 1; k < static_cast<int>(ex::kSiteCount); ++k) {
        fresh();
        w.patch_fail_at = k, w.stuck = true;
        start();
        const std::string name = "write " + std::to_string(k + 1) + " fails and stays half done: ";
        check(ex::room_for(3000) == kStockResources && ex::growable() == 0 && has(w.text, "not all of it undone"), name + "no larger table, and why: " + w.text);
        check(ex::places() == kStockResources, name + "the store's allocator keeps the game's number");
        table(4096);
        const uint32_t stock = 2048;
        std::memcpy(w.sys.data() + 0x1c28, &stock, sizeof stock);
        frame(0);
        check(w.live == std::vector<uint32_t>{2048} && !w.read.empty() && w.read.back() == std::pair<uint32_t, bool>{2048, false}, name + "the map takes 2,048");
    }
}

void test_assets_later() {
    fresh();
    check(!ex::register_room_request() && ex::room_for(3000) == kStockResources && ex::growable() == 0, "nothing before start()");
    w.assets_vfx = false;
    start();
    check(w.room_registrations == 0 && !ex::register_room_request(), "kiln.assets' VFX service is not there yet");
    w.assets_vfx = true;
    check(w.hooks == 0, "and no hook");
    check(ex::register_room_request() && ex::register_room_request() && w.room_registrations == 1, "registered once, later");
    start(false);
    check(ex::growable() == kExpandedResources && w.room_registrations == 1, "a second start() changes nothing");
}

}  // namespace

namespace kvx {
void vlog(int, const char* fmt, ...) {
    char line[512];
    va_list args;
    va_start(args, fmt);
    std::vsnprintf(line, sizeof line, fmt, args);
    va_end(args);
    w.log.emplace_back(line);
}
}  // namespace kvx

int main() {
    tables();
    test_ready_and_written();
    test_no_internal_hooks();
    test_not_needed();
    test_live_check_fails();
    test_two_renderers();
    test_state_unreadable();
    test_code_changed();
    test_foreign_value();
    test_read_refused();
    test_places();
    test_older_assets();
    test_env_lowers_only();
    test_late();
    test_off();
    test_write_refused();
    test_assets_later();
    ex::reset_for_test();
    std::printf("vfx expansion runtime: %d passed, %d failed\n", passes, failures);
    return failures != 0;
}

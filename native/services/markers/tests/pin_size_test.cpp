// SPDX-License-Identifier: MIT
// Host tests of the player's own map pin size (pin_size.h / pin_size.cpp; kiln.markers.map v4; GitHub #330):
// pure owner ordering and draw-item scaling, an own pin against a Kiln map row and a game row with the same pin icon,
// restoring the size after a normal draw and after an exception unwind, two mods and owner retirement order, bad
// numbers, unavailable states (dedicated server, missing feature/constants/hooks), lazy hook installation and hook
// refusal rollback.
#include <algorithm>
#include <cmath>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <limits>
#include <map>
#include <stdexcept>
#include <string>
#include <vector>

#include "check.h"
#include "game_functions/markers.g.h"
#include "glue.h"
#include "map_list.h"
#include "pin_size.h"
#include "services/kiln_hooks.h"

namespace kmk {

Glue g;

struct ReportRow {
    uint32_t state = 0;
    uint32_t reason = 0;
    std::string text;
};
static std::map<std::string, ReportRow> g_reports;
static std::vector<std::string> g_logs;

void logf(int32_t, const char* fmt, ...) {
    char buf[512];
    va_list v;
    va_start(v, fmt);
    const int n = std::vsnprintf(buf, sizeof buf, fmt, v);
    va_end(v);
    if (n > 0) g_logs.emplace_back(buf);
}

void report(const char* name, uint32_t state, uint32_t reason, const char* text) {
    g_reports[name] = ReportRow{state, reason, text ? text : ""};
}

}  // namespace kmk

namespace {

namespace gf = kiln::gate::functions;
using kmk::PinScales;
using kmk::PinSizeLayout;
using kmk::PinSizeSaved;

constexpr uint32_t kItemSizeOff = 0x40;
constexpr uint32_t kOwnPinOff = 0x88;
constexpr uint32_t kEntrySize = 0xA0;
constexpr uint32_t kPinIconType = 0x55AA1234u;

float read_f32(const uint8_t* buf, uint32_t off) {
    float v = 0;
    std::memcpy(&v, buf + off, sizeof v);
    return v;
}

void write_f32(uint8_t* buf, uint32_t off, float v) { std::memcpy(buf + off, &v, sizeof v); }

// ---- fake KilnApi / KilnHooksApi / KilnGateFunctionsApi -----------------------------------------------------------------

struct SubRec {
    KilnHandle handle = 0;
    uint32_t func_id = 0;
    uint32_t phase = 0;
    int32_t priority = 0;
    KilnGameFuncFn fn = nullptr;
    void* user = nullptr;
    KilnGameFuncDestroyFn destroy = nullptr;
    KilnGameFuncDisabledFn on_disabled = nullptr;
    uint32_t flags = 0;
    uint64_t seq = 0;
    bool active = true;
};

struct FakeEnv {
    bool feature_qualified = true;
    bool gf_resolved = true;
    bool has_hooks = true;
    bool hooks_retire_ok = true;
    bool fail_before_sub = false;
    bool fail_after_sub = false;
    std::map<std::string, int64_t> constants;
    KilnOwnerRetiringFn retire_cb = nullptr;
    void* retire_user = nullptr;
    std::vector<SubRec> subs;
    std::vector<uint32_t> install_phases;
    KilnHandle next_handle = 1;
    uint64_t next_seq = 1;
} F;

std::string sv(KilnStr s) { return s.ptr ? std::string(s.ptr, s.len) : std::string(); }

KilnHooksApi g_hooks{};
KilnGateFunctionsApi g_gfa{};
KilnApi g_api{};

KilnResult KILN_CALL fake_subscribe_retiring(KilnOwner, KilnOwnerRetiringFn fn, void* user, KilnHandle* out) {
    if (!F.hooks_retire_ok) return KILN_ERR_UNAVAILABLE;
    F.retire_cb = fn;
    F.retire_user = user;
    if (out) *out = 42;
    return KILN_OK;
}

bool KILN_CALL fake_feature(KilnStr name) {
    return sv(name) == "qualified/markers.map_pin_size" && F.feature_qualified;
}

KilnResult KILN_CALL fake_constant(KilnStr name, int64_t* out) {
    const auto it = F.constants.find(sv(name));
    if (it == F.constants.end()) return KILN_ERR_NOT_FOUND;
    *out = it->second;
    return KILN_OK;
}

const void* KILN_CALL fake_service(KilnStr name, uint32_t) {
    if (sv(name) == KILN_HOOKS_SERVICE) return F.has_hooks ? &g_hooks : nullptr;
    if (sv(name) == KILN_GATE_FUNCTIONS_SERVICE) return &g_gfa;
    return nullptr;
}

KilnResult KILN_CALL fake_gf_info(uint32_t func_id, KilnGameFuncInfo* out) {
    if (func_id != gf::markers::mapIconDraw::kStableId || !F.gf_resolved) return KILN_ERR_NOT_FOUND;
    out->state = KILN_GF_STATE_RESOLVED;
    out->address = 0x140D941F0ull;
    return KILN_OK;
}

KilnResult KILN_CALL fake_gf_subscribe(KilnOwner owner, const KilnGameFuncSubDesc* desc, KilnGameFuncFn fn, void* user,
                                       KilnHandle* out) {
    if (desc->func_id != gf::markers::mapIconDraw::kStableId) return KILN_ERR_NOT_FOUND;
    if (desc->phase == KILN_GF_PHASE_AFTER && F.fail_after_sub) return KILN_ERR_UNAVAILABLE;
    if (desc->phase == KILN_GF_PHASE_BEFORE && F.fail_before_sub) return KILN_ERR_UNAVAILABLE;
    const KilnHandle h = F.next_handle++;
    const KilnGameFuncDisabledFn on_dis =
        desc->size >= offsetof(KilnGameFuncSubDesc, on_disabled) + sizeof desc->on_disabled ? desc->on_disabled : nullptr;
    F.install_phases.push_back(desc->phase);
    F.subs.push_back(
        {h, desc->func_id, desc->phase, desc->priority, fn, user, desc->destroy_user, on_dis, desc->flags, F.next_seq++, true});
    (void)owner;
    *out = h;
    return KILN_OK;
}

KilnResult KILN_CALL fake_gf_unsubscribe(KilnHandle h) {
    for (auto& s : F.subs) {
        if (s.handle == h && s.active) {
            s.active = false;
            if (s.destroy && s.user) s.destroy(s.user);
            s.user = nullptr;
            return KILN_OK;
        }
    }
    return KILN_ERR_NOT_FOUND;
}

void cleanup_subs() {
    for (auto& s : F.subs) {
        if (s.active) {
            s.active = false;
            if (s.destroy && s.user) s.destroy(s.user);
            s.user = nullptr;
        }
    }
    F.subs.clear();
    F.install_phases.clear();
}

void reset_env() {
    F.feature_qualified = true;
    F.gf_resolved = true;
    F.has_hooks = true;
    F.hooks_retire_ok = true;
    F.fail_before_sub = false;
    F.fail_after_sub = false;
    F.constants = {{"markers/item.size", kItemSizeOff},
                   {"markers/entry.own_pin", kOwnPinOff},
                   {"markers/entry.size", kEntrySize}};
    F.retire_cb = nullptr;
    F.retire_user = nullptr;
    kmk::g_reports.clear();
    kmk::g_logs.clear();

    g_hooks = {};
    g_hooks.header = {sizeof g_hooks, KILN_HOOKS_VERSION};
    g_hooks.subscribe_owner_retiring = &fake_subscribe_retiring;

    g_gfa = {};
    g_gfa.header = {sizeof g_gfa, KILN_GATE_FUNCTIONS_VERSION};
    g_gfa.info = &fake_gf_info;
    g_gfa.subscribe = &fake_gf_subscribe;
    g_gfa.unsubscribe = &fake_gf_unsubscribe;

    g_api = {};
    g_api.size = sizeof g_api;
    g_api.abi_version = KILN_ABI_VERSION;
    g_api.feature = &fake_feature;
    g_api.constant = &fake_constant;
    g_api.service = &fake_service;

    kmk::g = {};
    kmk::g.api = &g_api;
    kmk::g.owner = 1;
    kmk::g.side = KILN_SIDE_CLIENT;
    kmk::g.client_post = true;
    gf::bind(&g_gfa);
}

// Dispatches markers.mapIconDraw as game_functions_core.cpp does: BEFORE (priority DESC, seq ASC), original,
// AFTER (priority ASC, seq DESC; only subscribers reached if cancelled), running AFTER with KILN_GF_CALL_UNWINDING
// when the original throws.
template <typename OriginalFn>
void dispatch_draw(void* canvas, const void* entry, void* item, OriginalFn&& orig) {
    KilnCallFrame frame{};
    frame.gpr[0] = reinterpret_cast<uint64_t>(canvas);
    frame.gpr[1] = reinterpret_cast<uint64_t>(entry);
    frame.gpr[2] = reinterpret_cast<uint64_t>(item);
    KilnGameFuncCall call{};
    call.size = sizeof call;
    call.func_id = gf::markers::mapIconDraw::kStableId;
    call.frame = &frame;

    // Snapshot handles so recursive draws see a stable plan even if subscriptions exist in F.subs.
    std::vector<SubRec> befores, afters;
    for (const auto& s : F.subs) {
        if (!s.active || s.func_id != call.func_id) continue;
        if (s.phase == KILN_GF_PHASE_BEFORE) befores.push_back(s);
        else if (s.phase == KILN_GF_PHASE_AFTER) afters.push_back(s);
    }
    auto outer = [](const SubRec& a, const SubRec& b) {
        return a.priority != b.priority ? a.priority > b.priority : a.seq < b.seq;
    };
    std::sort(befores.begin(), befores.end(), outer);
    std::sort(afters.begin(), afters.end(), [&](const SubRec& a, const SubRec& b) { return outer(b, a); });

    const SubRec* canceller = nullptr;
    for (const auto& s : befores) {
        call.handle = s.handle;
        s.fn(&call, s.user);
        if (call.flags & KILN_GF_CALL_CANCELLED) {
            canceller = &s;
            break;
        }
    }

    auto run_after = [&](bool unwinding) {
        if (unwinding) call.flags |= KILN_GF_CALL_UNWINDING;
        for (const auto& s : afters) {
            if (canceller && !outer(s, *canceller) && s.priority != canceller->priority) continue;
            call.handle = s.handle;
            s.fn(&call, s.user);
        }
    };

    if (!canceller) {
        try {
            orig(reinterpret_cast<void*>(frame.gpr[0]), reinterpret_cast<const void*>(frame.gpr[1]),
                 reinterpret_cast<void*>(frame.gpr[2]));
        } catch (...) {
            run_after(true);
            throw;
        }
    }
    run_after(false);
}

void simulate_owner_fault_disable() {
    for (auto& s : F.subs) {
        if (!s.active) continue;
        s.active = false;
        if (s.on_disabled) s.on_disabled(s.handle, s.user);
        if (s.destroy && s.user) s.destroy(s.user);
        s.user = nullptr;
    }
}

// Encodes one Kiln map row with a custom-pin icon type through the real map_list.cpp encoder.
std::vector<uint8_t> make_kiln_row(uint32_t icon_type) {
    kmk::MapLayout l{};
    l.header = 0x100;
    l.capacity = 16;
    l.entry_size = kEntrySize;
    l.position = 0x10;
    l.z = 0x20;
    l.type = 0x30;
    l.visibility = 0x34;
    l.color = 0x80;
    const kmk::MapRow row = kmk::map_row(100.0, 20.0, 200.0, icon_type, KILN_MARKER_LABEL_NONE, {}, false, 0xFF0000FFu, true);
    std::vector<uint8_t> entry(kEntrySize, 0xCC);
    kmk::encode_entry(entry.data(), l, row);
    return entry;
}

// ---- test cases ----------------------------------------------------------------------------------------------------------

void test_pure_scales_and_order() {
    kmk_test::begin();
    PinScales s;
    CHECK(s.current() == 1.0);
    CHECK(!s.any());

    CHECK_EQ(s.set(10, 0.5), KILN_OK);
    CHECK(s.current() == 0.5);
    CHECK(s.any());

    CHECK_EQ(s.set(20, 0.25), KILN_OK);
    CHECK(s.current() == 0.25);

    // second call by owner 10 replaces its own and becomes newest
    CHECK_EQ(s.set(10, 0.75), KILN_OK);
    CHECK(s.current() == 0.75);

    // clearing owner 10 restores owner 20
    CHECK_EQ(s.set(10, 0.0), KILN_OK);
    CHECK(s.current() == 0.25);
    CHECK(s.any());

    // live owner 10 can set again; setting 1.0 overrides owner 20's 0.25
    CHECK_EQ(s.set(10, 1.0), KILN_OK);
    CHECK(s.current() == 1.0);
    CHECK(s.any());

    // retiring owner 10 restores owner 20 and rejects later sets
    s.drop(10);
    CHECK(s.current() == 0.25);
    CHECK_EQ(s.set(10, 2.0), KILN_ERR_REVOKED);
    CHECK_EQ(s.set(10, 0.0), KILN_ERR_REVOKED);
    CHECK(s.current() == 0.25);

    // retiring owner 20 restores default 1.0
    s.drop(20);
    CHECK(s.current() == 1.0);
    CHECK(!s.any());
    kmk_test::end("pure_scales_and_order");
}

void test_pure_begin_end() {
    kmk_test::begin();
    const PinSizeLayout layout{kItemSizeOff, kOwnPinOff};
    std::vector<uint8_t> own_entry(kEntrySize, 0);
    own_entry[kOwnPinOff] = 1;
    std::memcpy(own_entry.data() + 0x30, &kPinIconType, sizeof kPinIconType);

    std::vector<uint8_t> kiln_entry = make_kiln_row(kPinIconType);
    CHECK_EQ(kiln_entry[kOwnPinOff], 0);  // Kiln's own encoded rows leave the own-pin byte 0

    std::vector<uint8_t> game_entry(kEntrySize, 0);
    std::memcpy(game_entry.data() + 0x30, &kPinIconType, sizeof kPinIconType);

    std::vector<uint8_t> bad_flag_entry(kEntrySize, 0);
    bad_flag_entry[kOwnPinOff] = 2;

    std::vector<uint8_t> item(0x80, 0x5A);
    write_f32(item.data(), kItemSizeOff, 70.0f);
    PinSizeSaved saved{};

    // own pin scales and restores verbatim
    CHECK(kmk::pin_size_begin(layout, own_entry.data(), item.data(), 0.5, &saved));
    CHECK(saved.item == item.data());
    CHECK(saved.value == 70.0f);
    CHECK(read_f32(item.data(), kItemSizeOff) == 35.0f);
    CHECK_EQ(item[kItemSizeOff - 1], 0x5A);
    CHECK_EQ(item[kItemSizeOff + 4], 0x5A);
    kmk::pin_size_end(layout, &saved);
    CHECK(saved.item == nullptr);
    CHECK(read_f32(item.data(), kItemSizeOff) == 70.0f);
    // idempotent second end
    write_f32(item.data(), kItemSizeOff, 12.0f);
    kmk::pin_size_end(layout, &saved);
    CHECK(read_f32(item.data(), kItemSizeOff) == 12.0f);
    write_f32(item.data(), kItemSizeOff, 70.0f);

    // Kiln's row, game's row and non-1 byte are untouched even with the same pin icon
    CHECK(!kmk::pin_size_begin(layout, kiln_entry.data(), item.data(), 0.5, &saved));
    CHECK(saved.item == nullptr);
    CHECK(read_f32(item.data(), kItemSizeOff) == 70.0f);
    CHECK(!kmk::pin_size_begin(layout, game_entry.data(), item.data(), 0.5, &saved));
    CHECK(read_f32(item.data(), kItemSizeOff) == 70.0f);
    CHECK(!kmk::pin_size_begin(layout, bad_flag_entry.data(), item.data(), 0.5, &saved));
    CHECK(read_f32(item.data(), kItemSizeOff) == 70.0f);

    // scale 1.0, null pointers, overflow and underflow change no byte
    CHECK(!kmk::pin_size_begin(layout, own_entry.data(), item.data(), 1.0, &saved));
    CHECK(!kmk::pin_size_begin(layout, nullptr, item.data(), 0.5, &saved));
    CHECK(!kmk::pin_size_begin(layout, own_entry.data(), nullptr, 0.5, &saved));
    CHECK(!kmk::pin_size_begin(layout, own_entry.data(), item.data(), 1e38, &saved));
    CHECK(read_f32(item.data(), kItemSizeOff) == 70.0f);
    write_f32(item.data(), kItemSizeOff, 1e-35f);
    CHECK(!kmk::pin_size_begin(layout, own_entry.data(), item.data(), 1e-20, &saved));
    CHECK(read_f32(item.data(), kItemSizeOff) == 1e-35f);
    write_f32(item.data(), kItemSizeOff, -5.0f);
    CHECK(!kmk::pin_size_begin(layout, own_entry.data(), item.data(), 0.5, &saved));
    CHECK(read_f32(item.data(), kItemSizeOff) == -5.0f);
    kmk_test::end("pure_begin_end");
}

void test_bad_numbers_and_unavailable() {
    kmk_test::begin();
    reset_env();

    // dedicated server: unavailable, scale reads 1
    kmk::g.side = KILN_SIDE_SERVER;
    double out = 9.0;
    CHECK_EQ(kmk::pin_scale_get(nullptr), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(kmk::pin_scale_get(&out), KILN_ERR_UNAVAILABLE);
    CHECK(out == 1.0);
    CHECK_EQ(kmk::pin_scale_set(10, 0.5), KILN_ERR_UNAVAILABLE);
    CHECK_EQ(kmk::pin_scale_set(10, 0.0), KILN_ERR_UNAVAILABLE);

    // bad numbers are INVALID_ARGUMENT even before setup
    kmk::g.side = KILN_SIDE_CLIENT;
    CHECK_EQ(kmk::pin_scale_set(0, 0.5), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(kmk::pin_scale_set(10, -0.5), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(kmk::pin_scale_set(10, std::numeric_limits<double>::quiet_NaN()), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(kmk::pin_scale_set(10, std::numeric_limits<double>::infinity()), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(kmk::pin_scale_set(10, -std::numeric_limits<double>::infinity()), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(kmk::pin_scale_set(10, 1e39), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(kmk::pin_scale_set(10, 1e-50), KILN_ERR_INVALID_ARGUMENT);

    // setup off: missing client_post
    kmk::g.client_post = false;
    kmk::pin_size_setup();
    CHECK_EQ(kmk::g_reports["markers.map_pin_size"].state, KILN_CAP_UNAVAILABLE);
    CHECK_EQ(kmk::g_reports["markers.map_pin_size"].reason, KILN_CAP_REASON_SERVICE_MISSING);
    CHECK_EQ(kmk::pin_scale_set(10, 0.5), KILN_ERR_UNAVAILABLE);
    CHECK_EQ(kmk::pin_scale_set(10, 0.0), KILN_OK);  // clearing is always allowed on a client

    // setup off: feature unqualified
    reset_env();
    F.feature_qualified = false;
    kmk::pin_size_setup();
    CHECK_EQ(kmk::g_reports["markers.map_pin_size"].state, KILN_CAP_UNAVAILABLE);
    CHECK_EQ(kmk::g_reports["markers.map_pin_size"].reason, KILN_CAP_REASON_SYMBOL_MISSING);
    CHECK_EQ(kmk::pin_scale_get(&out), KILN_ERR_UNAVAILABLE);
    CHECK(out == 1.0);

    // setup off: MapIconDraw unresolved
    reset_env();
    F.gf_resolved = false;
    kmk::pin_size_setup();
    CHECK_EQ(kmk::g_reports["markers.map_pin_size"].state, KILN_CAP_UNAVAILABLE);
    CHECK_EQ(kmk::g_reports["markers.map_pin_size"].reason, KILN_CAP_REASON_SYMBOL_MISSING);

    // setup off: bad layout constants (unaligned item size, own_pin >= entry size)
    reset_env();
    F.constants["markers/item.size"] = 65;
    kmk::pin_size_setup();
    CHECK_EQ(kmk::g_reports["markers.map_pin_size"].state, KILN_CAP_UNAVAILABLE);
    CHECK_EQ(kmk::g_reports["markers.map_pin_size"].reason, KILN_CAP_REASON_FAULTED);

    reset_env();
    F.constants["markers/entry.own_pin"] = kEntrySize;
    kmk::pin_size_setup();
    CHECK_EQ(kmk::g_reports["markers.map_pin_size"].state, KILN_CAP_UNAVAILABLE);
    CHECK_EQ(kmk::g_reports["markers.map_pin_size"].reason, KILN_CAP_REASON_FAULTED);

    // setup off: owner retirement missing
    reset_env();
    F.hooks_retire_ok = false;
    kmk::pin_size_setup();
    CHECK_EQ(kmk::g_reports["markers.map_pin_size"].state, KILN_CAP_UNAVAILABLE);
    CHECK_EQ(kmk::g_reports["markers.map_pin_size"].reason, KILN_CAP_REASON_SERVICE_MISSING);
    kmk_test::end("bad_numbers_and_unavailable");
}

void test_hook_draw_throw_and_two_mods() {
    kmk_test::begin();
    reset_env();
    kmk::pin_size_setup();
    CHECK_EQ(kmk::g_reports["markers.map_pin_size"].state, KILN_CAP_AVAILABLE);
    CHECK(F.retire_cb != nullptr);

    // no scale set yet -> client_post installs nothing
    kmk::pin_size_client_post();
    CHECK_EQ(F.subs.size(), 0u);

    double scale = 0.0;
    CHECK_EQ(kmk::pin_scale_get(&scale), KILN_OK);
    CHECK(scale == 1.0);

    // mod A sets 0.5 -> first client_post installs AFTER then BEFORE at priority -1000
    CHECK_EQ(kmk::pin_scale_set(100, 0.5), KILN_OK);
    CHECK_EQ(kmk::pin_scale_get(&scale), KILN_OK);
    CHECK(scale == 0.5);
    kmk::pin_size_client_post();
    CHECK_EQ(F.subs.size(), 2u);
    CHECK_EQ(F.install_phases.size(), 2u);
    CHECK_EQ(F.install_phases[0], KILN_GF_PHASE_AFTER);
    CHECK_EQ(F.install_phases[1], KILN_GF_PHASE_BEFORE);
    CHECK_EQ(F.subs[0].priority, -1000);
    CHECK_EQ(F.subs[1].priority, -1000);
    CHECK_EQ(F.subs[0].flags, KILN_GF_SUB_NO_CALLER);
    CHECK_EQ(F.subs[1].flags, KILN_GF_SUB_NO_CALLER);
    // repeated step does not re-hook
    kmk::pin_size_client_post();
    CHECK_EQ(F.subs.size(), 2u);

    std::vector<uint8_t> own_entry(kEntrySize, 0);
    own_entry[kOwnPinOff] = 1;
    std::memcpy(own_entry.data() + 0x30, &kPinIconType, sizeof kPinIconType);
    std::vector<uint8_t> kiln_entry = make_kiln_row(kPinIconType);
    std::vector<uint8_t> game_entry(kEntrySize, 0);
    std::memcpy(game_entry.data() + 0x30, &kPinIconType, sizeof kPinIconType);

    std::vector<uint8_t> item(0x80, 0);
    write_f32(item.data(), kItemSizeOff, 70.0f);
    int canvas = 0;

    // 1. own pin: drawn at 35.0, restored to 70.0
    float drawn = 0.0f;
    dispatch_draw(&canvas, own_entry.data(), item.data(), [&](void*, const void*, void* it) {
        drawn = read_f32(static_cast<const uint8_t*>(it), kItemSizeOff);
    });
    CHECK(drawn == 35.0f);
    CHECK(read_f32(item.data(), kItemSizeOff) == 70.0f);

    // 2. Kiln's own row with the same pin icon: drawn at 70.0, untouched
    drawn = 0.0f;
    dispatch_draw(&canvas, kiln_entry.data(), item.data(), [&](void*, const void*, void* it) {
        drawn = read_f32(static_cast<const uint8_t*>(it), kItemSizeOff);
    });
    CHECK(drawn == 70.0f);
    CHECK(read_f32(item.data(), kItemSizeOff) == 70.0f);

    // 3. game's own marker with the same pin icon: drawn at 70.0, untouched
    drawn = 0.0f;
    dispatch_draw(&canvas, game_entry.data(), item.data(), [&](void*, const void*, void* it) {
        drawn = read_f32(static_cast<const uint8_t*>(it), kItemSizeOff);
    });
    CHECK(drawn == 70.0f);
    CHECK(read_f32(item.data(), kItemSizeOff) == 70.0f);

    // 4. original throws: size is still put back on unwind
    bool caught = false;
    drawn = 0.0f;
    try {
        dispatch_draw(&canvas, own_entry.data(), item.data(), [&](void*, const void*, void* it) {
            drawn = read_f32(static_cast<const uint8_t*>(it), kItemSizeOff);
            throw std::runtime_error("draw fault");
        });
    } catch (const std::runtime_error&) {
        caught = true;
    }
    CHECK(caught);
    CHECK(drawn == 35.0f);
    CHECK(read_f32(item.data(), kItemSizeOff) == 70.0f);

    // 5. two mods and unload order
    CHECK_EQ(kmk::pin_scale_set(200, 0.25), KILN_OK);
    CHECK_EQ(kmk::pin_scale_get(&scale), KILN_OK);
    CHECK(scale == 0.25);
    dispatch_draw(&canvas, own_entry.data(), item.data(), [&](void*, const void*, void* it) {
        drawn = read_f32(static_cast<const uint8_t*>(it), kItemSizeOff);
    });
    CHECK(drawn == 17.5f);
    CHECK(read_f32(item.data(), kItemSizeOff) == 70.0f);

    // mod A updates -> becomes newest
    CHECK_EQ(kmk::pin_scale_set(100, 2.0), KILN_OK);
    dispatch_draw(&canvas, own_entry.data(), item.data(), [&](void*, const void*, void* it) {
        drawn = read_f32(static_cast<const uint8_t*>(it), kItemSizeOff);
    });
    CHECK(drawn == 140.0f);
    CHECK(read_f32(item.data(), kItemSizeOff) == 70.0f);

    // mod A unloads -> mod B comes back, late set from mod A is REVOKED
    F.retire_cb(100, F.retire_user);
    CHECK_EQ(kmk::pin_scale_get(&scale), KILN_OK);
    CHECK(scale == 0.25);
    CHECK_EQ(kmk::pin_scale_set(100, 0.8), KILN_ERR_REVOKED);
    dispatch_draw(&canvas, own_entry.data(), item.data(), [&](void*, const void*, void* it) {
        drawn = read_f32(static_cast<const uint8_t*>(it), kItemSizeOff);
    });
    CHECK(drawn == 17.5f);
    CHECK(read_f32(item.data(), kItemSizeOff) == 70.0f);

    // mod B drops -> back to 1.0, own pin drawn at 70.0 untouched
    CHECK_EQ(kmk::pin_scale_set(200, 0.0), KILN_OK);
    CHECK_EQ(kmk::pin_scale_get(&scale), KILN_OK);
    CHECK(scale == 1.0);
    dispatch_draw(&canvas, own_entry.data(), item.data(), [&](void*, const void*, void* it) {
        drawn = read_f32(static_cast<const uint8_t*>(it), kItemSizeOff);
    });
    CHECK(drawn == 70.0f);
    CHECK(read_f32(item.data(), kItemSizeOff) == 70.0f);

    // 6. reentrant / nested MapIconDraw on the same thread: outer own pin is restored even when inner draws
    // another own pin, a non-own marker, the same item, or when scale changes to 1.0 in between.
    CHECK_EQ(kmk::pin_scale_set(200, 0.5), KILN_OK);
    std::vector<uint8_t> item_b(0x80, 0);
    write_f32(item.data(), kItemSizeOff, 70.0f);
    write_f32(item_b.data(), kItemSizeOff, 40.0f);
    float outer_drawn = 0.0f, inner_drawn = 0.0f;
    // 6a: outer own pin -> inner own pin (different item)
    dispatch_draw(&canvas, own_entry.data(), item.data(), [&](void* c, const void*, void* it) {
        outer_drawn = read_f32(static_cast<const uint8_t*>(it), kItemSizeOff);
        dispatch_draw(c, own_entry.data(), item_b.data(), [&](void*, const void*, void* it2) {
            inner_drawn = read_f32(static_cast<const uint8_t*>(it2), kItemSizeOff);
        });
        CHECK(read_f32(item_b.data(), kItemSizeOff) == 40.0f);
        CHECK(read_f32(item.data(), kItemSizeOff) == 35.0f);
    });
    CHECK(outer_drawn == 35.0f);
    CHECK(inner_drawn == 20.0f);
    CHECK(read_f32(item.data(), kItemSizeOff) == 70.0f);

    // 6b: outer own pin -> inner non-own marker (Kiln row)
    dispatch_draw(&canvas, own_entry.data(), item.data(), [&](void* c, const void*, void*) {
        dispatch_draw(c, kiln_entry.data(), item_b.data(), [&](void*, const void*, void* it2) {
            inner_drawn = read_f32(static_cast<const uint8_t*>(it2), kItemSizeOff);
        });
    });
    CHECK(inner_drawn == 40.0f);
    CHECK(read_f32(item.data(), kItemSizeOff) == 70.0f);

    // 6c: outer own pin -> inner draw on the SAME item after scale flipped to 1.0 (must not restore outer early!)
    dispatch_draw(&canvas, own_entry.data(), item.data(), [&](void* c, const void*, void* it) {
        CHECK(read_f32(static_cast<const uint8_t*>(it), kItemSizeOff) == 35.0f);
        CHECK_EQ(kmk::pin_scale_set(200, 1.0), KILN_OK);
        dispatch_draw(c, own_entry.data(), it, [&](void*, const void*, void* it2) {
            inner_drawn = read_f32(static_cast<const uint8_t*>(it2), kItemSizeOff);
        });
        CHECK(read_f32(static_cast<const uint8_t*>(it), kItemSizeOff) == 35.0f);
    });
    CHECK(inner_drawn == 35.0f);
    CHECK(read_f32(item.data(), kItemSizeOff) == 70.0f);

    // 6d: outer own pin -> inner own pin on the SAME item, inner throws and unwinds through outer
    CHECK_EQ(kmk::pin_scale_set(200, 0.5), KILN_OK);
    caught = false;
    try {
        dispatch_draw(&canvas, own_entry.data(), item.data(), [&](void* c, const void*, void* it) {
            dispatch_draw(c, own_entry.data(), it, [&](void*, const void*, void* it2) {
                inner_drawn = read_f32(static_cast<const uint8_t*>(it2), kItemSizeOff);
                throw std::runtime_error("inner draw fault");
            });
        });
    } catch (const std::runtime_error&) {
        caught = true;
    }
    CHECK(caught);
    CHECK(inner_drawn == 17.5f);
    CHECK(read_f32(item.data(), kItemSizeOff) == 70.0f);

    // 7. another mod's outer BEFORE/AFTER (priority 0) setting its own size: Kiln scales it and restores what that
    // mod set so its AFTER sees its own value and restores the caller's original.
    float other_after_saw = 0.0f;
    float other_saved = 0.0f;
    auto other_b = gf::markers::mapIconDraw::before(
        999,
        [&](gf::markers::mapIconDraw::BeforeEvent& ev) {
            auto* p = static_cast<uint8_t*>(ev.item);
            other_saved = read_f32(p, kItemSizeOff);
            write_f32(p, kItemSizeOff, 100.0f);
        },
        0, 0, "other/before");
    auto other_a = gf::markers::mapIconDraw::after(
        999,
        [&](gf::markers::mapIconDraw::AfterEvent& ev) {
            auto* p = static_cast<uint8_t*>(ev.item);
            other_after_saw = read_f32(p, kItemSizeOff);
            write_f32(p, kItemSizeOff, other_saved);
        },
        0, 0, "other/after");
    CHECK(other_b.ok() && other_a.ok());
    drawn = 0.0f;
    dispatch_draw(&canvas, own_entry.data(), item.data(), [&](void*, const void*, void* it) {
        drawn = read_f32(static_cast<const uint8_t*>(it), kItemSizeOff);
    });
    CHECK(drawn == 50.0f);
    CHECK(other_after_saw == 100.0f);
    CHECK(read_f32(item.data(), kItemSizeOff) == 70.0f);
    other_b.reset();
    other_a.reset();

    // 8. an inner BEFORE (priority -2000) that replaces ev.item with another buffer: Kiln's AFTER still restores
    // the original item that Kiln's BEFORE mutated.
    std::vector<uint8_t> temp_item(0x80, 0);
    write_f32(temp_item.data(), kItemSizeOff, 99.0f);
    auto swap_b = gf::markers::mapIconDraw::before(
        998,
        [&](gf::markers::mapIconDraw::BeforeEvent& ev) { ev.item = temp_item.data(); },
        -2000, 0, "inner/swap");
    CHECK(swap_b.ok());
    drawn = 0.0f;
    dispatch_draw(&canvas, own_entry.data(), item.data(), [&](void*, const void*, void* it) {
        drawn = read_f32(static_cast<const uint8_t*>(it), kItemSizeOff);
    });
    CHECK(drawn == 99.0f);
    CHECK(read_f32(item.data(), kItemSizeOff) == 70.0f);
    CHECK(read_f32(temp_item.data(), kItemSizeOff) == 99.0f);
    swap_b.reset();

    // 9. an inner BEFORE cancelling / skipping the original after Kiln's BEFORE ran: Kiln's AFTER still restores.
    auto cancel_b = gf::markers::mapIconDraw::before(
        997,
        [](gf::markers::mapIconDraw::BeforeEvent&) {},
        -2000, 0, "inner/cancel");
    CHECK(cancel_b.ok());
    // inject raw cancel flag via the last active subscription
    for (auto& s : F.subs) {
        if (s.active && s.handle == cancel_b.handle()) {
            s.fn = [](KilnGameFuncCall* c, void*) { c->flags |= KILN_GF_CALL_CANCELLED; };
        }
    }
    bool orig_ran = false;
    dispatch_draw(&canvas, own_entry.data(), item.data(), [&](void*, const void*, void*) { orig_ran = true; });
    CHECK(!orig_ran);
    CHECK(read_f32(item.data(), kItemSizeOff) == 70.0f);
    cancel_b.reset();

    // 10. gate disables the hook after a fault: capability drops to FAULTED and pin_scale_get reports UNAVAILABLE/1.
    simulate_owner_fault_disable();
    CHECK_EQ(kmk::g_reports["markers.map_pin_size"].state, KILN_CAP_UNAVAILABLE);
    CHECK_EQ(kmk::g_reports["markers.map_pin_size"].reason, KILN_CAP_REASON_FAULTED);
    CHECK_EQ(kmk::pin_scale_get(&scale), KILN_ERR_UNAVAILABLE);
    CHECK(scale == 1.0);

    CHECK_EQ(kmk::pin_scale_set(200, 0.0), KILN_OK);
    cleanup_subs();
    kmk_test::end("hook_draw_throw_and_two_mods");
}

void test_hook_refused() {
    kmk_test::begin();
    reset_env();
    F.fail_before_sub = true;
    kmk::pin_size_setup();
    CHECK_EQ(kmk::g_reports["markers.map_pin_size"].state, KILN_CAP_AVAILABLE);

    CHECK_EQ(kmk::pin_scale_set(300, 0.5), KILN_OK);
    kmk::pin_size_client_post();

    // after was rolled back by RAII when before failed, capability lowered to FAULTED
    CHECK_EQ(F.subs.size(), 1u);
    CHECK(!F.subs[0].active);
    CHECK_EQ(kmk::g_reports["markers.map_pin_size"].state, KILN_CAP_UNAVAILABLE);
    CHECK_EQ(kmk::g_reports["markers.map_pin_size"].reason, KILN_CAP_REASON_FAULTED);

    double scale = 0.0;
    CHECK_EQ(kmk::pin_scale_get(&scale), KILN_ERR_UNAVAILABLE);
    CHECK(scale == 1.0);
    CHECK_EQ(kmk::pin_scale_set(300, 0.5), KILN_ERR_UNAVAILABLE);
    CHECK_EQ(kmk::pin_scale_set(300, 0.0), KILN_OK);  // clearing still allowed on a client

    // does not retry endlessly once refused
    F.fail_before_sub = false;
    kmk::pin_size_client_post();
    CHECK_EQ(F.subs.size(), 1u);

    cleanup_subs();
    kmk_test::end("hook_refused");
}

void test_pure_stack_overflow_and_unpaired() {
    kmk_test::begin();
    const PinSizeLayout layout{kItemSizeOff, kOwnPinOff};
    std::vector<uint8_t> own_entry(kEntrySize, 0);
    own_entry[kOwnPinOff] = 1;
    std::vector<uint8_t> non_own(kEntrySize, 0);

    kmk::PinSizeStack st;
    // unpaired pop on empty stack is a no-op
    st.pop(layout);
    CHECK_EQ(st.depth, 0u);
    CHECK_EQ(st.overflow, 0u);

    // unpaired before (no matching after): buried frame is not touched by subsequent matched draws
    std::vector<uint8_t> buried(0x80, 0);
    write_f32(buried.data(), kItemSizeOff, 70.0f);
    CHECK(st.push(layout, own_entry.data(), buried.data(), 0.5));
    CHECK_EQ(st.depth, 1u);
    CHECK(read_f32(buried.data(), kItemSizeOff) == 35.0f);
    // subsequent matched non-own draw does not pop buried
    std::vector<uint8_t> item(0x80, 0);
    write_f32(item.data(), kItemSizeOff, 50.0f);
    CHECK(!st.push(layout, non_own.data(), item.data(), 0.5));
    CHECK_EQ(st.depth, 2u);
    st.pop(layout);
    CHECK_EQ(st.depth, 1u);
    CHECK(read_f32(buried.data(), kItemSizeOff) == 35.0f);
    // subsequent matched own draw scales and restores itself without touching buried
    CHECK(st.push(layout, own_entry.data(), item.data(), 0.5));
    CHECK(read_f32(item.data(), kItemSizeOff) == 25.0f);
    st.pop(layout);
    CHECK(read_f32(item.data(), kItemSizeOff) == 50.0f);
    CHECK_EQ(st.depth, 1u);
    st.pop(layout);
    CHECK(read_f32(buried.data(), kItemSizeOff) == 70.0f);
    CHECK_EQ(st.depth, 0u);

    // fill to kMaxDepth, then overflow: extra draws write no byte and their pops do not pop kMaxDepth-1
    std::vector<std::vector<uint8_t>> items(kmk::PinSizeStack::kMaxDepth + 2, std::vector<uint8_t>(0x80, 0));
    for (size_t i = 0; i < items.size(); ++i) write_f32(items[i].data(), kItemSizeOff, 70.0f + static_cast<float>(i));
    for (size_t i = 0; i < kmk::PinSizeStack::kMaxDepth; ++i) {
        CHECK(st.push(layout, own_entry.data(), items[i].data(), 0.5));
    }
    CHECK_EQ(st.depth, kmk::PinSizeStack::kMaxDepth);
    CHECK_EQ(st.overflow, 0u);
    CHECK(!st.push(layout, own_entry.data(), items[kmk::PinSizeStack::kMaxDepth].data(), 0.5));
    CHECK(!st.push(layout, own_entry.data(), items[kmk::PinSizeStack::kMaxDepth + 1].data(), 0.5));
    CHECK_EQ(st.overflow, 2u);
    CHECK(read_f32(items[kmk::PinSizeStack::kMaxDepth].data(), kItemSizeOff) == 70.0f + static_cast<float>(kmk::PinSizeStack::kMaxDepth));
    CHECK(read_f32(items[kmk::PinSizeStack::kMaxDepth + 1].data(), kItemSizeOff) ==
          70.0f + static_cast<float>(kmk::PinSizeStack::kMaxDepth + 1));

    // popping the two overflowed frames leaves depth == kMaxDepth untouched
    st.pop(layout);
    st.pop(layout);
    CHECK_EQ(st.overflow, 0u);
    CHECK_EQ(st.depth, kmk::PinSizeStack::kMaxDepth);
    CHECK(read_f32(items[kmk::PinSizeStack::kMaxDepth - 1].data(), kItemSizeOff) ==
          0.5f * (70.0f + static_cast<float>(kmk::PinSizeStack::kMaxDepth - 1)));
    for (size_t i = kmk::PinSizeStack::kMaxDepth; i-- > 0;) {
        st.pop(layout);
        CHECK(read_f32(items[i].data(), kItemSizeOff) == 70.0f + static_cast<float>(i));
    }
    CHECK_EQ(st.depth, 0u);
    kmk_test::end("pure_stack_overflow_and_unpaired");
}

}  // namespace

int main(int argc, char** argv) {
    if (argc > 1 && std::strcmp(argv[1], "hook-refused") == 0) {
        test_hook_refused();
        return kmk_test::finish("pin_size_test(hook-refused)");
    }
    test_pure_scales_and_order();
    test_pure_begin_end();
    test_pure_stack_overflow_and_unpaired();
    test_bad_numbers_and_unavailable();
    test_hook_draw_throw_and_two_mods();
    return kmk_test::finish("pin_size_test");
}

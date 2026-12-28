// SPDX-License-Identifier: MIT
// Red-first end-to-end host test for Phase 2a (UI pilot migration onto kiln.gate.functions):
//   1. All 4 ui.gameUiFrame consumers (ui_values_gemforge@110, ui_values_slots@100, ui_map@90, ui/game.cpp@0)
//      share ONE underlying physical entry hook in GameFunctionsCore, with zero legacy raw hooks on ui/GameUiFrame.
//   2. Exact execution sequence on one frame:
//      before(110) -> before(100) -> before(90) -> before(0) -> original -> after(0) -> after(90) -> after(100) -> after(110).
//   3. ui.gameUiFrame::tap_slotLoaded (character preview) and ui.gameUiFrame::tap_confirmInsert
//      (multiplexed across real ui_native_confirm + real ui_map) each install ONE underlying physical tap hook
//      with read-only register isolation.
//   4. ui.recordFrame::tap_entry and ui.recordFrame::tap_recordHook deliver application, optionsSlot (r14),
//      and frameBase (rbp) with read-only register isolation.
//   5. Independent owner revocation (and kui::game_unload()) removes one consumer without breaking the others.
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <deque>
#include <map>
#include <set>
#include <string>
#include <string_view>
#include <thread>
#include <vector>

#include "game_functions/ui.g.h"
#include "kiln_hook.hpp"
#include "services/game_functions_core.h"

// Include real kiln.ui/game.cpp (namespace kui) using host window/hook stand-ins.
#include "../game.cpp"

// Include real in-core UI services (namespace kiln::uivalues).
#include "../../../core/src/services/ui_values.cpp"
#include "../../../core/src/services/ui_values_text.cpp"
#include "../../../core/src/services/ui_values_bars.cpp"
#include "../../../core/src/services/ui_values_update.cpp"
#include "../../../core/src/services/ui_values_changes.cpp"
#include "../../../core/src/services/ui_values_slots.cpp"
#include "../../../core/src/services/ui_values_gemforge.cpp"
#include "../../../core/src/services/ui_values_sockets.cpp"
#include "../../../core/src/services/ui_values_sources.cpp"
#include "../../../core/src/services/ui_values_lines.cpp"
#include "../../../core/src/services/ui_values_tooltip.cpp"
#include "../../../core/src/services/ui_values_inventory.cpp"
#include "../../../core/src/services/ui_item_detail.cpp"
#include "../../../core/src/services/ui_native_tints.cpp"
#include "../../../core/src/services/ui_native_chest.cpp"
#include "../../../core/src/services/ui_native_confirm.cpp"
#include "../../../core/src/services/ui_map.cpp"
#include "../../../core/src/services/ui_map_native.cpp"
#include "../../../core/src/services/ui_map_layers_core.cpp"
#include "../../../core/src/services/ui_map_layers.cpp"
#include "../../../core/src/services/ui_map_canvas.cpp"  // v5 (0.2.0-dev.33.3): ui_map.cpp calls its frame end and plan
#include "../../../core/src/services/ui_map_pan.cpp"
#include "../../../core/src/services/ui_map_hold.cpp"
#include "../../../core/src/services/ui_map_look.cpp"
#include "../../../core/src/services/ui_map_reads.cpp"
#include "../../../core/src/services/ui_native_damagenumbers.cpp"
#include "../../../core/src/services/ui_native_enemybars.cpp"
#include "../../../core/src/services/ui_native_playerbars.cpp"

// Unused sibling owner_retired hooks (those services are not part of this pilot test).
namespace kiln::uivalues {
void entity_screens_owner_retired(KilnOwner) {}
void entity_nav_owner_retired(KilnOwner) {}
void screenrows_owner_retired(KilnOwner) {}
}  // namespace kiln::uivalues

// Trace log for observing exact execution order across all 4 real consumers.
namespace pilot_trace {
std::vector<std::string> events;
bool record_real_order = false;
int popups_begins = 0;
int popups_afters = 0;
int native_image_frames = 0;
}  // namespace pilot_trace

// Minimal host stand-ins for kiln.ui symbols referenced by game.cpp.
namespace kui {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 10;
std::atomic<bool> g_menu_open{false};
std::atomic<bool> g_overlay_failed{false};
std::atomic<bool> g_menu_fell_back{false};
static std::atomic<KilnHandle> g_next_h{1};
KilnHandle next_handle() { return g_next_h.fetch_add(1); }
void logf(int, const char*, ...) {}
void set_error(const char*, ...) {}
void start_drawn(const char*) {}
const std::string& overlay_off_reason() {
    static const std::string empty;
    return empty;
}
bool overlay_menu_ask() noexcept { return false; }
bool page_install(bool) { return false; }
bool page_active() { return false; }
void page_leave() {}
bool page_open_from_entry(void*) { return false; }
void page_main_menu_drawn(void*) {}
void page_after_frame(uintptr_t, uint64_t) {}
void page_status_line(char* out, size_t cap) {
    if (out && cap) out[0] = '\0';
}
bool popups_install() { return false; }
void popups_frame_begin() {
    ++pilot_trace::popups_begins;
    if (pilot_trace::record_real_order) pilot_trace::events.push_back("before:screens@0");
}
void popups_after_frame(uintptr_t, uint64_t) { ++pilot_trace::popups_afters; }
bool scroll_install(bool) { return false; }
bool scroll_on() { return false; }
void scroll_entry_next() {}
void scroll_entry_drawn(bool) {}
void scroll_rows_drawn(uint32_t) {}
void scroll_after_frame(uint64_t) {}
bool backpack_scroll_install() { return false; }
void backpack_scroll_ready() {}
void backpack_scroll_after_frame() {}
bool chat_input_probe_install() { return false; }
void chat_input_frame_end(uintptr_t) {}
bool chat_offline_install() { return false; }
bool chat_rich_install() { return false; }
void chat_rich_after_frame() {}
bool chat_log_install() { return false; }
bool chat_click_install() { return false; }
void chat_click_after_frame(uintptr_t) {}
bool footer_install() { return false; }
void footer_after_frame(uintptr_t) {}
void scale_after_frame(uintptr_t, uint64_t) {}
void input_poll_window() {}
void input_set_ui_state(uint8_t) {}
void share_frame(const KilnUiScreen&) {}
void input_xinput_game_ready(const char*) {}  // game.cpp at the first UI screen (greeneye-pad-freeze)
void own_world_poll() {}
void gate_game_ui(const char*) {}
void overlay_store::ui_frame() {}
void native_images::ui_frame() {
    ++pilot_trace::native_image_frames;
    if (pilot_trace::record_real_order) pilot_trace::events.push_back("after:screens@0");
}
}  // namespace kui

namespace {

int g_pass = 0;
int g_fail = 0;

#define CHECK(cond, ...)                                        \
    do {                                                        \
        if (cond) {                                             \
            ++g_pass;                                           \
        } else {                                                \
            ++g_fail;                                           \
            std::printf("FAIL line %d: ", __LINE__);            \
            std::printf(__VA_ARGS__);                           \
            std::printf("\n");                                  \
        }                                                       \
    } while (0)

namespace gf = kiln::gate::functions;
using namespace kiln::uivalues;

// ---- Shared fake GameFunctionsCore harness ----
struct HookInstallLog {
    struct EntryInstall {
        uint32_t func_idx = 0;
        uintptr_t target = 0;
        KilnTypedFn trampoline = nullptr;
        void* user = nullptr;
        KilnHandle handle = 0;
    };
    struct TapInstall {
        uint32_t func_idx = 0;
        uint32_t tap_idx = 0;
        uintptr_t target = 0;
        KilnMidFn trampoline = nullptr;
        void* user = nullptr;
        KilnHandle handle = 0;
    };
    std::map<std::string, uintptr_t> symbols;
    std::set<std::string> features;
    std::set<KilnOwner> dead_owners;
    std::vector<EntryInstall> entry_installs;
    std::vector<TapInstall> tap_installs;
    KilnHandle next_hook = 500;
    uintptr_t fail_target = 0;
    KilnResult (*original_handler)(KilnCallFrame* frame) = nullptr;

    size_t entry_count_for(uintptr_t target) const {
        size_t n = 0;
        for (const auto& e : entry_installs)
            if (e.target == target) ++n;
        return n;
    }
    const EntryInstall* entry_for(uintptr_t target) const {
        for (const auto& e : entry_installs)
            if (e.target == target) return &e;
        return nullptr;
    }
    size_t tap_count_for(uintptr_t target) const {
        size_t n = 0;
        for (const auto& t : tap_installs)
            if (t.target == target) ++n;
        return n;
    }
    const TapInstall* tap_for(uintptr_t target) const {
        for (const auto& t : tap_installs)
            if (t.target == target) return &t;
        return nullptr;
    }
};

struct TestSubFault {};
struct TestOriginalThrow {};

kiln::gate::GameFunctionsEnv make_gf_env(HookInstallLog* log) {
    kiln::gate::GameFunctionsEnv e{};
    e.side = KILN_SIDE_CLIENT;
    e.image_base = 0x140000000ull;
    e.image_size = 0x10000000ull;
    e.ctx = log;
    e.resolve_symbol = [](void* ctx, std::string_view name, uintptr_t* out) -> bool {
        auto* l = static_cast<HookInstallLog*>(ctx);
        const auto it = l->symbols.find(std::string(name));
        if (it == l->symbols.end() || !it->second) return false;
        *out = it->second;
        return true;
    };
    e.feature_on = [](void* ctx, std::string_view cap) -> bool {
        auto* l = static_cast<HookInstallLog*>(ctx);
        return l->features.count(std::string(cap)) != 0;
    };
    e.owner_alive = [](void* ctx, KilnOwner o) -> bool {
        auto* l = static_cast<HookInstallLog*>(ctx);
        return o == 0 || l->dead_owners.count(o) == 0;
    };
    e.owner_name = [](void*, KilnOwner o) -> std::string {
        return o == 0 ? "kiln.core" : ("owner:" + std::to_string(o));
    };
    e.owner_is_advanced_mod = [](void*, KilnOwner) -> bool { return false; };
    e.install_entry_hook = [](void* ctx, uint32_t func_idx, uintptr_t target, uint32_t, uint32_t, bool,
                              KilnTypedFn trampoline, void* user, KilnHandle* out) -> KilnResult {
        auto* l = static_cast<HookInstallLog*>(ctx);
        if (l->fail_target && target == l->fail_target) return KILN_ERR_INTERNAL;
        const KilnHandle h = l->next_hook++;
        l->entry_installs.push_back({func_idx, target, trampoline, user, h});
        if (out) *out = h;
        return KILN_OK;
    };
    e.install_tap_hook = [](void* ctx, uint32_t func_idx, uint32_t tap_idx, uintptr_t target, bool,
                            KilnMidFn trampoline, void* user, KilnHandle* out) -> KilnResult {
        auto* l = static_cast<HookInstallLog*>(ctx);
        if (l->fail_target && target == l->fail_target) return KILN_ERR_INTERNAL;
        const KilnHandle h = l->next_hook++;
        l->tap_installs.push_back({func_idx, tap_idx, target, trampoline, user, h});
        if (out) *out = h;
        return KILN_OK;
    };
    e.call_original_frame = [](void* ctx, KilnCallFrame* frame) -> KilnResult {
        auto* l = static_cast<HookInstallLog*>(ctx);
        return l->original_handler ? l->original_handler(frame) : KILN_OK;
    };
    e.guarded_invoke_sub = [](void*, KilnGameFuncFn fn, KilnGameFuncCall* call, void* user,
                              volatile const bool* in_original) -> bool {
        try {
            fn(call, user);
            return true;
        } catch (const TestSubFault&) {
            if (in_original && *in_original) throw;
            return false;
        }
    };
    return e;
}

// =====================================================================================================================
// Test 1: Pure 4-consumer priority ordering & owner revocation on a real GameFunctionsCore
// =====================================================================================================================
void test_exact_4_consumer_order_and_revocation() {
    HookInstallLog log;
    constexpr uintptr_t kFrameAddr = 0x140bd0f90ull;
    log.symbols["ui/GameUiFrame"] = kFrameAddr;
    log.features.insert("ui.screens");

    static std::vector<std::string> seq;
    seq.clear();
    log.original_handler = [](KilnCallFrame* f) -> KilnResult {
        seq.push_back("original");
        CHECK(f->gpr[0] == 0x11112222ull && f->gpr[1] == 0x33334444ull, "original receives exact uiSystem + arg2");
        return KILN_OK;
    };

    kiln::gate::GameFunctionsCore core(make_gf_env(&log));
    const KilnGateFunctionsApi* api = core.table();

    constexpr KilnOwner kGemOwner = 101;
    constexpr KilnOwner kSlotsOwner = 102;
    constexpr KilnOwner kMapOwner = 103;
    constexpr KilnOwner kScreensOwner = 104;

    // Subscribe in scrambled order (screens, map, gemforge, slots) to prove priority drives ordering, not registration order.
    auto screens_b = gf::ui::gameUiFrame::before(api, kScreensOwner, [](const auto&) { seq.push_back("before:0"); }, 0);
    auto screens_a = gf::ui::gameUiFrame::after(api, kScreensOwner, [](const auto&) { seq.push_back("after:0"); }, 0);
    auto map_b = gf::ui::gameUiFrame::before(api, kMapOwner, [](const auto&) { seq.push_back("before:90"); }, 90);
    auto map_a = gf::ui::gameUiFrame::after(api, kMapOwner, [](const auto&) { seq.push_back("after:90"); }, 90);
    auto gem_b = gf::ui::gameUiFrame::before(api, kGemOwner, [](const auto&) { seq.push_back("before:110"); }, 110);
    auto gem_a = gf::ui::gameUiFrame::after(api, kGemOwner, [](const auto&) { seq.push_back("after:110"); }, 110);
    auto slots_b = gf::ui::gameUiFrame::before(api, kSlotsOwner, [](const auto&) { seq.push_back("before:100"); }, 100);
    auto slots_a = gf::ui::gameUiFrame::after(api, kSlotsOwner, [](const auto&) { seq.push_back("after:100"); }, 100);

    CHECK(screens_b && screens_a && map_b && map_a && gem_b && gem_a && slots_b && slots_a,
          "all 4 gameUiFrame consumers subscribe cleanly");
    CHECK(log.entry_count_for(kFrameAddr) == 1,
          "all 4 gameUiFrame consumers share exactly 1 physical entry hook (got %zu)", log.entry_count_for(kFrameAddr));

    KilnGameFuncInfo info{};
    info.size = sizeof(info);
    CHECK(api->info(gf::ui::gameUiFrame::kStableId, &info) == KILN_OK && info.state == KILN_GF_STATE_HOOKED &&
              info.subscriber_count == 8,
          "ui.gameUiFrame reports HOOKED with 8 active subscribers (4 before + 4 after)");

    // Drive through the single physical trampoline.
    const auto* entry = log.entry_for(kFrameAddr);
    CHECK(entry && entry->trampoline, "physical entry trampoline installed");
    KilnCallFrame frame{};
    frame.gpr[0] = 0x11112222ull;
    frame.gpr[1] = 0x33334444ull;
    entry->trampoline(&frame, entry->user);

    const std::vector<std::string> expected = {
        "before:110", "before:100", "before:90", "before:0", "original", "after:0", "after:90", "after:100", "after:110"};
    CHECK(seq == expected, "exact LIFO execution sequence across 4 consumers");

    // Independent owner revocation: revoke slots (102); the other 3 keep working in exact order under the same hook.
    log.dead_owners.insert(kSlotsOwner);
    const uint32_t removed = core.revoke_owner(kSlotsOwner);
    CHECK(removed == 2, "revoking slots owner removes its 2 subscriptions (got %u)", removed);
    seq.clear();
    entry->trampoline(&frame, entry->user);
    const std::vector<std::string> after_revoke = {
        "before:110", "before:90", "before:0", "original", "after:0", "after:90", "after:110"};
    CHECK(seq == after_revoke, "remaining 3 consumers run unaffected after revoking slots owner");
    CHECK(log.entry_count_for(kFrameAddr) == 1, "physical entry hook stays single after owner revocation");

    // Cleanly reset all remaining subscriptions before core leaves scope.
    screens_b.reset();
    screens_a.reset();
    map_b.reset();
    map_a.reset();
    gem_b.reset();
    gem_a.reset();
    slots_b.reset();
    slots_a.reset();
}

// =====================================================================================================================
// Test 2: Real migrated UI services end-to-end (game.cpp + ui_values_gemforge + ui_values_slots + ui_map + ui_native_confirm)
// =====================================================================================================================
namespace real_e2e {

constexpr uintptr_t kFrameAddr = 0x140bd0f90ull;
constexpr uintptr_t kConfirmInsertAddr = 0x140bd162bull;
constexpr uintptr_t kSlotLoadedAddr = 0x140bd0fd7ull;
constexpr uintptr_t kConfirmRendererAddr = 0x140b8e960ull;
constexpr uintptr_t kItemSlotAddr = 0x140c046c0ull;
constexpr uintptr_t kSlotGeometryAddr = 0x140c05433ull;
constexpr uintptr_t kGemGridAddr = 0x140caefc0ull;
constexpr uintptr_t kGemEndAddr = 0x140caf500ull;
constexpr uintptr_t kMapDrawAddr = 0x140d7c690ull;
constexpr uintptr_t kMapCenteringAddr = 0x140c2ecadull;
constexpr uintptr_t kToggleAddr = 0x140c50000ull;

struct RawRec {
    uintptr_t target;
    std::string label;
    int32_t priority;
    void* fn;
    void** original;
};
struct MidRec {
    uintptr_t target;
    std::string label;
    KilnMidFn fn;
};

std::vector<RawRec> legacy_raws;
std::vector<MidRec> legacy_mids;
std::map<std::string, uintptr_t> sym_map;
std::map<std::string, int64_t> cst_map;
std::set<std::string> cap_rows;
std::vector<void (*)(uint64_t, void*)> tick_fns;
std::vector<void*> tick_users;
const KilnGateFunctionsApi* active_gf = nullptr;

// Fake game memory shared across all 4 consumers in one UI frame.
alignas(16) uint8_t g_sys[0x100]{};
alignas(16) uint8_t g_ui_app_obj[0x40]{};
alignas(16) uint8_t g_data_obj[0x40]{};
alignas(16) uint8_t g_state_obj[0x80]{};
std::vector<uint8_t> g_play_obj;
std::vector<uint8_t> g_models_obj;
std::vector<uint8_t> g_gem_rows_obj;
std::vector<uint8_t> g_gem_sockets_obj;
alignas(16) uint8_t g_gem_selector[0x80]{};
struct GemHeader {
    uintptr_t data;
    uint64_t count;
    uint64_t capacity;
    uintptr_t grow;
} g_gem_header{};
uintptr_t g_ui_app_ptr = 0;

alignas(16) uint8_t g_map_scope[0x30]{};
alignas(16) uint8_t g_map_node[0x200]{};
alignas(16) uint8_t g_map_view[0x270]{};

struct FakeSlotDesc {
    uintptr_t view = 0;
    alignas(8) uint8_t view_bytes[0x48]{};
} g_slot_desc{};

uint32_t g_hud_screen_value = 45;  // Gem Forge (45) on frame 1; InGame (1) on confirm+map-open frame
uint64_t g_ticks = 10000;
ClientNow g_client{77, 5, 100};

// Track calls produced by real services.
int confirm_draws = 0;
int map_toggles = 0;
uint8_t last_toggle_type = 0;
int gem_sub_calls = 0;
int slots_sub_calls = 0;
bool gem_sub_saw_ok = false;
uint32_t slots_sub_count = 0;

using GemGridFn = void (*)(void*, void*, void*, void*, float, uint8_t);
using ItemSlotFn = void* (*)(void*, void*, const void*, void*);
using MapDrawFn = void (*)(void*, const void*);
using ConfirmRendererFn = bool (*)(uint8_t*, const text::GameText*, const text::GameText*, const text::GameText*,
                                   const text::GameText*);

GemGridFn g_gem_grid_fn = nullptr;
KilnMidFn g_gem_end_mid = nullptr;
ItemSlotFn g_item_slot_fn = nullptr;
KilnMidFn g_slot_geom_mid = nullptr;
MapDrawFn g_map_draw_fn = nullptr;
ConfirmRendererFn g_confirm_entry_fn = nullptr;

HookInstallLog* g_log = nullptr;
bool g_run_gem_and_slots = true;
bool g_run_map_draw = true;
bool g_fire_confirm_insert = false;
enum class OrigMode { Normal, ThrowOnce, RecurseNormal, RecurseThrowCaught };
OrigMode g_orig_mode = OrigMode::Normal;
int g_orig_depth = 0;
bool g_depth2_saw_outer_tls = false;
bool g_depth2_skipped_publish = false;
KilnCallFrame* g_active_call_frame = nullptr;

template <typename T>
void put(uint8_t* base, size_t off, T v) {
    std::memcpy(base + off, &v, sizeof(v));
}

void fill_item_view(uint8_t* raw, uint32_t page, uint8_t slot, uint32_t item, uint32_t count, uint32_t pide) {
    std::memset(raw, 0, 0x48);
    put<uint32_t>(raw, 0x00, page);
    raw[0x04] = slot;
    put<uint32_t>(raw, 0x08, item);
    put<uint32_t>(raw, 0x10, count);
    put<uint32_t>(raw, 0x18, pide);
    put<uint32_t>(raw, 0x40, 3u);  // level
    raw[0x44] = 2;                 // rarity
}

void orig_gem_grid(void*, void*, void*, void*, float, uint8_t) {}
void* orig_item_slot(void* out, void* descriptor, const void*, void*) {
    if (g_slot_geom_mid) {
        float inner[4] = {12.0f, 14.0f, 64.0f, 64.0f};
        KilnRegisters r{};
        r.rax = reinterpret_cast<uintptr_t>(inner);
        r.r15 = reinterpret_cast<uintptr_t>(descriptor);
        g_slot_geom_mid(&r, nullptr);
    }
    const float outer[4] = {10.0f, 10.0f, 80.0f, 80.0f};
    std::memcpy(out, outer, 16);
    std::memset(static_cast<uint8_t*>(out) + 16, 1, 16);
    return out;
}
void orig_map_draw(void*, const void*) {}
bool orig_confirm_renderer(uint8_t*, const text::GameText*, const text::GameText*, const text::GameText*,
                           const text::GameText*) {
    ++confirm_draws;
    return true;
}

KilnResult fake_game_ui_frame(KilnCallFrame* f) {
    ++g_orig_depth;
    struct DepthPop {
        ~DepthPop() { --g_orig_depth; }
    } dpop;

    if (g_orig_mode == OrigMode::ThrowOnce && g_orig_depth == 1) {
        g_orig_mode = OrigMode::Normal;
        throw TestOriginalThrow{};
    }
    if (g_orig_mode == OrigMode::RecurseThrowCaught && g_orig_depth == 2) {
        throw TestOriginalThrow{};
    }

    if (pilot_trace::record_real_order) pilot_trace::events.push_back("original");

    // Set current HUD byte in play state so game.cpp after_frame reads it cleanly.
    g_play_obj[0x1cd8] = static_cast<uint8_t>(g_hud_screen_value);

    if (g_orig_depth == 1) {
        if (g_run_gem_and_slots) {
            if (g_item_slot_fn) {
                uint8_t out[0x20]{};
                g_item_slot_fn(out, &g_slot_desc, nullptr, nullptr);
            }
            if (g_gem_grid_fn) {
                g_gem_grid_fn(g_gem_selector, &g_gem_header, nullptr, nullptr, 12.5f, 0);
            }
            if (g_gem_end_mid) {
                KilnRegisters regs{};
                regs.rdi = reinterpret_cast<uintptr_t>(g_gem_selector);
                g_gem_end_mid(&regs, nullptr);
            }
        }
        if (g_run_map_draw && g_map_draw_fn) {
            g_map_draw_fn(g_map_scope, g_map_view);
        }
        if (g_fire_confirm_insert && g_log) {
            if (const auto* tap = g_log->tap_for(kConfirmInsertAddr)) {
                KilnRegisters r{};
                r.rax = 0x1111;
                r.rcx = 0x2222;
                r.r14 = 0x3333;
                r.rbp = 0x4444;
                const KilnRegisters before = r;
                tap->trampoline(&r, tap->user);
                CHECK(std::memcmp(&r, &before, sizeof(r)) == 0,
                      "confirmInsert tap leaves all registers untouched (read-only isolation)");
            }
        }

        if ((g_orig_mode == OrigMode::RecurseNormal || g_orig_mode == OrigMode::RecurseThrowCaught) && g_log &&
            g_active_call_frame) {
            const auto* entry = g_log->entry_for(kFrameAddr);
            const int gem_before = gem_sub_calls;
            const int slots_before = slots_sub_calls;
            if (g_orig_mode == OrigMode::RecurseNormal) {
                entry->trampoline(g_active_call_frame, entry->user);
            } else {
                try {
                    entry->trampoline(g_active_call_frame, entry->user);
                } catch (const TestOriginalThrow&) {
                }
            }
            g_depth2_saw_outer_tls = (t_gem != nullptr) && (t_frame != nullptr) && (t_map != nullptr);
            g_depth2_skipped_publish = (gem_sub_calls == gem_before) && (slots_sub_calls == slots_before);
        }
    }
    (void)f;
    return KILN_OK;
}

void KILN_CALL on_gem_sub(const KilnUiGemForgeFrame* m, const KilnUiGemForgeCandidate*, uint32_t, void*) {
    ++gem_sub_calls;
    gem_sub_saw_ok = m && m->ok != 0;
    if (pilot_trace::record_real_order) pilot_trace::events.push_back("after:gemforge@110");
}

void KILN_CALL on_slots_sub(const KilnUiSlotsFrame* f, const KilnUiVisibleSlotV2*, uint32_t n, void*) {
    ++slots_sub_calls;
    slots_sub_count = f && f->ok ? n : 0;
    if (pilot_trace::record_real_order) pilot_trace::events.push_back("after:slots@100");
}

void KILN_CALL on_ui_tick_bridge(const KilnUiScreen* s, void*) {
    if (!s) return;
    for (size_t i = 0; i < tick_fns.size(); ++i) tick_fns[i](s->frame, tick_users[i]);
}

void setup_memory_and_env() {
    g_play_obj.assign(0x3100, 0);
    g_models_obj.assign(0x8f70 * 2, 0);
    g_gem_rows_obj.assign(0x48 * 2, 0);
    g_gem_sockets_obj.assign(0x48, 0);
    std::memset(g_sys, 0, sizeof(g_sys));
    std::memset(g_ui_app_obj, 0, sizeof(g_ui_app_obj));
    std::memset(g_data_obj, 0, sizeof(g_data_obj));
    std::memset(g_state_obj, 0, sizeof(g_state_obj));
    std::memset(g_gem_selector, 0, sizeof(g_gem_selector));
    std::memset(g_map_scope, 0, sizeof(g_map_scope));
    std::memset(g_map_node, 0, sizeof(g_map_node));
    std::memset(g_map_view, 0, sizeof(g_map_view));

    // UI system: sys10 = g_sys + 0x10; sys10 + ui/sys.data (0x70) -> g_data_obj
    put<uintptr_t>(g_sys, 0x10 + 0x70, reinterpret_cast<uintptr_t>(g_data_obj));
    const float vp[4] = {0.0f, 0.0f, 2560.0f, 1440.0f};
    std::memcpy(g_sys + 0x38, vp, sizeof(vp));
    put<float>(g_sys, 0x30, 1920.0f);
    put<float>(g_sys, 0x34, 1080.0f);
    put<float>(g_sys, 0x48, 2560.0f / 1920.0f);

    // UiApp -> data -> state -> play
    g_ui_app_ptr = reinterpret_cast<uintptr_t>(g_ui_app_obj);
    put<uintptr_t>(g_ui_app_obj, 0x18, reinterpret_cast<uintptr_t>(g_data_obj));
    put<uintptr_t>(g_data_obj, 0x00, reinterpret_cast<uintptr_t>(g_state_obj));
    g_state_obj[0x0c] = KILN_UI_STATE_PLAY;
    put<uintptr_t>(g_state_obj, 0x38, reinterpret_cast<uintptr_t>(g_play_obj.data()));

    // Play data: localEntity 77, hud_screen 45, models[2]
    put<uint32_t>(g_play_obj.data(), 0x18, 77u);
    g_play_obj[0x1cd8] = 45;
    put<uintptr_t>(g_play_obj.data(), 0x3060, reinterpret_cast<uintptr_t>(g_models_obj.data()));
    put<uint64_t>(g_play_obj.data(), 0x3068, 2ull);
    put<uint32_t>(g_models_obj.data(), 0, 99u);
    put<uint32_t>(g_models_obj.data(), 0x8f70, 77u);
    put<uintptr_t>(g_models_obj.data(), 0x8f70 + 0x6b40, reinterpret_cast<uintptr_t>(g_gem_sockets_obj.data()));
    put<uint64_t>(g_models_obj.data(), 0x8f70 + 0x6b48, 1ull);
    put<uintptr_t>(g_models_obj.data(), 0x8f70 + 0x2d8, reinterpret_cast<uintptr_t>(g_gem_rows_obj.data()));
    put<uint64_t>(g_models_obj.data(), 0x8f70 + 0x2e0, 1ull);

    // GemForge rows + sockets + selector + header
    fill_item_view(g_gem_rows_obj.data(), 0x5000, 2, 220, 1, 700);
    fill_item_view(g_gem_rows_obj.data() + 0x48, 0x5001, 3, 110, 5, 901);
    fill_item_view(g_gem_sockets_obj.data(), 700, 0, 111, 1, 800);
    put<uint32_t>(g_gem_selector, 0x10, 0x5000u);
    g_gem_selector[0x14] = 2;
    std::memcpy(g_gem_selector + 0x18, g_gem_rows_obj.data(), 0x48);
    g_gem_header = {reinterpret_cast<uintptr_t>(g_gem_rows_obj.data()), 2, 2, 0};

    // Visible slot descriptor
    fill_item_view(g_slot_desc.view_bytes, 0x5000, 0, 220, 1, 700);
    g_slot_desc.view = reinterpret_cast<uintptr_t>(g_slot_desc.view_bytes);

    // Map scope, node, view
    put<uintptr_t>(g_map_scope, 8, reinterpret_cast<uintptr_t>(g_map_node));
    const float mr[4] = {-400.0f, -1200.0f, 2560.0f, 2560.0f};
    std::memcpy(g_map_node + 0x114, mr, sizeof(mr));
    put<float>(g_map_view, 0x10, 0.25f);
    put<float>(g_map_view, 0x38, 10240.0f);
    put<float>(g_map_view, 0x3c, 10240.0f);
    put<float>(g_map_view, 0x28, 3000.0f);
    put<float>(g_map_view, 0x2c, 7000.0f);

    sym_map = {
        {"ui/GameUiFrame", kFrameAddr},
        {"ui/ConfirmFrameInsert", kConfirmInsertAddr},
        {"ui/ConfirmRenderer", kConfirmRendererAddr},
        {"ui/ConfirmUiApp", reinterpret_cast<uintptr_t>(&g_ui_app_ptr)},
        {"ui/UiApp", reinterpret_cast<uintptr_t>(&g_ui_app_ptr)},
        {"ui/ItemSlot", kItemSlotAddr},
        {"ui/SlotGeometry", kSlotGeometryAddr},
        {"ui/GemForgeGrid", kGemGridAddr},
        {"ui/GemForgeEnd", kGemEndAddr},
        {"ui/GemForgeMenu", 0x140000010ull},
        {"ui/GemForgeLists", 0x140000020ull},
        {"ui/GemForgeCandidates", 0x140000030ull},
        {"ui/GemForgeSourceRet", 0x140000040ull},
        {"ui/GemForgeSlotRet", 0x140000050ull},
        {"ui/GemForgeScreenCall", 0x140000060ull},
        {"ui/GemForgeListsCall", 0x140000070ull},
        {"ui/GemForgeGemsCall", 0x140000080ull},
        {"ui/GemForgeWeaponsCall", 0x140000090ull},
        {"ui/GemForgeSwitch", 0x1400000a0ull},
        {"ui/GemForgeLowerBoundary", 0x1400000b0ull},
        {"ui/PlayStateUi", 0x1400000c0ull},
        {"ui/MapCanvasDraw", kMapDrawAddr},
        {"ui/MapCenteringOpen", kMapCenteringAddr},
        {"ui/EntityScreenToggle", kToggleAddr},
    };

    cst_map = {
        {"ui/sys.data", 0x70},
        {"ui/state.ui_state", 0x0c},
        {"ui/state.play", 0x38},
        {"ui/play.hud_screen", 0x1cd8},
        {"ui/play.interaction", 0x1ce0},
        {"ui/play.localEntity", 0x18},
        {"ui/play.models", 0x3060},
        {"ui/play.modelsCount", 0x3068},
        {"ui/model.owner", 0},
        {"ui/model.stride", 0x8f70},
        {"ui/model.views", 0x2d8},
        {"ui/model.viewsCount", 0x2e0},
        {"ui/ui.data", 0x18},
        {"ui/view.stride", 0x48},
        {"ui/view.inventoryPage", 0x00},
        {"ui/view.slotIndex", 0x04},
        {"ui/view.item", 0x08},
        {"ui/view.count", 0x10},
        {"ui/view.pide", 0x18},
        {"ui/view.durability", 0x20},
        {"ui/view.durabilityMax", 0x24},
        {"ui/view.fuel", 0x28},
        {"ui/view.fuelMax", 0x2c},
        {"ui/view.level", 0x40},
        {"ui/view.rarity", 0x44},
        {"ui/slot.resultBytes", 0x20},
        {"ui/slot.hoverCandidate", 0x10},
        {"ui/sys.frame_arg", 0x10},
        {"ui/sys.canvas_w", 0x30},
        {"ui/sys.canvas_h", 0x34},
        {"ui/sys.viewport", 0x38},
        {"ui/sys.px_per_unit", 0x48},
        {"ui/gemforge.sockets", 0x6b40},
        {"ui/gemforge.socketCount", 0x6b48},
        {"ui/gemforge.mode", 0x00},
        {"ui/gemforge.selected", 0x10},
        {"ui/gemforge.weapon", 0x18},
        {"ui/gemforge.arrayData", 0x00},
        {"ui/gemforge.arrayCount", 0x08},
        {"ui/gemforge.arrayCapacity", 0x10},
        {"ui/scope.node", 8},
        {"ui/node.rect", 0x114},
        {"map/view.zoom", 0x10},
        {"map/view.size", 0x38},
        {"map/view.cursor", 0x28},
        {"map/centering.scope", 0x58},
    };

    cap_rows = {"ui.screens", "ui.slots.inspect", "ui.gemforge.inspect", "map.view", "map.open", "ui.confirm"};

    Env& e = env();
    e = Env{};
    e.owner_name = [](KilnOwner o) { return "mod:" + std::to_string(o); };
    e.owner_alive = [](KilnOwner) { return true; };
    e.registry_version = [] { return uint64_t{1}; };
    e.now_ms = [] { return 1000.0; };
    e.tick_ms = [] { return g_ticks; };
    e.client_side = [] { return true; };
    e.layout_supported = [] { return true; };
    e.build_verified = [] { return true; };
    e.row_available = [](const char* n) { return cap_rows.count(n) != 0; };
    e.feature_open = [](const char* n) { return cap_rows.count(n) != 0; };
    e.qualified = [](const char*, std::string*) { return true; };
    e.client = [](ClientNow* out) {
        *out = g_client;
        return true;
    };
    e.screen = [](KilnUiScreen* out) {
        if (!out) return false;
        out->size = sizeof(*out);
        return kui::game_screen(out) == KILN_OK;
    };
    e.read = [](void* dst, uintptr_t src, size_t n) {
        if (!src) return false;
        std::memcpy(dst, reinterpret_cast<const void*>(src), n);
        return true;
    };
    e.write = [](uintptr_t dst, const void* src, size_t n) {
        if (!dst) return false;
        std::memcpy(reinterpret_cast<void*>(dst), src, n);
        return true;
    };
    e.symbol = [](const char* n, uintptr_t* out) {
        const auto it = sym_map.find(n);
        if (it == sym_map.end()) return false;
        *out = it->second;
        return true;
    };
    e.constant = [](const char* n, int64_t* out) {
        const auto it = cst_map.find(n);
        if (it == cst_map.end()) return false;
        *out = it->second;
        return true;
    };
    e.hook_raw = [](uintptr_t t, const char* label, int32_t priority, void* fn, void** original) -> KilnResult {
        legacy_raws.push_back({t, label ? label : "", priority, fn, original});
        if (t == kGemGridAddr) {
            g_gem_grid_fn = reinterpret_cast<GemGridFn>(fn);
            *original = reinterpret_cast<void*>(&orig_gem_grid);
        } else if (t == kItemSlotAddr) {
            g_item_slot_fn = reinterpret_cast<ItemSlotFn>(fn);
            *original = reinterpret_cast<void*>(&orig_item_slot);
        } else if (t == kMapDrawAddr) {
            g_map_draw_fn = reinterpret_cast<MapDrawFn>(fn);
            *original = reinterpret_cast<void*>(&orig_map_draw);
        } else if (t == kConfirmRendererAddr) {
            g_confirm_entry_fn = reinterpret_cast<ConfirmRendererFn>(fn);
            *original = reinterpret_cast<void*>(&orig_confirm_renderer);
        } else {
            *original = reinterpret_cast<void*>(&orig_map_draw);
        }
        return KILN_OK;
    };
    e.hook_mid = [](uintptr_t t, const char* label, KilnMidFn fn) -> KilnResult {
        legacy_mids.push_back({t, label ? label : "", fn});
        if (t == kGemEndAddr) g_gem_end_mid = fn;
        if (t == kSlotGeometryAddr) g_slot_geom_mid = fn;
        return KILN_OK;
    };
    e.gemforge_abi = [] { return true; };
    e.item_category = [](uint32_t id, uint8_t* cat) {
        if (id == 220) {
            *cat = 2;
            return 1;
        }
        if (id == 110 || id == 111) {
            *cat = 15;
            return 1;
        }
        return 0;
    };
    e.call_gemforge = [](KilnUiGemForgeFn fn, const KilnUiGemForgeFrame* m, const KilnUiGemForgeCandidate* r, uint32_t n,
                         void* u) {
        fn(m, r, n, u);
        return true;
    };
    e.call_slots_v2 = [](KilnUiSlotsFnV2 fn, const KilnUiSlotsFrame* f, const KilnUiVisibleSlotV2* s, uint32_t n,
                         void* u) {
        fn(f, s, n, u);
        return true;
    };
    e.subscribe_ui_tick = [](void (*fn)(uint64_t, void*), void* user) {
        tick_fns.push_back(fn);
        tick_users.push_back(user);
        return true;
    };
    e.hud_value = [](const char* n) -> int64_t {
        if (std::strcmp(n, "InGame") == 0) return 1;
        if (std::strcmp(n, "InGameMenu") == 0) return 4;
        if (std::strcmp(n, "Map") == 0) return 5;
        return -1;
    };
    e.thread_id = []() -> uint32_t { return 1; };
    e.call_map_toggle = [](uintptr_t, uintptr_t, uint8_t type) {
        ++map_toggles;
        last_toggle_type = type;
        return true;
    };
    e.call_map_done = [](KilnMapDoneFn fn, const KilnMapResult* r, void* u) {
        fn(r, u);
        return true;
    };
    e.call_confirm = [](uintptr_t, uint8_t* a, const text::GameText* t, const text::GameText* b, const text::GameText* y,
                        const text::GameText* n, bool* keep) {
        *keep = g_confirm_entry_fn ? g_confirm_entry_fn(a, t, b, y, n) : orig_confirm_renderer(a, t, b, y, n);
        return true;
    };
    e.call_confirm_done = [](KilnUiConfirmDoneFn fn, const KilnUiConfirmResult* r, void* u) {
        fn(r, u);
        return true;
    };
}

void run() {
    map_reset_for_tests();
    slots_reset_for_tests();
    gemforge_reset_for_tests();
    confirm_reset_for_tests();
    legacy_raws.clear();
    legacy_mids.clear();
    tick_fns.clear();
    tick_users.clear();
    confirm_draws = 0;
    map_toggles = 0;
    gem_sub_calls = 0;
    slots_sub_calls = 0;
    pilot_trace::events.clear();
    pilot_trace::popups_begins = 0;
    pilot_trace::native_image_frames = 0;

    setup_memory_and_env();

    HookInstallLog log;
    g_log = &log;
    log.symbols["ui/GameUiFrame"] = kFrameAddr;
    log.symbols["ui/ConfirmFrameInsert"] = kConfirmInsertAddr;
    log.symbols["preview/UiSlotHook"] = kSlotLoadedAddr;
    log.features = {"ui.screens", "ui.confirm", "ui.character_preview_backend"};
    log.original_handler = &fake_game_ui_frame;

    kiln::gate::GameFunctionsCore core(make_gf_env(&log));
    active_gf = core.table();
    gf::bind(active_gf);

    // Wire KilnApi for real game.cpp (kui::game_install).
    static KilnApi host_api{};
    host_api.size = sizeof(host_api);
    host_api.feature = [](KilnStr s) -> bool {
        return std::string_view(s.ptr, s.len) == "ui.screens";
    };
    host_api.symbol = [](KilnStr s, uintptr_t* out) -> KilnResult {
        const auto it = sym_map.find(std::string(s.ptr, s.len));
        if (it == sym_map.end()) return KILN_ERR_NOT_FOUND;
        *out = it->second;
        return KILN_OK;
    };
    host_api.constant = [](KilnStr s, int64_t* out) -> KilnResult {
        const auto it = cst_map.find(std::string(s.ptr, s.len));
        if (it == cst_map.end()) return KILN_ERR_NOT_FOUND;
        *out = it->second;
        return KILN_OK;
    };
    static uint32_t gf_service_lookups = 0;
    gf_service_lookups = 0;
    host_api.service = [](KilnStr name, uint32_t) -> const void* {
        if (std::string_view(name.ptr, name.len) == KILN_GATE_FUNCTIONS_SERVICE) {
            ++gf_service_lookups;
            return active_gf;
        }
        return nullptr;
    };
    kui::g_api = &host_api;
    kui::g_owner = 10;

    // 1) Install ALL 4 real ui.gameUiFrame consumers + BOTH real confirmInsert consumers:
    //    - screens@0 via kui::game_install()
    CHECK(kui::game_install(), "real game.cpp game_install() succeeds via kiln.gate.functions");
    CHECK(gf_service_lookups == 0, "game_gf_api() reuses gf::bound() without locking core service registry (lookups=%u)",
          gf_service_lookups);
    CHECK(kiln::test::installs == 0, "game.cpp did not install a legacy RawHook for ui/GameUiFrame (got %d)",
          kiln::test::installs);

    // Bridge game.cpp's UI ticks into ui_values/ui_map/ui_native_confirm's tick subscribers.
    KilnHandle tick_h = 0;
    CHECK(kui::game_subscribe_tick(kui::g_owner, &on_ui_tick_bridge, nullptr, &tick_h) == KILN_OK,
          "subscribe to game.cpp UI tick");

    //    - gemforge@110 via subscribe_gemforge_candidates
    KilnUiRegistration reg{};
    reg.size = sizeof(reg);
    CHECK(table()->subscribe_gemforge_candidates(20, &on_gem_sub, nullptr, &reg) == KILN_OK && reg.ok,
          "real ui_values_gemforge installs cleanly");

    //    - slots@100 via subscribe_slots_v2
    reg = {};
    reg.size = sizeof(reg);
    CHECK(slots_table()->subscribe(21, sizeof(KilnUiVisibleSlotV2), &on_slots_sub, nullptr, &reg) == KILN_OK && reg.ok,
          "real ui_values_slots installs cleanly");

    //    - map@90 + map.open#confirmInsert (scheduled on first view/state, installed on first UI tick)
    KilnMapState ms{};
    ms.size = sizeof(ms);
    CHECK(map_table()->state(&ms) == KILN_OK, "real ui_map plans cleanly");

    //    - ui.confirm#confirmInsert (scheduled on first status, installed on first UI tick)
    KilnUiConfirmStatus cs{};
    cs.size = sizeof(cs);
    CHECK(confirm_table()->status(&cs) == KILN_OK && cs.available == 1, "real ui_native_confirm plans cleanly");

    // Drive one frame through the single GameFunctionsCore entry trampoline so game.cpp's post-frame UI tick
    // runs install_tick() for ui_map and install_on_tick() for ui_native_confirm.
    const auto* entry = log.entry_for(kFrameAddr);
    CHECK(entry && entry->trampoline, "single GameFunctionsCore physical entry hook installed for ui.gameUiFrame");
    KilnCallFrame call_frame{};
    call_frame.gpr[0] = reinterpret_cast<uintptr_t>(g_sys + 0x10);
    call_frame.gpr[1] = 0;
    if (entry && entry->trampoline) entry->trampoline(&call_frame, entry->user);

    // Verify ZERO legacy raw hooks on ui/GameUiFrame and ZERO legacy mid hooks on ui/ConfirmFrameInsert!
    size_t legacy_frame_hooks = 0;
    for (const auto& r : legacy_raws)
        if (r.target == kFrameAddr) ++legacy_frame_hooks;
    size_t legacy_confirm_insert_hooks = 0;
    for (const auto& m : legacy_mids)
        if (m.target == kConfirmInsertAddr) ++legacy_confirm_insert_hooks;
    CHECK(legacy_frame_hooks == 0,
          "zero legacy env().hook_raw calls on ui/GameUiFrame (got %zu)", legacy_frame_hooks);
    CHECK(legacy_confirm_insert_hooks == 0,
          "zero legacy env().hook_mid calls on ui/ConfirmFrameInsert (got %zu)", legacy_confirm_insert_hooks);

    // Verify EXACTLY ONE physical entry hook on ui.gameUiFrame (shared by all 4 consumers = 8 subs)!
    CHECK(log.entry_count_for(kFrameAddr) == 1,
          "all 4 real consumers share 1 physical ui.gameUiFrame entry hook (got %zu)",
          log.entry_count_for(kFrameAddr));
    KilnGameFuncInfo gf_info{};
    gf_info.size = sizeof(gf_info);
    CHECK(active_gf->info(gf::ui::gameUiFrame::kStableId, &gf_info) == KILN_OK &&
              gf_info.state == KILN_GF_STATE_HOOKED && gf_info.subscriber_count == 8,
          "ui.gameUiFrame has 8 subscribers (4 before + 4 after; got %u)", gf_info.subscriber_count);

    // Verify EXACTLY ONE physical tap hook on ui.gameUiFrame#confirmInsert (shared by ui.confirm + ui.map = 2 subs)!
    CHECK(log.tap_count_for(kConfirmInsertAddr) == 1,
          "ui.confirm and ui.map share 1 physical confirmInsert tap hook (got %zu)",
          log.tap_count_for(kConfirmInsertAddr));
    KilnGameFuncTapInfo tap_info{};
    tap_info.size = sizeof(tap_info);
    CHECK(active_gf->tap_info(gf::ui::gameUiFrame::kStableId, gf::ui::gameUiFrame::tap_confirmInsert::kTapIndex,
                              &tap_info) == KILN_OK &&
              tap_info.state == KILN_GF_STATE_HOOKED && tap_info.subscriber_count == 2,
          "confirmInsert tap has 2 multiplexed subscribers (ui.confirm + ui.map; got %u)", tap_info.subscriber_count);

    // 2) Drive a full captured frame with all 4 real consumers active and verify exact execution order + real data!
    pilot_trace::events.clear();
    pilot_trace::record_real_order = true;
    g_hud_screen_value = 45;  // Gem Forge screen
    g_run_gem_and_slots = true;
    g_run_map_draw = true;
    g_fire_confirm_insert = true;  // first observed frame clears g_vanilla_before in ui_native_confirm
    if (entry && entry->trampoline) entry->trampoline(&call_frame, entry->user);
    pilot_trace::record_real_order = false;

    const std::vector<std::string> real_seq = {
        "before:screens@0", "original", "after:screens@0", "after:slots@100", "after:gemforge@110"};
    CHECK(pilot_trace::events == real_seq,
          "real consumers execute in exact LIFO priority order (before:screens@0 -> original -> after:screens@0 -> after:slots@100 -> after:gemforge@110)");
    CHECK(gem_sub_calls >= 1 && gem_sub_saw_ok, "real ui_values_gemforge published coherent GemFrame after screens@0");
    CHECK(slots_sub_calls >= 1 && slots_sub_count == 1, "real ui_values_slots published 1 visible slot after screens@0");

    KilnMapView mv{};
    mv.size = sizeof(mv);
    CHECK(map_table()->view(&mv) == KILN_OK && (mv.flags & KILN_MAP_VIEW_OPEN) && mv.world_width == 10240.0f,
          "real ui_map published OPEN KilnMapView after screens@0");

    // 3) Multiplexed confirmInsert tap: queue BOTH a ui.confirm dialog AND a ui_map OPEN request on an InGame frame!
    g_hud_screen_value = 1;  // InGame
    g_run_gem_and_slots = false;
    g_run_map_draw = false;
    g_fire_confirm_insert = true;
    // Frame to move game.cpp's published screen to InGame (hud 1)
    if (entry && entry->trampoline) entry->trampoline(&call_frame, entry->user);

    uint64_t q_id = 0;
    CHECK(confirm_table()->request(30, KilnStr{"Confirm?", 8}, KilnStr{"Body", 4}, KilnStr{"Yes", 3}, KilnStr{"No", 2},
                                   [](const KilnUiConfirmResult*, void*) {}, nullptr, &q_id) == KILN_OK &&
              q_id != 0,
          "queue real confirmation question");
    uint64_t map_req_id = 0;
    KilnMapRequest mreq{};
    mreq.size = sizeof(mreq);
    mreq.op = KILN_MAP_OP_OPEN;
    mreq.screen = KILN_MAP_SCREEN_STANDALONE;
    mreq.zoom_step = -1;
    CHECK(map_table()->request(31, &mreq, [](const KilnMapResult*, void*) {}, nullptr, &map_req_id) == KILN_OK &&
              map_req_id != 0,
          "queue real map OPEN request");

    confirm_draws = 0;
    map_toggles = 0;
    if (entry && entry->trampoline) entry->trampoline(&call_frame, entry->user);
    CHECK(confirm_draws == 1 && map_toggles == 1 && last_toggle_type == 5,
          "ONE confirmInsert physical tap hook dispatches BOTH ui.confirm (draws=%d) AND ui.map (toggles=%d, type=%u)",
          confirm_draws, map_toggles, static_cast<unsigned>(last_toggle_type));

    // 4) Recursive GameUiFrame (depth 1 -> depth 2 -> depth 2 returns -> depth 1 returns):
    //    depth 2 must not clear outer TLS collectors or prematurely publish; depth 1 must publish once and reset TLS.
    g_hud_screen_value = 45;
    g_run_gem_and_slots = true;
    g_run_map_draw = true;
    g_fire_confirm_insert = false;
    g_active_call_frame = &call_frame;
    {
        // One sync frame so game.cpp publishes hud 45 before the recursive capture frame.
        if (entry && entry->trampoline) entry->trampoline(&call_frame, entry->user);
        const int gem_before = gem_sub_calls;
        const int slots_before = slots_sub_calls;
        gem_sub_saw_ok = false;
        slots_sub_count = 0;
        g_depth2_saw_outer_tls = false;
        g_depth2_skipped_publish = false;
        g_orig_mode = OrigMode::RecurseNormal;
        if (entry && entry->trampoline) entry->trampoline(&call_frame, entry->user);
        g_orig_mode = OrigMode::Normal;
        CHECK(g_depth2_saw_outer_tls && g_depth2_skipped_publish,
              "recursive depth-2 frame preserves outer TLS collectors and does not prematurely publish");
        CHECK(t_gem == nullptr && t_frame == nullptr && t_map == nullptr,
              "after recursive frame returns to depth 0, all TLS frame pointers are reset to null");
        CHECK(gem_sub_calls == gem_before + 1 && !gem_sub_saw_ok && slots_sub_calls == slots_before + 1 &&
                  slots_sub_count == 1,
              "outer depth-1 frame publishes once at depth 0 (slots ok; gemforge sees frame+2 and refuses stale frame)");
        KilnMapView mv_rec{};
        mv_rec.size = sizeof(mv_rec);
        CHECK(map_table()->view(&mv_rec) == KILN_OK && (mv_rec.flags & KILN_MAP_VIEW_OPEN),
              "outer depth-1 frame preserves and publishes OPEN map view after depth-2 returns");
    }

    // 5) Original GameUiFrame unwinds/throws at depth 1 (skipping after): next frame must recover cleanly,
    //    never leaving t_gem/t_frame/t_map wedged or gem_ring().drawing stuck true.
    {
        bool threw = false;
        g_orig_mode = OrigMode::ThrowOnce;
        try {
            if (entry && entry->trampoline) entry->trampoline(&call_frame, entry->user);
        } catch (const TestOriginalThrow&) {
            threw = true;
        }
        g_orig_mode = OrigMode::Normal;
        CHECK(threw, "simulated depth-1 original throw unwinds past dispatch");

        const int gem_before = gem_sub_calls;
        const int slots_before = slots_sub_calls;
        gem_sub_saw_ok = false;
        slots_sub_count = 0;
        if (entry && entry->trampoline) entry->trampoline(&call_frame, entry->user);
        CHECK(t_gem == nullptr && t_frame == nullptr && t_map == nullptr,
              "next frame after depth-1 original unwind resets all TLS pointers to null");
        CHECK(gem_sub_calls == gem_before + 1 && gem_sub_saw_ok && slots_sub_calls == slots_before + 1 &&
                  slots_sub_count == 1,
              "next frame after depth-1 original unwind recovers and publishes gemforge + slots cleanly");
        KilnUiGemForgeFrame gf_copy{};
        gf_copy.size = sizeof(gf_copy);
        KilnUiGemForgeCandidate gf_rows[4]{};
        for (auto& row : gf_rows) row.size = sizeof(row);
        uint32_t req = 0;
        CHECK(gemforge_copy(20, 0, 0, &gf_copy, gf_rows, 4, &req) == KILN_OK && gf_copy.ok == 1 && req == 2,
              "gemforge_copy succeeds after depth-1 unwind recovery (r.drawing not stuck true)");
        KilnMapView mv_after{};
        mv_after.size = sizeof(mv_after);
        CHECK(map_table()->view(&mv_after) == KILN_OK && (mv_after.flags & KILN_MAP_VIEW_OPEN),
              "ui_map recovers and publishes OPEN view after depth-1 unwind");
    }

    // 6) Recursive depth-2 throws/unwinds and is caught inside depth-1 original: AfterGuard runs depth-2's
    //    after hooks during unwind (so depth-2 pops its own nesting cleanly and screens@0's after_frame()
    //    advances screen.frame to frame + 2, matching OrigMode::RecurseNormal). Depth-1 then closes cleanly
    //    with zero leaked TLS depth, and a subsequent normal frame still publishes gemforge + slots cleanly.
    {
        const int gem_before = gem_sub_calls;
        const int slots_before = slots_sub_calls;
        gem_sub_saw_ok = false;
        slots_sub_count = 0;
        g_depth2_saw_outer_tls = false;
        g_depth2_skipped_publish = false;
        g_orig_mode = OrigMode::RecurseThrowCaught;
        if (entry && entry->trampoline) entry->trampoline(&call_frame, entry->user);
        g_orig_mode = OrigMode::Normal;
        CHECK(g_depth2_saw_outer_tls && g_depth2_skipped_publish,
              "caught depth-2 unwind leaves outer TLS intact until depth-1 closes");
        CHECK(t_gem == nullptr && t_frame == nullptr && t_map == nullptr,
              "depth-1 after closes cleanly and clears all TLS pointers with zero leaked depth");
        CHECK(gem_sub_calls == gem_before + 1 && !gem_sub_saw_ok && slots_sub_calls == slots_before + 1 &&
                  slots_sub_count == 1,
              "depth-1 publishes once after caught depth-2 unwind (slots ok; gemforge sees frame+2 via AfterGuard and refuses stale frame)");

        const int gem_next = gem_sub_calls;
        const int slots_next = slots_sub_calls;
        gem_sub_saw_ok = false;
        slots_sub_count = 0;
        if (entry && entry->trampoline) entry->trampoline(&call_frame, entry->user);
        CHECK(t_gem == nullptr && t_frame == nullptr && t_map == nullptr,
              "subsequent normal frame after caught depth-2 unwind clears all TLS pointers");
        CHECK(gem_sub_calls == gem_next + 1 && gem_sub_saw_ok && slots_sub_calls == slots_next + 1 &&
                  slots_sub_count == 1,
              "subsequent normal frame after caught depth-2 unwind publishes gemforge + slots cleanly");
    }

    // 7) Earlier before subscriber faults (priority 120): GameFunctionsCore removes only the faulting subscriber,
    //    and all downstream before + after subscribers (gemforge@110, slots@100, map@90, screens@0) still run.
    {
        int fault_hits = 0;
        auto bad_before = gf::ui::gameUiFrame::before(
            active_gf, 99,
            [&](const auto&) {
                ++fault_hits;
                throw TestSubFault{};
            },
            /*priority=*/120);
        CHECK(static_cast<bool>(bad_before), "attach faulting before subscriber at priority 120");
        const int gem_before = gem_sub_calls;
        const int slots_before = slots_sub_calls;
        gem_sub_saw_ok = false;
        slots_sub_count = 0;
        if (entry && entry->trampoline) entry->trampoline(&call_frame, entry->user);
        CHECK(fault_hits == 1 && gem_sub_calls == gem_before + 1 && gem_sub_saw_ok &&
                  slots_sub_calls == slots_before + 1 && slots_sub_count == 1 &&
                  t_gem == nullptr && t_frame == nullptr && t_map == nullptr,
              "fault in earlier before subscriber does not prevent downstream before/after from running and publishing");
        // Next frame: faulting subscriber stays removed and does not run again.
        if (entry && entry->trampoline) entry->trampoline(&call_frame, entry->user);
        CHECK(fault_hits == 1, "faulted before subscriber is removed and never fires again");
        bad_before.reset();
    }
    g_active_call_frame = nullptr;

    // 8) Verify hooks.json / report_json includes KilnOwner{0} subscriptions with non-empty owner name.
    {
        const std::string report = core.report_json_string();
        CHECK(report.find("\"ui.gameUiFrame\"") != std::string::npos &&
                  report.find("\"kiln.core\"") != std::string::npos,
              "report_json reports KilnOwner{0} subscriptions with non-empty owner name");
    }

    // 9) Unload game.cpp (screens@0) independently (twice: idempotent) -> game.cpp stops firing while
    //    gemforge/slots/map still run both before and after cleanly even with game.cpp unloaded!
    const int popups_before_unload = pilot_trace::popups_begins;
    const int slots_before_unload = slots_sub_calls;
    const int gem_before_unload = gem_sub_calls;
    kui::game_unload();
    kui::game_unload();  // idempotent: no double-unsubscribe or crash
    CHECK(active_gf->info(gf::ui::gameUiFrame::kStableId, &gf_info) == KILN_OK && gf_info.subscriber_count == 6,
          "game_unload() removes only game.cpp's 2 subscriptions, leaving 6 (got %u)", gf_info.subscriber_count);
    if (entry && entry->trampoline) entry->trampoline(&call_frame, entry->user);
    CHECK(pilot_trace::popups_begins == popups_before_unload && slots_sub_calls == slots_before_unload + 1 &&
              gem_sub_calls == gem_before_unload + 1 && t_gem == nullptr && t_frame == nullptr && t_map == nullptr,
          "after game_unload(), screens@0 stops while slots@100, gemforge@110, and map@90 continue and clear TLS cleanly");
    {
        auto& r = gem_ring();
        std::lock_guard lk(r.mu);
        CHECK(!r.drawing, "gem_ring().drawing is cleared after standalone frame with game.cpp unloaded");
    }

    // 10) Partial failure rollback in kui::game_install(): if the 2nd subscribe (before) fails after the 1st
    //     subscribe (after) succeeds, game_install() returns false and rolls back the 1st subscription cleanly!
    {
        static const KilnGateFunctionsApi* real_api = nullptr;
        static int sub_calls = 0;
        real_api = active_gf;
        sub_calls = 0;
        KilnGateFunctionsApi failing_api = *active_gf;
        failing_api.subscribe = [](KilnOwner owner, const KilnGameFuncSubDesc* desc, KilnGameFuncFn fn, void* user,
                                   KilnHandle* out) -> KilnResult {
            if (++sub_calls == 2) return KILN_ERR_INTERNAL;
            return real_api->subscribe(owner, desc, fn, user, out);
        };
        const KilnGateFunctionsApi* saved_gf = active_gf;
        active_gf = &failing_api;
        gf::bind(&failing_api);
        CHECK(!kui::game_install(), "game_install() fails when 2nd subscribe fails after 1st succeeds");
        active_gf = saved_gf;
        gf::bind(active_gf);
        CHECK(active_gf->info(gf::ui::gameUiFrame::kStableId, &gf_info) == KILN_OK && gf_info.subscriber_count == 6,
              "failed game_install() rolled back its 1st subscription cleanly (subscriber_count=%u)",
              gf_info.subscriber_count);
    }

    // 1B review test 6: game_gf_api() and the core services' gf_api() took gf::bound() through every install, frame,
    // unload and the rollback above, not only the first install
    CHECK(gf_service_lookups == 0, "no kiln.gate.functions lookup after the first bind across the whole run (lookups=%u)",
          gf_service_lookups);

    // Clean up all static subscriptions before core leaves scope.
    kui::game_unload();
    map_reset_for_tests();
    slots_reset_for_tests();
    gemforge_reset_for_tests();
    confirm_reset_for_tests();
    gf::bind(nullptr);
    active_gf = nullptr;
    g_log = nullptr;
}

}  // namespace real_e2e

// =====================================================================================================================
// Test 3: ui.gameUiFrame::tap_slotLoaded and ui.recordFrame::{tap_entry, tap_recordHook} + register isolation
// =====================================================================================================================
void test_preview_taps_and_isolation() {
    HookInstallLog log;
    constexpr uintptr_t kSlotLoadedAddr = 0x140bd0fd7ull;
    constexpr uintptr_t kRecordEntryAddr = 0x140861990ull;
    constexpr uintptr_t kRecordHookAddr = 0x140861f7full;
    log.symbols["preview/UiSlotHook"] = kSlotLoadedAddr;
    log.symbols["preview/RecordFrame"] = kRecordEntryAddr;
    log.symbols["preview/RecordHook"] = kRecordHookAddr;
    log.features.insert("ui.character_preview_backend");

    kiln::gate::GameFunctionsCore core(make_gf_env(&log));
    const KilnGateFunctionsApi* api = core.table();

    uintptr_t got_slot_a = 0, got_slot_b = 0;
    uintptr_t got_app = 0, got_r14 = 0, got_rbp = 0;

    // Two owners subscribe to tap_slotLoaded -> ONE physical tap hook.
    auto slot_a = gf::ui::gameUiFrame::tap_slotLoaded::observe(
        api, 201, [&](const auto& ev) { got_slot_a = reinterpret_cast<uintptr_t>(ev.uiSlot); });
    auto slot_b = gf::ui::gameUiFrame::tap_slotLoaded::observe(
        api, 202, [&](const auto& ev) { got_slot_b = reinterpret_cast<uintptr_t>(ev.uiSlot); });

    // Also attach a raw observe tap callback that tries to clobber registers, proving Core enforces read-only isolation.
    KilnGameFuncTapDesc rogue{};
    rogue.size = sizeof(rogue);
    rogue.func_id = gf::ui::gameUiFrame::kStableId;
    rogue.tap_index = gf::ui::gameUiFrame::tap_slotLoaded::kTapIndex;
    rogue.mode = KILN_GF_TAP_OBSERVE;
    rogue.priority = 50;
    KilnHandle rogue_h = 0;
    CHECK(api->subscribe_tap(
              203, &rogue,
              [](KilnRegisters* r, uintptr_t, void*) {
                  r->rcx = 0xDEADBEEFull;
                  r->rax = 0xBADCAFEull;
                  r->r14 = 0x1337ull;
              },
              nullptr, &rogue_h) == KILN_OK,
          "attach raw observe tap subscriber for isolation check");

    auto rec_entry = gf::ui::recordFrame::tap_entry::observe(
        api, 201, [&](const auto& ev) { got_app = reinterpret_cast<uintptr_t>(ev.application); });
    auto rec_hook = gf::ui::recordFrame::tap_recordHook::observe(api, 201, [&](const auto& ev) {
        got_r14 = reinterpret_cast<uintptr_t>(ev.optionsSlot);
        got_rbp = reinterpret_cast<uintptr_t>(ev.frameBase);
    });

    CHECK(slot_a && slot_b && rec_entry && rec_hook, "all preview tap subscriptions succeed");
    CHECK(log.tap_count_for(kSlotLoadedAddr) == 1, "tap_slotLoaded installs 1 physical tap hook");
    CHECK(log.tap_count_for(kRecordEntryAddr) == 1, "recordFrame#entry installs 1 physical tap hook");
    CHECK(log.tap_count_for(kRecordHookAddr) == 1, "recordFrame#recordHook installs 1 physical tap hook");

    // Fire tap_slotLoaded through physical trampoline and verify BOTH typed subscribers see exact rcx AND registers stay untouched.
    {
        KilnRegisters regs{};
        regs.rax = 0xAAAAAAAAull;
        regs.rcx = 0x140ABCDEF0ull;
        regs.r14 = 0xBBBBBBBBull;
        const KilnRegisters before = regs;
        const auto* tap = log.tap_for(kSlotLoadedAddr);
        CHECK(tap && tap->trampoline, "slotLoaded trampoline installed");
        tap->trampoline(&regs, tap->user);
        CHECK(got_slot_a == 0x140ABCDEF0ull && got_slot_b == 0x140ABCDEF0ull,
              "slotLoaded delivers uiSlot to all subscribers even after rogue observe callback mutated snapshot");
        CHECK(std::memcmp(&regs, &before, sizeof(regs)) == 0,
              "slotLoaded enforces read-only register isolation across all subscribers");
    }

    // Fire ui.recordFrame::tap_entry and tap_recordHook.
    {
        KilnRegisters entry_regs{};
        entry_regs.rcx = 0x200000100ull;
        const KilnRegisters entry_before = entry_regs;
        const auto* tap = log.tap_for(kRecordEntryAddr);
        CHECK(tap && tap->trampoline, "recordFrame#entry trampoline installed");
        tap->trampoline(&entry_regs, tap->user);
        CHECK(got_app == 0x200000100ull && std::memcmp(&entry_regs, &entry_before, sizeof(entry_regs)) == 0,
              "recordFrame#entry delivers application (rcx) with register isolation");
    }
    {
        KilnRegisters hook_regs{};
        hook_regs.r14 = 0x200034528ull;
        hook_regs.rbp = 0x7FFF00001200ull;
        const KilnRegisters hook_before = hook_regs;
        const auto* tap = log.tap_for(kRecordHookAddr);
        CHECK(tap && tap->trampoline, "recordFrame#recordHook trampoline installed");
        tap->trampoline(&hook_regs, tap->user);
        CHECK(got_r14 == 0x200034528ull && got_rbp == 0x7FFF00001200ull &&
                  std::memcmp(&hook_regs, &hook_before, sizeof(hook_regs)) == 0,
              "recordFrame#recordHook delivers optionsSlot (r14) and frameBase (rbp) with register isolation");
    }

    // Revoke owner 201 -> owner 202 on tap_slotLoaded still receives updates!
    log.dead_owners.insert(201);
    const uint32_t revoked = core.revoke_owner(201);
    CHECK(revoked == 3, "revoking owner 201 removes its 3 tap subscriptions (got %u)", revoked);
    got_slot_a = 0;
    got_slot_b = 0;
    got_app = 0;
    got_r14 = 0;
    got_rbp = 0;
    {
        KilnRegisters regs{};
        regs.rcx = 0x1409999999ull;
        const auto* tap = log.tap_for(kSlotLoadedAddr);
        tap->trampoline(&regs, tap->user);
        CHECK(got_slot_a == 0 && got_slot_b == 0x1409999999ull,
              "owner 202 still receives tap_slotLoaded after owner 201 is revoked");
    }

    api->unsubscribe(rogue_h);
    slot_a.reset();
    slot_b.reset();
    rec_entry.reset();
    rec_hook.reset();
}

// =====================================================================================================================
// Test 4: ui_native_enemybars + ui_native_damagenumbers migrated 100% onto GameFunctionsCore (zero legacy raw/mid hooks)
// =====================================================================================================================
void test_enemybars_and_damagenumbers_gf() {
    auto fn_subs = [](const KilnGateFunctionsApi* api, uint32_t stable_id) -> uint32_t {
        KilnGameFuncInfo info{};
        info.size = sizeof(info);
        return api->info(stable_id, &info) == KILN_OK ? info.subscriber_count : 999u;
    };
    auto tap_subs = [](const KilnGateFunctionsApi* api, uint32_t stable_id, uint32_t tap_idx) -> uint32_t {
        KilnGameFuncTapInfo info{};
        info.size = sizeof(info);
        return api->tap_info(stable_id, tap_idx, &info) == KILN_OK ? info.subscriber_count : 999u;
    };

    // ---- 4a. EnemyBars through real GameFunctionsCore (env().hook_raw == nullptr, env().hook_mid == nullptr) ----
    {
        static std::map<std::string, uintptr_t> s_syms;
        static std::map<std::string, int64_t> s_csts;
        alignas(16) static uint8_t s_ui_sys[0x120]{};
        alignas(16) static uint8_t s_frame_ctx[0x200]{};
        alignas(16) static uint8_t s_game_data[0x400]{};
        static uint64_t s_frame_ctx_ptr = 0;
        static const KilnGateFunctionsApi* s_eb_api = nullptr;
        static HookInstallLog* s_eb_log = nullptr;
        static uint8_t s_hostile_hide = 0;
        static uint8_t s_friendly_hide = 0;
        static bool s_nested_frame_done = false;
        static bool s_hostile_suppressed = false;
        static bool s_friendly_suppressed = false;
        alignas(16) static uint8_t s_w_hostile[0x400]{};
        alignas(16) static uint8_t s_w_friendly[0x400]{};

        constexpr uintptr_t kEbFrame = 0x140d01000ull;
        constexpr uintptr_t kEbWidgets = 0x140d02000ull;
        constexpr uintptr_t kEbGate = 0x140d02300ull;
        constexpr uintptr_t kEbDraw = 0x140d03000ull;
        constexpr uintptr_t kEbAlpha = 0x140d04000ull;

        s_syms = {
            {"ui/GameUiFrame", kEbFrame},
            {"ui/DoCachedHealthWidgets", kEbWidgets},
            {"ui/EnemyBarGate", kEbGate},
            {"ui/DrawCachedHealthWidget", kEbDraw},
            {"ui/ComputeWidgetAlpha", kEbAlpha},
            {"ui/UiApp", reinterpret_cast<uintptr_t>(&s_frame_ctx_ptr)},
        };
        s_csts = {
            {"ui/sys.frame_arg", 0x10},
            {"ui/sys.viewport", 0x40},
            {"ui/sys.px_per_unit", 0x50},
            {"ui/sys.canvas_w", 0x54},
            {"ui/sys.canvas_h", 0x58},
            {"ui/eb.cache_count", 0x10},
            {"ui/eb.setting_friendly", 0x3398b},
            {"ui/eb.setting_hostile", 0x33989},
            {"ui/eb.draw_bias", static_cast<int64_t>(static_cast<uint32_t>(static_cast<int32_t>(-0x200)))},
            {"ui/eb.w_entity", 0x00},
            {"ui/eb.w_kind", 0x08},
            {"ui/eb.w_health", 0x0c},
            {"ui/eb.w_max_health", 0x10},
            {"ui/eb.w_smooth_hp", 0x14},
            {"ui/eb.w_level", 0x18},
            {"ui/eb.w_vis_mode", 0x20},
            {"ui/eb.w_has_status", 0x24},
            {"ui/eb.w_fade_ts", 0x28},
            {"ui/eb.w_fade", 0x30},
            {"ui/eb.w_scale", 0x34},
            {"ui/eb.w_canvas_primary", 0x40},
            {"ui/eb.w_canvas_clamped", 0x48},
            {"ui/eb.w_use_clamped", 0x50},
            {"ui/eb.w_keep_vis", 0x54},
            {"ui/eb.w_expired", 0x58},
            {"ui/eb.w_keep_alive", 0x5c},
            {"ui/eb.ui_game_data", 0xd0},
            {"ui/eb.hud_valid", 0x38},
            {"ui/eb.hud_settings", 0x120},
            {"ui/eb.hud_scale", 0x24},
        };

        std::memset(s_ui_sys, 0, sizeof s_ui_sys);
        std::memset(s_frame_ctx, 0, sizeof s_frame_ctx);
        std::memset(s_game_data, 0, sizeof s_game_data);
        const uintptr_t sys10 = reinterpret_cast<uintptr_t>(s_ui_sys + 0x10);
        const int64_t now_ns = 2500000000LL;
        std::memcpy(s_ui_sys + 0x18, &now_ns, 8);
        const float vp[4] = {20.0f, 10.0f, 1920.0f, 1080.0f};
        std::memcpy(s_ui_sys + 0x40, vp, sizeof vp);
        const float ppu = 1.5f, cw = 1280.0f, ch = 720.0f;
        std::memcpy(s_ui_sys + 0x50, &ppu, 4);
        std::memcpy(s_ui_sys + 0x54, &cw, 4);
        std::memcpy(s_ui_sys + 0x58, &ch, 4);
        s_frame_ctx_ptr = reinterpret_cast<uintptr_t>(s_frame_ctx);
        std::memcpy(s_frame_ctx + 0x10, &sys10, 8);
        const uintptr_t gd_ptr = reinterpret_cast<uintptr_t>(s_game_data);
        std::memcpy(s_frame_ctx + 0xd0, &gd_ptr, 8);
        const int64_t valid = 1;
        std::memcpy(s_game_data + 0x38, &valid, 8);
        const float hud_scale = 1.25f;
        std::memcpy(s_game_data + 0x120 + 0x24, &hud_scale, 4);

        auto init_w = [](uint8_t* mem, uint32_t entity, uint8_t kind, int32_t hp, int32_t max_hp, uint16_t level,
                         float cx, float cy, float fade_mul) {
            std::memset(mem, 0, 0x400);
            std::memcpy(mem + 0x00, &entity, 4);
            mem[0x08] = kind;
            std::memcpy(mem + 0x0c, &hp, 4);
            std::memcpy(mem + 0x10, &max_hp, 4);
            std::memcpy(mem + 0x18, &level, 2);
            const int64_t fts = 2000000000LL;
            std::memcpy(mem + 0x28, &fts, 8);
            std::memcpy(mem + 0x30, &fade_mul, 4);
            const float sc = 1.0f;
            std::memcpy(mem + 0x34, &sc, 4);
            std::memcpy(mem + 0x40, &cx, 4);
            std::memcpy(mem + 0x44, &cy, 4);
            mem[0x5c] = 1;
        };
        init_w(s_w_hostile, 901, KILN_UI_ENEMYBAR_KIND_HOSTILE, 75, 100, 12, 400.0f, 300.0f, 0.8f);
        init_w(s_w_friendly, 902, KILN_UI_ENEMYBAR_KIND_FRIENDLY, 90, 90, 5, 100.0f, 120.0f, 1.0f);

        HookInstallLog log;
        log.symbols = s_syms;
        log.features.insert("ui.enemy_bars");
        s_eb_log = &log;

        kiln::gate::GameFunctionsCore core(make_gf_env(&log));
        const KilnGateFunctionsApi* api = core.table();
        s_eb_api = api;
        gf::bind(api);

        auto alpha_fake = gf::ui::computeWidgetAlpha::set_fake(api, [](const void*) -> float { return 0.75f; });

        enemybars_reset_for_tests();
        kiln::uivalues::env() = kiln::uivalues::Env{};
        kiln::uivalues::env().client_side = [] { return true; };
        kiln::uivalues::env().owner_alive = [](KilnOwner) { return true; };
        kiln::uivalues::env().feature_open = [](const char* n) { return n && std::strcmp(n, "ui.enemy_bars") == 0; };
        kiln::uivalues::env().symbol = [](const char* n, uintptr_t* out) {
            auto it = s_syms.find(n);
            if (it == s_syms.end()) return false;
            *out = it->second;
            return true;
        };
        kiln::uivalues::env().constant = [](const char* n, int64_t* out) {
            auto it = s_csts.find(n);
            if (it == s_csts.end()) return false;
            *out = it->second;
            return true;
        };
        kiln::uivalues::env().read = [](void* dst, uintptr_t src, size_t n) {
            if (!src) return false;
            std::memcpy(dst, reinterpret_cast<const void*>(src), n);
            return true;
        };
        kiln::uivalues::env().call_enemy_bar_alpha = [](uintptr_t, uintptr_t entry, float* out) {
            const auto r = gf::ui::computeWidgetAlpha::call(s_eb_api, 0, reinterpret_cast<const void*>(entry));
            if (!r) return false;
            *out = r.value;
            return true;
        };
        // Explicitly null out legacy hook_raw / hook_mid so any fallback fails!
        kiln::uivalues::env().hook_raw = nullptr;
        kiln::uivalues::env().hook_mid = nullptr;

        const auto* eb_tbl = enemybars_table();
        KilnUiEnemyBarsStatus st{};
        st.size = sizeof st;
        CHECK(eb_tbl->prepare(&st) == KILN_OK && st.ready == 1,
              "enemybars prepares 100%% through GameFunctionsCore with null legacy hooks (why=%s)", st.reason);
        CHECK(fn_subs(api, gf::ui::gameUiFrame::kStableId) == 2 &&
                  fn_subs(api, gf::ui::doCachedHealthWidgets::kStableId) == 2 &&
                  tap_subs(api, gf::ui::doCachedHealthWidgets::kStableId,
                           gf::ui::doCachedHealthWidgets::tap_enemyBarGate::kTapIndex) == 1,
              "enemybars installs 2+2+1 subscriptions via GameFunctionsCore");

        CHECK(eb_tbl->set_hidden(501, 1) == KILN_OK, "enemybars global hidden set");

        s_hostile_hide = 0;
        s_friendly_hide = 0;
        s_nested_frame_done = false;
        s_hostile_suppressed = false;
        s_friendly_suppressed = false;

        log.original_handler = [](KilnCallFrame* f) -> KilnResult {
            // Distinguish GameUiFrame (gpr[0] == sys10) vs DoCachedHealthWidgets (gpr[0] == 0x1234).
            if (f->gpr[0] == reinterpret_cast<uintptr_t>(s_ui_sys + 0x10)) {
                if (!s_nested_frame_done) {
                    s_nested_frame_done = true;
                    // Re-entrant nested GameUiFrame must not clear outer sys10!
                    const auto* fr = s_eb_log->entry_for(0x140d01000ull);
                    KilnCallFrame inner{};
                    inner.gpr[0] = f->gpr[0];
                    fr->trampoline(&inner, fr->user);
                }
                const auto* w = s_eb_log->entry_for(0x140d02000ull);
                if (w && w->trampoline) {
                    KilnCallFrame wf{};
                    wf.gpr[0] = 0x1234ull;
                    w->trampoline(&wf, w->user);
                }
            } else if (f->gpr[0] == 0x1234ull) {
                const auto* gate = s_eb_log->tap_for(0x140d02300ull);
                if (gate && gate->trampoline) {
                    KilnRegisters rh{};
                    rh.rbx = reinterpret_cast<uintptr_t>(s_w_hostile) + 0x200;
                    rh.rax = reinterpret_cast<uintptr_t>(&s_hostile_hide);
                    gate->trampoline(&rh, gate->user);
                    s_hostile_suppressed = (*reinterpret_cast<const uint8_t*>(rh.rax) != 0);

                    KilnRegisters rf{};
                    rf.rbx = reinterpret_cast<uintptr_t>(s_w_friendly) + 0x200;
                    rf.rax = reinterpret_cast<uintptr_t>(&s_friendly_hide);
                    gate->trampoline(&rf, gate->user);
                    s_friendly_suppressed = (*reinterpret_cast<const uint8_t*>(rf.rax) != 0);
                }
            }
            return KILN_OK;
        };

        const auto* fr = log.entry_for(kEbFrame);
        CHECK(fr && fr->trampoline, "enemybars GameUiFrame trampoline installed");
        if (fr && fr->trampoline) {
            KilnCallFrame frame{};
            frame.gpr[0] = sys10;
            fr->trampoline(&frame, fr->user);
        }

        CHECK(s_hostile_hide == 0 && s_friendly_hide == 0, "enemybars GF never mutates saved game settings");
        CHECK(s_hostile_suppressed && !s_friendly_suppressed,
              "enemybars GF enemyBarGate suppresses hostile and preserves friendly");
        KilnUiEnemyBarSnapshot snaps[4]{};
        uint32_t snap_count = 0;
        uint64_t frame_num = 0;
        CHECK(eb_tbl->copy_live(snaps, 4, &snap_count, &frame_num) == KILN_OK && snap_count == 1 &&
                  snaps[0].entity == 901 && (snaps[0].snapshot_flags & KILN_UI_ENEMYBAR_SNAP_HIDDEN_BY_MOD) != 0 &&
                  std::fabs(snaps[0].screen_x - (20.0f + 400.0f * 1.5f)) < 1e-2f &&
                  std::fabs(snaps[0].alpha - (0.75f * 0.8f)) < 1e-3f &&
                  std::fabs(snaps[0].scale - 1.25f) < 1e-3f,
              "enemybars GF records live snapshot with screen pos, ComputeWidgetAlpha fake, and HUD scale");

        // Unwind safety: if DoCachedHealthWidgets throws mid-pass, AfterGuard cleans up TLS state without committing partial staged bars.
        {
            const uint64_t prev_frame_num = frame_num;
            static bool s_eb_throw = true;
            s_eb_throw = true;
            auto prev_orig = log.original_handler;
            log.original_handler = [](KilnCallFrame* f) -> KilnResult {
                if (f->gpr[0] == 0x1234ull && s_eb_throw) {
                    s_eb_throw = false;
                    throw TestOriginalThrow{};
                }
                return KILN_OK;
            };
            bool caught_eb = false;
            try {
                const auto* w = log.entry_for(kEbWidgets);
                KilnCallFrame wf{};
                wf.gpr[0] = 0x1234ull;
                w->trampoline(&wf, w->user);
            } catch (const TestOriginalThrow&) {
                caught_eb = true;
            }
            log.original_handler = prev_orig;
            uint32_t post_cnt = 99;
            uint64_t post_frame = 0;
            CHECK(caught_eb && eb_tbl->copy_live(snaps, 4, &post_cnt, &post_frame) == KILN_OK &&
                      post_cnt == 1 && post_frame == prev_frame_num,
                  "enemybars GF unwind skips partial commit and keeps previous committed frame");
            // Subsequent normal frame still works cleanly (TLS depth/in_widgets were reset).
            if (fr && fr->trampoline) {
                KilnCallFrame frame{};
                frame.gpr[0] = sys10;
                fr->trampoline(&frame, fr->user);
            }
            CHECK(eb_tbl->copy_live(snaps, 4, &post_cnt, &post_frame) == KILN_OK &&
                      post_cnt == 1 && post_frame == prev_frame_num + 1,
                  "enemybars GF recovers cleanly on the next frame after an unwind");
        }

        // Partial-install failure rollback: fail on ui/EnemyBarGate -> all 4 earlier entry subs rolled back!
        enemybars_reset_for_tests();
        HookInstallLog fail_log;
        fail_log.symbols = s_syms;
        fail_log.features.insert("ui.enemy_bars");
        fail_log.fail_target = kEbGate;
        kiln::gate::GameFunctionsCore fail_core(make_gf_env(&fail_log));
        gf::bind(fail_core.table());
        KilnUiEnemyBarsStatus fst{};
        fst.size = sizeof fst;
        CHECK(eb_tbl->prepare(&fst) == KILN_ERR_UNAVAILABLE && fst.ready == 0,
              "enemybars fails closed when EnemyBarGate tap install fails");
        CHECK(fn_subs(fail_core.table(), gf::ui::gameUiFrame::kStableId) == 0 &&
                  fn_subs(fail_core.table(), gf::ui::doCachedHealthWidgets::kStableId) == 0 &&
                  tap_subs(fail_core.table(), gf::ui::doCachedHealthWidgets::kStableId,
                           gf::ui::doCachedHealthWidgets::tap_enemyBarGate::kTapIndex) == 0,
              "enemybars rolls back all subscriptions on partial install failure");

        enemybars_reset_for_tests();
        alpha_fake.reset();
        gf::bind(nullptr);
    }

    // ---- 4b. DamageNumbers all 12 sites through real GameFunctionsCore (zero legacy hook_raw/hook_mid) ----
    {
        static std::map<std::string, uintptr_t> s_syms;
        static std::map<std::string, int64_t> s_csts;
        static std::map<std::string, std::pair<uint64_t, uint32_t>> s_flds;
        alignas(16) static uint8_t s_ui_sys[0x120]{};
        static HookInstallLog* s_dn_log = nullptr;
        static int s_draw_value_orig_calls = 0;
        static int s_draw_labels_orig_calls = 0;
        static int64_t s_last_labels_ts[5]{};
        static bool s_last_labels_had_ptr = false;
        alignas(16) static uint8_t s_lbl_stack[0x400]{};
        static std::string s_drawn_lbl_text;
        static uint32_t s_drawn_lbl_color = 0;

        constexpr uintptr_t kDnFrame = 0x140e01000ull;
        constexpr uintptr_t kDnDoAll = 0x140e02000ull;
        constexpr uintptr_t kDnDrawVal = 0x140e03000ull;
        constexpr uintptr_t kDnAfterAnim = 0x140e04100ull;
        constexpr uintptr_t kDnValFmt = 0x140e03100ull;
        constexpr uintptr_t kDnValLine = 0x140e03200ull;
        constexpr uintptr_t kDnImmText = 0x140e04200ull;
        constexpr uintptr_t kDnImmDraw = 0x140e04300ull;
        constexpr uintptr_t kDnDrawLbls = 0x140e05000ull;
        constexpr uintptr_t kDnBeforeStamps = 0x140e04050ull;
        constexpr uintptr_t kDnLblText = 0x140e05100ull;
        constexpr uintptr_t kDnLblDraw = 0x140e05200ull;

        s_syms = {
            {"ui/GameUiFrame", kDnFrame},
            {"ui/DoAllDamagePoints", kDnDoAll},
            {"ui/DrawDamageNumberValue", kDnDrawVal},
            {"ui/DmgNumberAfterAnim", kDnAfterAnim},
            {"ui/DmgValAfterFormat", kDnValFmt},
            {"ui/DmgValAfterTextLine", kDnValLine},
            {"ui/DmgImmuneTextCall", kDnImmText},
            {"ui/DmgImmuneDrawCall", kDnImmDraw},
            {"ui/DrawDamageLabels", kDnDrawLbls},
            {"ui/DmgBeforeLabelStamps", kDnBeforeStamps},
            {"ui/DmgLabelTextCall", kDnLblText},
            {"ui/DmgLabelDrawCall", kDnLblDraw},
        };
        s_csts = {
            {"ui/dmg.setting_show", 0x2b8},
            {"ui/dmg.setting_labels", 0x2bc},
            {"ui/dmg.entry_id", 0xf8},
            {"ui/dmg.parent_pos", 0x38},
            {"ui/dmg.anim_state", 0xb0},
            {"ui/dmg.spread_x", 0x28},
            {"ui/dmg.anim_x", 0xc8},
            {"ui/dmg.anim_y", 0xcc},
            {"ui/dmg.anim_immune", 0xd0},
            {"ui/dmg.anim_scale", 0x04},
            {"ui/dmg.anim_alpha", 0x0c},
            {"ui/dmg.anim_alpha_imm_rbp", 0xc0},
            {"ui/dmg.draw_params", 0x90},
            {"ui/dmgval.text_buf", 0x90},
            {"ui/dmgval.text_obj", 0x80},
            {"ui/dmg.imm_view", 0x70},
            {"ui/dmg.imm_text_obj", 0xe0},
            {"ui/dmg.target_labels", 0x228},
            {"ui/dmg.inst_healthbar", 0x54},
            {"ui/dmg.inst_labels_slot1", 0x08},
            {"ui/dmg.lbl_text_obj", 0x10},
            {"ui/dmg.lbl_view", 0x70},
            {"ui/dmg.lbl_fnv", 0x80},
            {"ui/dmg.imm_p1_ns", 150000000LL},
            {"ui/dmg.imm_p2_ns", 350000000LL},
            {"ui/dmg.norm_p1_ns", 300000000LL},
            {"ui/dmg.norm_p2_ns", 550000000LL},
            {"ui/dmg.norm_p3_ns", 250000000LL},
            {"ui/footer.text", 0x10},
            {"ui/footer.text_color", 0xc0},
            {"ui/footer.text_color2", 0xc8},
            {"ui/footer.text_flags", 0xa0},
            {"ui/footer.text_flags2", 0xa2},
            {"ui/footer.text_bits", 0xe4},
            {"chatui/textobj.color_bit", 1},
            {"chatui/textobj.color_flag", 0x40},
            {"ui/sys.frame_arg", 0x10},
            {"ui/sys.viewport", 0x40},
            {"ui/sys.px_per_unit", 0x50},
            {"ui/sys.canvas_w", 0x54},
            {"ui/sys.canvas_h", 0x58},
        };
        s_flds = {
            {"keen::ecs::BaseHitEvent.position", {108, 12}},
            {"keen::ecs::BaseHitEvent.rootSourceId", {144, 4}},
            {"keen::ecs::BaseHitEvent.targetId", {148, 4}},
            {"keen::ecs::BaseHitEvent.flags", {152, 4}},
            {"keen::ecs::HitEvent.rootTargetId", {160, 4}},
            {"keen::ecs::HitEvent.sourceId", {164, 4}},
            {"keen::ecs::HitEvent.healthChange", {188, 4}},
            {"keen::ecs::HitEvent.impactId", {212, 4}},
            {"keen::ecs::HitEvent.weaponCategory", {216, 4}},
            {"keen::ecs::HitEvent.damageTypes", {220, 2}},
            {"keen::ecs::HitEvent.attackCategory", {223, 1}},
            {"keen::ecs::HitEvent.hitReaction", {224, 2}},
        };

        std::memset(s_ui_sys, 0, sizeof s_ui_sys);
        const uintptr_t sys10 = reinterpret_cast<uintptr_t>(s_ui_sys + 0x10);
        const int64_t now_ns = 2000000000LL;
        std::memcpy(s_ui_sys + 0x18, &now_ns, 8);
        const float vp[4] = {20.0f, 10.0f, 1920.0f, 1080.0f};
        std::memcpy(s_ui_sys + 0x40, vp, sizeof vp);
        const float ppu = 1.5f, cw = 1280.0f, ch = 720.0f;
        std::memcpy(s_ui_sys + 0x50, &ppu, 4);
        std::memcpy(s_ui_sys + 0x54, &cw, 4);
        std::memcpy(s_ui_sys + 0x58, &ch, 4);

        HookInstallLog log;
        log.symbols = s_syms;
        log.features.insert("ui.damage_numbers");
        s_dn_log = &log;

        kiln::gate::GameFunctionsCore core(make_gf_env(&log));
        const KilnGateFunctionsApi* api = core.table();
        gf::bind(api);

        damagenumbers_reset_for_tests();
        kiln::uivalues::env() = kiln::uivalues::Env{};
        kiln::uivalues::env().client_side = [] { return true; };
        kiln::uivalues::env().layout_supported = [] { return true; };
        kiln::uivalues::env().owner_alive = [](KilnOwner) { return true; };
        kiln::uivalues::env().feature_open = [](const char* n) {
            return n && std::strcmp(n, "ui.damage_numbers") == 0;
        };
        kiln::uivalues::env().symbol = [](const char* n, uintptr_t* out) {
            auto it = s_syms.find(n);
            if (it == s_syms.end()) return false;
            *out = it->second;
            return true;
        };
        kiln::uivalues::env().constant = [](const char* n, int64_t* out) {
            auto it = s_csts.find(n);
            if (it == s_csts.end()) return false;
            *out = it->second;
            return true;
        };
        kiln::uivalues::env().type_field = [](const char* t, const char* f, uint64_t* off, uint32_t* sz) {
            auto it = s_flds.find(std::string(t) + "." + f);
            if (it == s_flds.end()) return false;
            *off = it->second.first;
            *sz = it->second.second;
            return true;
        };
        kiln::uivalues::env().read = [](void* dst, uintptr_t src, size_t n) {
            if (!src) return false;
            std::memcpy(dst, reinterpret_cast<const void*>(src), n);
            return true;
        };
        kiln::uivalues::env().write = [](uintptr_t dst, const void* src, size_t n) {
            if (!dst) return false;
            std::memcpy(reinterpret_cast<void*>(dst), src, n);
            return true;
        };
        kiln::uivalues::env().call_damage_handler = [](KilnUiDamageNumberFn fn, const KilnUiDamageNumberEvent* ev,
                                                       KilnUiDamageNumberEdit* edit, void* user) {
            fn(ev, edit, user);
            return true;
        };
        // Explicitly null out legacy hook_raw / hook_mid so any fallback fails!
        kiln::uivalues::env().hook_raw = nullptr;
        kiln::uivalues::env().hook_mid = nullptr;

        const auto* dn_tbl = damagenumbers_table();
        KilnUiDamageNumbersStatus st{};
        st.size = sizeof st;
        CHECK(dn_tbl->prepare(&st) == KILN_OK && st.ready == 1,
              "damagenumbers prepares all 12 sites through GameFunctionsCore with null legacy hooks (why=%s)",
              st.reason);
        CHECK(fn_subs(api, gf::ui::gameUiFrame::kStableId) == 2 &&
                  fn_subs(api, gf::ui::doAllDamagePoints::kStableId) == 2 &&
                  fn_subs(api, gf::ui::drawDamageNumberValue::kStableId) == 1 &&
                  fn_subs(api, gf::ui::drawDamageLabels::kStableId) == 2 &&
                  tap_subs(api, gf::ui::drawDamageNumberValue::kStableId,
                           gf::ui::drawDamageNumberValue::tap_afterFormat::kTapIndex) == 1 &&
                  tap_subs(api, gf::ui::drawDamageNumberValue::kStableId,
                           gf::ui::drawDamageNumberValue::tap_afterTextLine::kTapIndex) == 1 &&
                  tap_subs(api, gf::ui::drawDamageNumber::kStableId,
                           gf::ui::drawDamageNumber::tap_immuneTextCall::kTapIndex) == 1 &&
                  tap_subs(api, gf::ui::drawDamageNumber::kStableId,
                           gf::ui::drawDamageNumber::tap_immuneDrawCall::kTapIndex) == 1 &&
                  tap_subs(api, gf::ui::drawDamageNumber::kStableId,
                           gf::ui::drawDamageNumber::tap_beforeLabelStamps::kTapIndex) == 1 &&
                  tap_subs(api, gf::ui::drawDamageNumber::kStableId,
                           gf::ui::drawDamageNumber::tap_afterAnim::kTapIndex) == 1 &&
                  tap_subs(api, gf::ui::drawDamageLabels::kStableId,
                           gf::ui::drawDamageLabels::tap_textCall::kTapIndex) == 1 &&
                  tap_subs(api, gf::ui::drawDamageLabels::kStableId,
                           gf::ui::drawDamageLabels::tap_drawCall::kTapIndex) == 1,
              "damagenumbers has all 15 subscriptions active across all 12 GameFunctionsCore sites");

        // Subscribe a handler: hide the number itself, customize inline label slot 0 ("CRIT!" + color).
        KilnHandle sub_h = 0;
        CHECK(dn_tbl->subscribe(
                  601, 0,
                  [](const KilnUiDamageNumberEvent*, KilnUiDamageNumberEdit* edit, void*) {
                      edit->edit_flags |= KILN_UI_DMG_EDIT_HIDE;
                      edit->label_text_mask = 1u;
                      std::memcpy(edit->label_text[0], "CRIT!", 5);
                      edit->label_text_len[0] = 5;
                      edit->label_color_mask = 1u;
                      edit->label_rgba[0] = 0x112233FFu;
                  },
                  nullptr, &sub_h) == KILN_OK,
              "damagenumbers mod handler subscribes");

        alignas(16) static uint8_t s_hit[0x120]{};
        alignas(16) static uint8_t s_inst[0x80]{};
        alignas(16) static uint8_t s_stack[0x400]{};
        alignas(16) static uint8_t s_target_ui[0x280]{};
        static uint64_t s_after_anim_rax = 0;
        static int s_phase = 0;  // 0 = hide-value + custom inline label, 1 = full hide dirty-bit check

        std::memset(s_hit, 0, sizeof s_hit);
        const int64_t show_at = 1500000000LL;
        std::memcpy(s_hit, &show_at, 8);
        const uint64_t inst_id = 777;
        std::memcpy(s_hit + 0xf8, &inst_id, 8);
        const int32_t hc = -142;
        std::memcpy(s_hit + 188, &hc, 4);
        const uint32_t tgt = 42;
        std::memcpy(s_hit + 148, &tgt, 4);

        std::memset(s_inst, 0, sizeof s_inst);
        const int64_t lbl_ts0 = 2000000000LL;
        std::memcpy(s_inst, &lbl_ts0, 8);
        s_inst[0x54] = 0;  // no healthbar -> inline labels

        std::memset(s_stack, 0, sizeof s_stack);
        uint8_t* rsp = s_stack + 0x80;
        uint8_t* rbp = rsp + 0x100;
        const float ppos[2] = {400.0f, 300.0f};
        std::memcpy(rsp + 0x38, ppos, sizeof ppos);
        const float one = 1.0f;
        std::memcpy(rbp - 0x50 + 0x04, &one, 4);
        std::memcpy(rbp - 0x50 + 0x0c, &one, 4);
        const uint32_t amt = 142;
        std::memcpy(rbp - 0x70, &amt, 4);

        s_draw_value_orig_calls = 0;
        s_draw_labels_orig_calls = 0;
        s_drawn_lbl_text.clear();
        s_drawn_lbl_color = 0;
        s_phase = 0;

        log.original_handler = [](KilnCallFrame* f) -> KilnResult {
            if (f->gpr[0] == reinterpret_cast<uintptr_t>(s_ui_sys + 0x10)) {
                const auto* da = s_dn_log->entry_for(0x140e02000ull);
                KilnCallFrame daf{};
                daf.gpr[0] = 0x2222ull;
                da->trampoline(&daf, da->user);
            } else if (f->gpr[0] == 0x2222ull) {
                uint8_t* rsp_p = s_stack + 0x80;
                uint8_t* rbp_p = rsp_p + 0x100;
                // beforeLabelStamps
                const auto* bs = s_dn_log->tap_for(0x140e04050ull);
                KilnRegisters rbs{};
                rbs.r15 = reinterpret_cast<uintptr_t>(s_target_ui);
                rbs.rbp = reinterpret_cast<uintptr_t>(rbp_p);
                bs->trampoline(&rbs, bs->user);
                // afterAnim
                const auto* aa = s_dn_log->tap_for(0x140e04100ull);
                KilnRegisters raa{};
                raa.rax = 0xCAFEBABE00000001ull;
                raa.r14 = reinterpret_cast<uintptr_t>(s_hit);
                raa.rbp = reinterpret_cast<uintptr_t>(rbp_p);
                raa.rsp = reinterpret_cast<uintptr_t>(rsp_p);
                raa.rbx = reinterpret_cast<uintptr_t>(s_inst);
                raa.r15 = reinterpret_cast<uintptr_t>(s_target_ui);
                aa->trampoline(&raa, aa->user);
                s_after_anim_rax = raa.rax;
                if (s_phase == 0 && (raa.rax & 0xFFu) != 0) {
                    // DrawDamageNumberValue (should be cancelled because hide_value_only!)
                    const auto* dv = s_dn_log->entry_for(0x140e03000ull);
                    KilnCallFrame dvf{};
                    dvf.gpr[0] = 0x3333ull;
                    dvf.gpr[1] = 0x4444ull;
                    dv->trampoline(&dvf, dv->user);
                    // DrawDamageLabels (should run and apply textCall + drawCall!)
                    const auto* dl = s_dn_log->entry_for(0x140e05000ull);
                    KilnCallFrame dlf{};
                    dlf.gpr[0] = reinterpret_cast<uintptr_t>(s_inst);
                    dlf.gpr[1] = 0x0202u;
                    dl->trampoline(&dlf, dl->user);
                }
            } else if (f->gpr[0] == 0x3333ull) {
                ++s_draw_value_orig_calls;
            } else {
                ++s_draw_labels_orig_calls;
                s_last_labels_had_ptr = (f->gpr[0] != 0);
                if (f->gpr[0]) std::memcpy(s_last_labels_ts, reinterpret_cast<const void*>(f->gpr[0]), sizeof s_last_labels_ts);
                if (s_last_labels_ts[0] != 0) {
                    std::memset(s_lbl_stack, 0, sizeof s_lbl_stack);
                    uint8_t* lrsp = s_lbl_stack + 0x80;
                    uint8_t* lrbp = lrsp + 0x100;
                    const char* orig_lbl = "Crit!";
                    struct {
                        const char* p;
                        uint64_t n;
                    } pl{orig_lbl, 5};
                    std::memcpy(lrsp + 0x70, &pl, sizeof pl);
                    KilnRegisters rlt{};
                    rlt.rsi = 0;
                    rlt.rsp = reinterpret_cast<uintptr_t>(lrsp);
                    rlt.rbp = reinterpret_cast<uintptr_t>(lrbp);
                    s_dn_log->tap_for(0x140e05100ull)->trampoline(&rlt, s_dn_log->tap_for(0x140e05100ull)->user);
                    std::memcpy(&pl, lrsp + 0x70, sizeof pl);
                    if (pl.p && pl.n) s_drawn_lbl_text.assign(pl.p, pl.n);
                    s_dn_log->tap_for(0x140e05200ull)->trampoline(&rlt, s_dn_log->tap_for(0x140e05200ull)->user);
                    // obj = lrbp + 0x10, color = obj + (0xc0 - 0x10) = lrbp + 0xc0
                    std::memcpy(&s_drawn_lbl_color, lrbp + 0xc0, 4);
                }
            }
            return KILN_OK;
        };

        const auto* fr = log.entry_for(kDnFrame);
        CHECK(fr && fr->trampoline, "damagenumbers GameUiFrame trampoline installed");
        KilnCallFrame frame{};
        frame.gpr[0] = sys10;
        if (fr && fr->trampoline) fr->trampoline(&frame, fr->user);

        CHECK((s_after_anim_rax & 0xFFu) == 1u, "afterAnim preserves al=1 when hiding value only with visible inline label");
        CHECK(s_draw_value_orig_calls == 0, "drawDamageNumberValue before+cancel skips original when hide_value_only");
        CHECK(s_draw_labels_orig_calls == 1 && s_drawn_lbl_text == "CRIT!" && s_drawn_lbl_color != 0,
              "drawDamageLabels + textCall + drawCall apply custom label text and colour through GF");

        // Global LabelsHidden rewrites ev.timestamps to all-zero 5-slot array!
        CHECK(dn_tbl->set_labels_hidden(601, 1) == KILN_OK, "damagenumbers global labels_hidden set");
        s_draw_labels_orig_calls = 0;
        std::memset(s_last_labels_ts, 0x55, sizeof s_last_labels_ts);
        {
            const auto* dl = log.entry_for(kDnDrawLbls);
            CHECK(dl && dl->trampoline, "damagenumbers DrawDamageLabels trampoline installed");
            KilnCallFrame dlf{};
            dlf.gpr[0] = reinterpret_cast<uintptr_t>(s_inst);
            dlf.gpr[1] = 0x0202u;
            if (dl && dl->trampoline) dl->trampoline(&dlf, dl->user);
        }
        CHECK(s_draw_labels_orig_calls == 1 && s_last_labels_had_ptr && s_last_labels_ts[0] == 0 &&
                  s_last_labels_ts[1] == 0 && s_last_labels_ts[2] == 0 && s_last_labels_ts[3] == 0 &&
                  s_last_labels_ts[4] == 0,
              "drawDamageLabels before rewrites ev.timestamps to static zero_ts when LabelsHidden is active");

        // Full hide via afterAnim zeroes ONLY al (dirty-bit writeback preserves upper 56 bits of rax).
        s_phase = 1;
        s_after_anim_rax = 0;
        if (fr && fr->trampoline) fr->trampoline(&frame, fr->user);
        CHECK((s_after_anim_rax & 0xFFu) == 0u && (s_after_anim_rax >> 8) == 0xCAFEBABE000000ull,
              "afterAnim zeroes al while preserving upper 56 bits of rax (got 0x%llx)",
              static_cast<unsigned long long>(s_after_anim_rax));

        // Unwind safety for DoAllDamagePoints: throwing mid-frame cleans TLS without committing an empty partial frame.
        {
            KilnUiDamageNumberSnapshot pre_snaps[4]{};
            uint32_t pre_cnt = 0;
            uint64_t pre_frame = 0;
            CHECK(dn_tbl->copy_live(pre_snaps, 4, &pre_cnt, &pre_frame) == KILN_OK && pre_cnt == 1,
                  "damagenumbers has committed snapshot before unwind test");
            auto prev_orig = log.original_handler;
            log.original_handler = [](KilnCallFrame* f) -> KilnResult {
                if (f->gpr[0] == 0x2222ull) throw TestOriginalThrow{};
                return KILN_OK;
            };
            bool caught_da = false;
            try {
                const auto* da = log.entry_for(kDnDoAll);
                KilnCallFrame daf{};
                daf.gpr[0] = 0x2222ull;
                da->trampoline(&daf, da->user);
            } catch (const TestOriginalThrow&) {
                caught_da = true;
            }
            log.original_handler = prev_orig;
            uint32_t post_cnt = 99;
            uint64_t post_frame = 0;
            CHECK(caught_da && dn_tbl->copy_live(pre_snaps, 4, &post_cnt, &post_frame) == KILN_OK &&
                      post_cnt == 1 && post_frame == pre_frame,
                  "damagenumbers DoAllDamagePoints unwind skips partial commit and cleans TLS");
        }

        // Nested DrawDamageLabels isolation & unwind safety: inner null-timestamp early-return must NOT inherit outer
        // label overrides, and inner unwind must restore outer label overrides cleanly.
        {
            CHECK(dn_tbl->set_labels_hidden(601, 0) == KILN_OK, "damagenumbers clear global labels_hidden");
            static int s_nested_dl_stage = 0;
            static bool s_inner_saw_override = false;
            static bool s_outer_after_inner_saw_override = false;
            s_nested_dl_stage = 0;
            s_inner_saw_override = false;
            s_outer_after_inner_saw_override = false;
            auto prev_orig = log.original_handler;
            log.original_handler = [](KilnCallFrame* f) -> KilnResult {
                const auto* dl = s_dn_log->entry_for(0x140e05000ull);
                const auto* lt = s_dn_log->tap_for(0x140e05100ull);
                if (s_nested_dl_stage == 0) {
                    s_nested_dl_stage = 1;
                    // 1) Nested call with nullptr timestamps: early return must still push/clear t_lbl_call!
                    KilnCallFrame inner1{};
                    inner1.gpr[0] = 0;
                    inner1.gpr[1] = 0x0202u;
                    dl->trampoline(&inner1, dl->user);
                    // 2) Nested call that throws: AfterGuard must restore outer t_lbl_call!
                    s_nested_dl_stage = 2;
                    try {
                        KilnCallFrame inner2{};
                        inner2.gpr[0] = reinterpret_cast<uintptr_t>(s_inst);
                        inner2.gpr[1] = 0x0202u;
                        dl->trampoline(&inner2, dl->user);
                    } catch (const TestOriginalThrow&) {
                    }
                    // 3) Outer call still sees its own "CRIT!" override!
                    std::memset(s_lbl_stack, 0, sizeof s_lbl_stack);
                    uint8_t* lrsp = s_lbl_stack + 0x80;
                    uint8_t* lrbp = lrsp + 0x100;
                    const char* orig_lbl = "Crit!";
                    struct {
                        const char* p;
                        uint64_t n;
                    } pl{orig_lbl, 5};
                    std::memcpy(lrsp + 0x70, &pl, sizeof pl);
                    KilnRegisters rlt{};
                    rlt.rsi = 0;
                    rlt.rsp = reinterpret_cast<uintptr_t>(lrsp);
                    rlt.rbp = reinterpret_cast<uintptr_t>(lrbp);
                    lt->trampoline(&rlt, lt->user);
                    std::memcpy(&pl, lrsp + 0x70, sizeof pl);
                    s_outer_after_inner_saw_override =
                        pl.p && pl.n == 5 && std::memcmp(pl.p, "CRIT!", 5) == 0;
                } else if (s_nested_dl_stage == 1) {
                    // Inner null-timestamps call: firing textCall must NOT see outer's "CRIT!" override.
                    std::memset(s_lbl_stack, 0, sizeof s_lbl_stack);
                    uint8_t* lrsp = s_lbl_stack + 0x80;
                    uint8_t* lrbp = lrsp + 0x100;
                    const char* orig_lbl = "Crit!";
                    struct {
                        const char* p;
                        uint64_t n;
                    } pl{orig_lbl, 5};
                    std::memcpy(lrsp + 0x70, &pl, sizeof pl);
                    KilnRegisters rlt{};
                    rlt.rsi = 0;
                    rlt.rsp = reinterpret_cast<uintptr_t>(lrsp);
                    rlt.rbp = reinterpret_cast<uintptr_t>(lrbp);
                    lt->trampoline(&rlt, lt->user);
                    std::memcpy(&pl, lrsp + 0x70, sizeof pl);
                    s_inner_saw_override = pl.p && pl.n == 5 && std::memcmp(pl.p, "CRIT!", 5) == 0;
                } else if (s_nested_dl_stage == 2) {
                    throw TestOriginalThrow{};
                }
                (void)f;
                return KILN_OK;
            };
            const auto* dl = log.entry_for(kDnDrawLbls);
            KilnCallFrame dlf{};
            dlf.gpr[0] = reinterpret_cast<uintptr_t>(s_inst);
            dlf.gpr[1] = 0x0202u;
            dl->trampoline(&dlf, dl->user);
            log.original_handler = prev_orig;
            // After outer returns, t_lbl_call must be cleared (no leak into a stray textCall).
            std::memset(s_lbl_stack, 0, sizeof s_lbl_stack);
            uint8_t* lrsp = s_lbl_stack + 0x80;
            uint8_t* lrbp = lrsp + 0x100;
            const char* orig_lbl = "Crit!";
            struct {
                const char* p;
                uint64_t n;
            } pl{orig_lbl, 5};
            std::memcpy(lrsp + 0x70, &pl, sizeof pl);
            KilnRegisters rlt{};
            rlt.rsi = 0;
            rlt.rsp = reinterpret_cast<uintptr_t>(lrsp);
            rlt.rbp = reinterpret_cast<uintptr_t>(lrbp);
            log.tap_for(kDnLblText)->trampoline(&rlt, log.tap_for(kDnLblText)->user);
            std::memcpy(&pl, lrsp + 0x70, sizeof pl);
            const bool leaked_after_outer = pl.p && pl.n == 5 && std::memcmp(pl.p, "CRIT!", 5) == 0;
            CHECK(!s_inner_saw_override && s_outer_after_inner_saw_override && !leaked_after_outer,
                  "drawDamageLabels isolates nested early-return/unwind calls and never leaks t_lbl_call");
        }

        // Partial-install failure rollback: fail on 12th/last site (ui/DmgLabelDrawCall) -> all 14 earlier subs rolled back!
        damagenumbers_reset_for_tests();
        HookInstallLog fail_log;
        fail_log.symbols = s_syms;
        fail_log.features.insert("ui.damage_numbers");
        fail_log.fail_target = kDnLblDraw;
        kiln::gate::GameFunctionsCore fail_core(make_gf_env(&fail_log));
        gf::bind(fail_core.table());
        KilnUiDamageNumbersStatus fst{};
        fst.size = sizeof fst;
        CHECK(dn_tbl->prepare(&fst) == KILN_OK && fst.ready == 0,
              "damagenumbers fails closed when 12th site (DmgLabelDrawCall) fails to install");
        CHECK(fn_subs(fail_core.table(), gf::ui::gameUiFrame::kStableId) == 0 &&
                  fn_subs(fail_core.table(), gf::ui::doAllDamagePoints::kStableId) == 0 &&
                  fn_subs(fail_core.table(), gf::ui::drawDamageNumberValue::kStableId) == 0 &&
                  fn_subs(fail_core.table(), gf::ui::drawDamageLabels::kStableId) == 0 &&
                  tap_subs(fail_core.table(), gf::ui::drawDamageNumberValue::kStableId,
                           gf::ui::drawDamageNumberValue::tap_afterFormat::kTapIndex) == 0 &&
                  tap_subs(fail_core.table(), gf::ui::drawDamageNumberValue::kStableId,
                           gf::ui::drawDamageNumberValue::tap_afterTextLine::kTapIndex) == 0 &&
                  tap_subs(fail_core.table(), gf::ui::drawDamageNumber::kStableId,
                           gf::ui::drawDamageNumber::tap_immuneTextCall::kTapIndex) == 0 &&
                  tap_subs(fail_core.table(), gf::ui::drawDamageNumber::kStableId,
                           gf::ui::drawDamageNumber::tap_immuneDrawCall::kTapIndex) == 0 &&
                  tap_subs(fail_core.table(), gf::ui::drawDamageNumber::kStableId,
                           gf::ui::drawDamageNumber::tap_beforeLabelStamps::kTapIndex) == 0 &&
                  tap_subs(fail_core.table(), gf::ui::drawDamageNumber::kStableId,
                           gf::ui::drawDamageNumber::tap_afterAnim::kTapIndex) == 0 &&
                  tap_subs(fail_core.table(), gf::ui::drawDamageLabels::kStableId,
                           gf::ui::drawDamageLabels::tap_textCall::kTapIndex) == 0 &&
                  tap_subs(fail_core.table(), gf::ui::drawDamageLabels::kStableId,
                           gf::ui::drawDamageLabels::tap_drawCall::kTapIndex) == 0,
              "damagenumbers rolls back all 14 earlier subscriptions on partial install failure");

        damagenumbers_reset_for_tests();
        gf::bind(nullptr);
    }
}

void test_tints_lazy_sub_and_noop_skip_gf() {
    using namespace kiln::uivalues;
    auto fn_subs = [](const KilnGateFunctionsApi* api, uint32_t stable_id) -> uint32_t {
        KilnGameFuncInfo info{};
        info.size = sizeof(info);
        return api->info(stable_id, &info) == KILN_OK ? info.subscriber_count : 999u;
    };

    constexpr uintptr_t kSlotApp = 0x140f01000ull;
    static std::map<std::string, uintptr_t> s_syms = {{"ui/SlotAppearance", kSlotApp}};
    static std::map<std::string, int64_t> s_csts = {
        {"ui/view.stride", 0x48}, {"ui/view.inventoryPage", 0x00}, {"ui/view.slotIndex", 0x04},
        {"ui/view.item", 0x08},   {"ui/view.count", 0x0c},         {"ui/view.pide", 0x10},
        {"ui/view.durability", 0x18}, {"ui/view.durabilityMax", 0x1c}, {"ui/view.fuel", 0x20},
        {"ui/view.fuelMax", 0x22}, {"ui/view.level", 0x24},        {"ui/view.rarity", 0x28},
        {"ui/slot.tint", 0x48},   {"ui/slot.appearanceEnd", 0x8c},
    };
    HookInstallLog log;
    log.symbols = s_syms;
    log.features.insert("ui.slots.tint");

    kiln::gate::GameFunctionsCore core(make_gf_env(&log));
    const KilnGateFunctionsApi* api = core.table();
    gf::bind(api);

    reset_for_tests();
    env() = Env{};
    env().client_side = [] { return true; };
    env().layout_supported = [] { return true; };
    env().owner_alive = [](KilnOwner) { return true; };
    env().owner_name = [](KilnOwner o) { return std::string("mod:") + std::to_string(o); };
    env().row_available = [](const char* n) { return n && std::strcmp(n, "ui.slots.tint") == 0; };
    env().symbol = [](const char* n, uintptr_t* out) {
        auto it = s_syms.find(n);
        if (it == s_syms.end()) return false;
        *out = it->second;
        return true;
    };
    env().constant = [](const char* n, int64_t* out) {
        auto it = s_csts.find(n);
        if (it == s_csts.end()) return false;
        *out = it->second;
        return true;
    };
    env().read = [](void* dst, uintptr_t src, size_t n) {
        if (!src) return false;
        std::memcpy(dst, reinterpret_cast<const void*>(src), n);
        return true;
    };
    env().call_tint = [](KilnUiTintFn fn, const KilnUiItemView* v, uint32_t* rgba, void* u, KilnResult* rc) {
        *rc = fn(v, rgba, u);
        return true;
    };
    set_installer(kListTints, &install_tints);

    const auto* T = tints_table();
    KilnUiRegistration r1{};
    r1.size = sizeof r1;
    auto noop_fn = [](const KilnUiItemView*, uint32_t*, void*) -> KilnResult { return KILN_OK; };
    CHECK(T->subscribe(701, 0, +noop_fn, nullptr, &r1) == KILN_OK && r1.ok, "tints GF: first rule subscribes");
    CHECK(fn_subs(api, gf::ui::slotAppearance::kStableId) == 1,
          "tints GF: slotAppearance has 1 active subscription while provider is registered");

    uint8_t view[0x48]{};
    const uint32_t item_id = 0xAA;
    std::memcpy(view + 0x08, &item_id, 4);
    uint8_t descriptor[0x90]{};
    const uintptr_t view_addr = reinterpret_cast<uintptr_t>(view);
    std::memcpy(descriptor, &view_addr, sizeof view_addr);
    const uint32_t orig_abgr = 0xff112233u;
    std::memcpy(descriptor + 0x48, &orig_abgr, 4);

    const auto* entry = log.entry_for(kSlotApp);
    CHECK(entry != nullptr && entry->trampoline != nullptr, "tints GF: entry hook installed");
    KilnCallFrame frame{};
    frame.gpr[1] = reinterpret_cast<uintptr_t>(descriptor);
    if (entry && entry->trampoline) entry->trampoline(&frame, entry->user);
    CHECK(frame.gpr[1] == reinterpret_cast<uintptr_t>(descriptor),
          "tints GF: unchanged rgba keeps original descriptor without swapping ev.descriptor");

    // Removing the last provider lazily unsubscribes ui.slotAppearance.
    CHECK(T->unsubscribe(r1.handle) == KILN_OK, "tints GF: unsubscribe succeeds");
    CHECK(fn_subs(api, gf::ui::slotAppearance::kStableId) == 0,
          "tints GF: removing last provider lazily unsubscribes ui.slotAppearance");

    // Re-subscribing a tint rule re-activates ui.slotAppearance and applies tint edits.
    KilnUiRegistration r2{};
    r2.size = sizeof r2;
    auto edit_fn = [](const KilnUiItemView*, uint32_t* rgba, void*) -> KilnResult {
        *rgba = 0x12345678u;
        return KILN_OK;
    };
    CHECK(T->subscribe(702, 0, +edit_fn, nullptr, &r2) == KILN_OK && r2.ok, "tints GF: re-subscribe succeeds");
    CHECK(fn_subs(api, gf::ui::slotAppearance::kStableId) == 1,
          "tints GF: re-subscribing re-activates ui.slotAppearance");
    frame = KilnCallFrame{};
    frame.gpr[1] = reinterpret_cast<uintptr_t>(descriptor);
    if (entry && entry->trampoline) entry->trampoline(&frame, entry->user);
    uint32_t seen_abgr = 0;
    if (frame.gpr[1]) std::memcpy(&seen_abgr, reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(frame.gpr[1])) + 0x48, 4);
    CHECK(frame.gpr[1] != reinterpret_cast<uintptr_t>(descriptor) && seen_abgr == 0x78563412u,
          "tints GF: re-subscribed rule swaps descriptor copy with edited ABGR");

    // Retiring the last tint provider's owner also lazily unsubscribes ui.slotAppearance.
    owner_retired(702);
    CHECK(fn_subs(api, gf::ui::slotAppearance::kStableId) == 0,
          "tints GF: retiring the last tint owner lazily unsubscribes ui.slotAppearance");

    // Five consecutive faults removing the last tint provider also lazily unsubscribes ui.slotAppearance.
    KilnUiRegistration r3{};
    r3.size = sizeof r3;
    auto fault_fn = [](const KilnUiItemView*, uint32_t*, void*) -> KilnResult { return KILN_ERR_INTERNAL; };
    CHECK(T->subscribe(703, 0, +fault_fn, nullptr, &r3) == KILN_OK && r3.ok &&
              fn_subs(api, gf::ui::slotAppearance::kStableId) == 1,
          "tints GF: faulting rule re-subscribes ui.slotAppearance");
    for (uint32_t i = 0; i < kFaultLimit; ++i) {
        frame = KilnCallFrame{};
        frame.gpr[1] = reinterpret_cast<uintptr_t>(descriptor);
        if (entry && entry->trampoline) entry->trampoline(&frame, entry->user);
    }
    CHECK(fn_subs(api, gf::ui::slotAppearance::kStableId) == 0,
          "tints GF: fault-removing the last tint provider lazily unsubscribes ui.slotAppearance");

    // Unsubscribing a tint handle through the generic ui.values table (remove()) also lazily unsubscribes ui.slotAppearance.
    KilnUiRegistration r4{};
    r4.size = sizeof r4;
    CHECK(T->subscribe(704, 0, +edit_fn, nullptr, &r4) == KILN_OK && r4.ok &&
              fn_subs(api, gf::ui::slotAppearance::kStableId) == 1,
          "tints GF: subscribe for generic ui.values unsubscribe check");
    CHECK(kiln::uivalues::table()->unsubscribe(r4.handle) == KILN_OK &&
              fn_subs(api, gf::ui::slotAppearance::kStableId) == 0,
          "tints GF: generic ui.values unsubscribe of the last tint provider lazily unsubscribes ui.slotAppearance");

    // A first-time tint_subscribe() whose owner revokes during install_tints() (before add() succeeds)
    // must not leave ui.slotAppearance subscribed with 0 tint providers.
    reset_for_tests();
    set_installer(kListTints, &install_tints);
    static int s_alive_probes = 0;
    s_alive_probes = 0;
    env().owner_alive = [](KilnOwner) { return ++s_alive_probes == 1; };
    KilnUiRegistration r_rev{};
    r_rev.size = sizeof r_rev;
    CHECK(T->subscribe(705, 0, +edit_fn, nullptr, &r_rev) == KILN_ERR_REVOKED && !r_rev.ok &&
              fn_subs(api, gf::ui::slotAppearance::kStableId) == 0,
          "tints GF: first-time tint_subscribe failing add() does not leave ui.slotAppearance subscribed");
    env().owner_alive = [](KilnOwner) { return true; };

    // Concurrent owner_retired() firing right after add() (between register_list() and tints_sub_mu() in
    // tint_subscribe()) must never leave ui.slotAppearance subscribed with 0 tint providers.
    {
        KilnUiRegistration prime{};
        prime.size = sizeof prime;
        CHECK(T->subscribe(706, 0, +edit_fn, nullptr, &prime) == KILN_OK && prime.ok &&
                  T->unsubscribe(prime.handle) == KILN_OK && fn_subs(api, gf::ui::slotAppearance::kStableId) == 0,
              "tints GF: prime gf_ready and drop back to 0 providers");
        static std::atomic<KilnOwner> s_retire_target{0};
        env().gate_noted = [](KilnOwner owner, uint32_t, const char*) {
            s_retire_target.store(owner, std::memory_order_release);
        };
        int leaked = 0;
        for (int round = 0; round < 64; ++round) {
            const KilnOwner o = static_cast<KilnOwner>(900 + round);
            s_retire_target.store(0, std::memory_order_relaxed);
            std::thread retirer([o] {
                while (s_retire_target.load(std::memory_order_acquire) != o) std::this_thread::yield();
                owner_retired(o);
            });
            KilnUiRegistration rr{};
            rr.size = sizeof rr;
            (void)T->subscribe(o, 0, +edit_fn, nullptr, &rr);
            retirer.join();
            if (fn_subs(api, gf::ui::slotAppearance::kStableId) != 0) ++leaked;
        }
        env().gate_noted = nullptr;
        CHECK(leaked == 0 && fn_subs(api, gf::ui::slotAppearance::kStableId) == 0,
              "tints GF: concurrent owner_retired between add() and tints_sub_mu() never leaks ui.slotAppearance");

        // Disabling kListTints also lazily drops ui.slotAppearance.
        KilnUiRegistration rd{};
        rd.size = sizeof rd;
        CHECK(T->subscribe(707, 0, +edit_fn, nullptr, &rd) == KILN_OK && rd.ok &&
                  fn_subs(api, gf::ui::slotAppearance::kStableId) == 1,
              "tints GF: re-subscribe before disable_kind check");
        disable_kind(kListTints, "test disable");
        CHECK(fn_subs(api, gf::ui::slotAppearance::kStableId) == 0,
              "tints GF: disable_kind(kListTints) lazily unsubscribes ui.slotAppearance");
    }

    reset_for_tests();
    gf::bind(nullptr);
}

// N2 (1B review): tint_unsubscribe dropped the last ui.slotAppearance link outside tints_sub_mu. A tint_subscribe on
// another thread could then add its new link while the old one was still in: one SlotAppearance call ran both links,
// so every rule ran twice. Here two threads add and remove rules (each removal may be the last) while a third draws
// slots. No draw may run any one rule more than once (two rules may both be in), and at the end no rule means no link,
// one rule one link.
thread_local int t_tint_rule_calls[4] = {};  // per rule: its user pointer is its index
void clear_tint_rule_calls() {
    for (int& c : t_tint_rule_calls) c = 0;
}
int most_tint_rule_calls() {
    int most = 0;
    for (int c : t_tint_rule_calls) most = c > most ? c : most;
    return most;
}
void test_tints_add_remove_threads_gf() {
    using namespace kiln::uivalues;
    auto fn_subs = [](const KilnGateFunctionsApi* api, uint32_t stable_id) -> uint32_t {
        KilnGameFuncInfo info{};
        info.size = sizeof(info);
        return api->info(stable_id, &info) == KILN_OK ? info.subscriber_count : 999u;
    };
    constexpr uintptr_t kSlotApp = 0x140f01000ull;
    static std::map<std::string, uintptr_t> s_syms = {{"ui/SlotAppearance", kSlotApp}};
    static std::map<std::string, int64_t> s_csts = {
        {"ui/view.stride", 0x48}, {"ui/view.inventoryPage", 0x00}, {"ui/view.slotIndex", 0x04},
        {"ui/view.item", 0x08},   {"ui/view.count", 0x0c},         {"ui/view.pide", 0x10},
        {"ui/view.durability", 0x18}, {"ui/view.durabilityMax", 0x1c}, {"ui/view.fuel", 0x20},
        {"ui/view.fuelMax", 0x22}, {"ui/view.level", 0x24},        {"ui/view.rarity", 0x28},
        {"ui/slot.tint", 0x48},   {"ui/slot.appearanceEnd", 0x8c},
    };
    HookInstallLog log;
    log.symbols = s_syms;
    log.features.insert("ui.slots.tint");
    kiln::gate::GameFunctionsCore core(make_gf_env(&log));
    const KilnGateFunctionsApi* api = core.table();
    gf::bind(api);

    reset_for_tests();
    env() = Env{};
    env().client_side = [] { return true; };
    env().layout_supported = [] { return true; };
    env().owner_alive = [](KilnOwner) { return true; };
    env().owner_name = [](KilnOwner o) { return std::string("mod:") + std::to_string(o); };
    env().row_available = [](const char* n) { return n && std::strcmp(n, "ui.slots.tint") == 0; };
    env().symbol = [](const char* n, uintptr_t* out) {
        auto it = s_syms.find(n);
        if (it == s_syms.end()) return false;
        *out = it->second;
        return true;
    };
    env().constant = [](const char* n, int64_t* out) {
        auto it = s_csts.find(n);
        if (it == s_csts.end()) return false;
        *out = it->second;
        return true;
    };
    env().read = [](void* dst, uintptr_t src, size_t n) {
        if (!src) return false;
        std::memcpy(dst, reinterpret_cast<const void*>(src), n);
        return true;
    };
    env().call_tint = [](KilnUiTintFn fn, const KilnUiItemView* v, uint32_t* rgba, void* u, KilnResult* rc) {
        *rc = fn(v, rgba, u);
        return true;
    };
    set_installer(kListTints, &install_tints);

    const auto* T = tints_table();
    auto counting = [](const KilnUiItemView*, uint32_t* rgba, void* u) -> KilnResult {
        ++t_tint_rule_calls[reinterpret_cast<uintptr_t>(u) & 3u];
        *rgba = 0x12345678u;
        return KILN_OK;
    };
    auto rule = [](uintptr_t index) { return reinterpret_cast<void*>(index); };
    // the first rule installs the link (and the one entry hook, which stays): capture it before the threads start
    KilnUiRegistration first{};
    first.size = sizeof first;
    CHECK(T->subscribe(801, 0, +counting, rule(0), &first) == KILN_OK && first.ok, "tints threads: first rule subscribes");
    const auto* entry = log.entry_for(kSlotApp);
    CHECK(entry && entry->trampoline, "tints threads: entry hook installed");
    const KilnTypedFn trampoline = entry ? entry->trampoline : nullptr;
    void* const tramp_user = entry ? entry->user : nullptr;
    CHECK(T->unsubscribe(first.handle) == KILN_OK && fn_subs(api, gf::ui::slotAppearance::kStableId) == 0,
          "tints threads: the last rule's removal drops the link");

    std::atomic<bool> churning{true};
    std::atomic<int> doubles{0}, draws{0}, tinted{0};
    std::thread drawer([&] {
        uint8_t view[0x48]{};
        const uint32_t item_id = 0xAA;
        std::memcpy(view + 0x08, &item_id, 4);
        uint8_t descriptor[0x90]{};
        const uintptr_t view_addr = reinterpret_cast<uintptr_t>(view);
        std::memcpy(descriptor, &view_addr, sizeof view_addr);
        const uint32_t orig_abgr = 0xff112233u;
        std::memcpy(descriptor + 0x48, &orig_abgr, 4);
        while (churning.load(std::memory_order_acquire)) {
            KilnCallFrame frame{};
            frame.gpr[1] = reinterpret_cast<uintptr_t>(descriptor);
            clear_tint_rule_calls();
            if (trampoline) trampoline(&frame, tramp_user);
            const int most = most_tint_rule_calls();
            if (most > 1) doubles.fetch_add(1);
            if (most == 1) tinted.fetch_add(1);
            draws.fetch_add(1);
        }
    });
    auto churn = [&](KilnOwner owner, uintptr_t index) {
        for (int i = 0; i < 1500; ++i) {
            KilnUiRegistration r{};
            r.size = sizeof r;
            if (T->subscribe(owner, 0, +counting, rule(index), &r) == KILN_OK && r.ok) T->unsubscribe(r.handle);
        }
    };
    std::thread a([&] { churn(802, 1); });
    std::thread b([&] { churn(803, 2); });
    a.join();
    b.join();
    churning.store(false, std::memory_order_release);
    drawer.join();
    CHECK(draws.load() > 0 && doubles.load() == 0,
          "tints threads: no SlotAppearance draw ran any rule twice while rules came and went (N2)");
    CHECK(fn_subs(api, gf::ui::slotAppearance::kStableId) == 0, "tints threads: every rule gone, no link left");

    KilnUiRegistration last{};
    last.size = sizeof last;
    CHECK(T->subscribe(804, 0, +counting, rule(3), &last) == KILN_OK && last.ok &&
              fn_subs(api, gf::ui::slotAppearance::kStableId) == 1,
          "tints threads: one rule afterwards, one link");
    {
        uint8_t view[0x48]{};
        const uint32_t item_id = 0xAA;
        std::memcpy(view + 0x08, &item_id, 4);
        uint8_t descriptor[0x90]{};
        const uintptr_t view_addr = reinterpret_cast<uintptr_t>(view);
        std::memcpy(descriptor, &view_addr, sizeof view_addr);
        KilnCallFrame frame{};
        frame.gpr[1] = reinterpret_cast<uintptr_t>(descriptor);
        clear_tint_rule_calls();
        if (trampoline) trampoline(&frame, tramp_user);
        CHECK(t_tint_rule_calls[3] == 1 && most_tint_rule_calls() == 1, "tints threads: and one draw runs the rule once");
    }
    reset_for_tests();
    gf::bind(nullptr);
}

// =====================================================================================================================
// Test: ui_native_playerbars on GameFunctionsCore (production path: no legacy raw hooks): ui.gameUiFrame before/after,
// ui.resourceBar before/after, ui.hudEventPost call for the HUD cue.
// =====================================================================================================================
void test_playerbars_gf() {
    static std::map<std::string, uintptr_t> s_syms;
    static std::map<std::string, int64_t> s_csts;
    alignas(16) static uint8_t s_sys[0x120]{};
    alignas(16) static uint8_t s_app[0x200]{};
    alignas(16) static uint8_t s_bundle[0x400]{};
    alignas(16) static uint8_t s_bars[4][0xd8]{};
    static uint64_t s_app_ptr = 0;
    static HookInstallLog* s_log = nullptr;
    static float s_focus_tick_drawn = -1.0f;
    struct ShieldDraw {
        float fill, trail, strength;
        uint32_t abgr;
        bool rising, private_style;
    };
    static ShieldDraw s_draw;
    static int s_style_writes;
    static bool s_throw_health;
    static int s_posts = 0;
    static int s_post_type = -1;
    static bool s_throw_bar = false;

    constexpr uintptr_t kFrame = 0x140d11000ull;
    constexpr uintptr_t kBar = 0x140d12000ull;
    constexpr uintptr_t kPost = 0x140d13000ull;
    s_syms = {{"ui/GameUiFrame", kFrame}, {"ui/ResourceBar", kBar}, {"ui/HudEventPost", kPost},
              {"ui/UiApp", reinterpret_cast<uintptr_t>(&s_app_ptr)}};
    s_csts = {{"ui/pb.bundle", 0xc8},        {"ui/pb.style_health", 0x100}, {"ui/pb.style_mana", 0x180},
              {"ui/pb.style_stamina", 0x140}, {"ui/pb.style_focus", 0x1c0},  {"ui/pb.bar_tick", 0x54},
              {"ui/pb.bar_values", 0x18},     {"ui/hud.special_full", 0xf},  {"ui/sys.frame_arg", 0x10},
              {"ui/sys.viewport", 0x40},      {"ui/sys.px_per_unit", 0x50},
              {"ui/pb.bar_scale", 4},         {"ui/pb.bar_fill", 0x34},    {"ui/pb.bar_trail", 0x7c},
              {"ui/pb.bar_falling", 0x50},   {"ui/pb.bar_rising", 0xd5},  {"ui/pb.style_rising", 0x28}};
    std::memset(s_sys, 0, sizeof s_sys);
    const float vp[4] = {0.0f, 0.0f, 2560.0f, 1440.0f};
    std::memcpy(s_sys + 0x40, vp, sizeof vp);
    const float ppu = 2.0f;
    std::memcpy(s_sys + 0x50, &ppu, 4);
    s_app_ptr = reinterpret_cast<uintptr_t>(s_app);
    const uintptr_t bundle = reinterpret_cast<uintptr_t>(s_bundle);
    std::memcpy(s_app + 0xc8, &bundle, 8);
    for (int i = 0; i < 4; ++i) {
        std::memset(s_bars[i], 0, sizeof s_bars[i]);
        const int32_t v[2] = {i == 0 ? 100 : 50, 100};
        std::memcpy(s_bars[i] + 0x18, v, sizeof v);
    }
    const uintptr_t sys10 = reinterpret_cast<uintptr_t>(s_sys + 0x10);

    HookInstallLog log;
    log.symbols = s_syms;
    log.features = {"ui.player_bars", "ui.focus_full_cue", "ui.shield_bars"};
    s_log = &log;
    kiln::gate::GameFunctionsCore core(make_gf_env(&log));
    const KilnGateFunctionsApi* api = core.table();
    gf::bind(api);
    auto post_fake = gf::ui::hudEventPost::set_fake(api, [](uint8_t type, uint8_t param) -> void* {
        ++s_posts;
        s_post_type = param == 0 ? type : -1;
        return nullptr;
    });

    playerbars_reset_for_tests();
    kiln::uivalues::env() = kiln::uivalues::Env{};
    kiln::uivalues::env().client_side = [] { return true; };
    kiln::uivalues::env().layout_supported = [] { return true; };
    kiln::uivalues::env().owner_alive = [](KilnOwner) { return true; };
    kiln::uivalues::env().feature_open = [](const char* n) {
        return n && (std::strcmp(n, "ui.player_bars") == 0 || std::strcmp(n, "ui.focus_full_cue") == 0 ||
                     std::strcmp(n, "ui.shield_bars") == 0);
    };
    kiln::uivalues::env().symbol = [](const char* n, uintptr_t* out) {
        auto it = s_syms.find(n);
        if (it == s_syms.end()) return false;
        *out = it->second;
        return true;
    };
    kiln::uivalues::env().constant = [](const char* n, int64_t* out) {
        auto it = s_csts.find(n);
        if (it == s_csts.end()) return false;
        *out = it->second;
        return true;
    };
    kiln::uivalues::env().read = [](void* dst, uintptr_t src, size_t n) {
        if (!src) return false;
        std::memcpy(dst, reinterpret_cast<const void*>(src), n);
        return true;
    };
    kiln::uivalues::env().write = [](uintptr_t dst, const void* src, size_t n) {
        if (!dst) return false;
        if (dst - reinterpret_cast<uintptr_t>(s_bundle) < sizeof s_bundle) {
            ++s_style_writes;
            return false;  // a read-only UI bundle
        }
        std::memcpy(reinterpret_cast<void*>(dst), src, n);
        return true;
    };
    kiln::uivalues::env().hook_raw = nullptr;  // no legacy fallback
    kiln::uivalues::env().hook_mid = nullptr;
    kiln::uivalues::env().call_game = nullptr;

    const auto* T = playerbars_table();
    KilnUiPlayerBarsStatus st{};
    st.size = sizeof st;
    CHECK(T->prepare(&st) == KILN_OK && st.ready == 1 && st.cue_ready == 1 && (st.shields & KILN_UI_PLAYERBARS_SHIELD_OWN),
          "playerbars prepares through GameFunctionsCore with null legacy hooks (why=%s)", st.reason);

    log.original_handler = [](KilnCallFrame* f) -> KilnResult {
        if (f->gpr[0] == reinterpret_cast<uintptr_t>(s_sys + 0x10)) {  // GameUiFrame: the HUD draws the four bars
            const auto* rb = s_log->entry_for(0x140d12000ull);
            const int64_t styles[4] = {0x100, 0x180, 0x140, 0x1c0};
            for (int i = 0; i < 4; ++i) {
                float rect[4]{};
                KilnCallFrame bf{};
                bf.gpr[0] = reinterpret_cast<uintptr_t>(rect);
                bf.gpr[1] = reinterpret_cast<uintptr_t>(s_bars[i]);
                bf.gpr[2] = reinterpret_cast<uintptr_t>(s_bundle) + static_cast<uintptr_t>(styles[i]);
                try {
                    rb->trampoline(&bf, rb->user);
                } catch (const TestOriginalThrow&) {
                }
            }
        } else {  // ResourceBar(out, bar, style)
            auto* bar = reinterpret_cast<uint8_t*>(f->gpr[1]);
            if (bar == s_bars[0]) {
                auto* style = reinterpret_cast<const uint8_t*>(f->gpr[2]);
                float scale, fill, trail;
                std::memcpy(&scale, bar + 4, 4);
                std::memcpy(&fill, bar + 0x34, 4);
                std::memcpy(&trail, bar + 0x7c, 4);
                s_draw.fill = scale > 0 ? fill / scale : 0;
                s_draw.trail = scale > 0 ? trail / scale : 0;
                s_draw.rising = !bar[0x50] && bar[0xd5];
                std::memcpy(&s_draw.abgr, style + 0x28, 4);
                std::memcpy(&s_draw.strength, style + 0x2c, 4);
                s_draw.private_style = style != s_bundle + 0x100 &&
                                       std::memcmp(style, s_bundle + 0x100, 0x28) == 0;
                if (s_throw_health) throw TestOriginalThrow{};
            }
            if (bar == s_bars[3]) std::memcpy(&s_focus_tick_drawn, bar + 0x54, 4);
            if (s_throw_bar && bar == s_bars[3]) throw TestOriginalThrow{};
            const float rect[4] = {40.0f, 1300.0f, 260.0f, 6.0f};
            std::memcpy(reinterpret_cast<void*>(f->gpr[0]), rect, sizeof rect);
            f->rax = f->gpr[0];
        }
        return KILN_OK;
    };
    const auto* fr = log.entry_for(kFrame);
    CHECK(fr && fr->trampoline && log.entry_for(kBar), "playerbars GameUiFrame and ResourceBar trampolines installed");
    if (!fr || !fr->trampoline) return;
    // A cast can install the hooks partway through a HUD frame, after its GameUiFrame entry has already run.
    const auto* rb = log.entry_for(kBar);
    if (!rb || !rb->trampoline) return;
    const float full = 1.0f;
    std::memcpy(s_bars[0] + 4, &full, 4);
    std::memcpy(s_bars[0] + 0x34, &full, 4);
    float rect[4]{};
    KilnCallFrame first{};
    first.gpr[0] = reinterpret_cast<uintptr_t>(rect);
    first.gpr[1] = reinterpret_cast<uintptr_t>(s_bars[0]);
    first.gpr[2] = bundle + 0x100;
    CHECK(T->set_own_shield(30, 0xf4eedcff) == KILN_OK, "playerbars GF: first cast accepted immediately after installation");
    rb->trampoline(&first, rb->user);
    CHECK(s_draw.rising && s_draw.strength == 1 && s_draw.abgr == 0xffdceef4 &&
              std::fabs(s_draw.fill - 0.7f) < 1e-6f && s_draw.trail == 1,
          "playerbars GF: a late hook can draw a shield before the first frame callback");
    T->set_own_shield(0, 0);
    auto run_frame = [&]() {
        KilnCallFrame frame{};
        frame.gpr[0] = sys10;
        fr->trampoline(&frame, fr->user);
    };

    CHECK(T->set_tick_spacing(7, KILN_UI_PLAYERBAR_FOCUS, 25.0f) == KILN_OK, "playerbars focus ticks every 25");
    CHECK(T->focus_full_cue(7) == KILN_OK, "playerbars cue queued");
    run_frame();
    float focus_tick_after = -1.0f;
    std::memcpy(&focus_tick_after, s_bars[3] + 0x54, 4);
    KilnUiPlayerBarSnapshot rows[4]{};
    uint32_t n = 0;
    uint64_t frame = 0;
    CHECK(T->copy(rows, 4, &n, &frame) == KILN_OK && n == 4 && frame == 1 &&
              (rows[KILN_UI_PLAYERBAR_FOCUS].flags & KILN_UI_PLAYERBAR_SNAP_VISIBLE) &&
              std::fabs(rows[KILN_UI_PLAYERBAR_FOCUS].screen_y - 2600.0f) < 1e-2f &&
              std::fabs(rows[KILN_UI_PLAYERBAR_FOCUS].screen_w - 520.0f) < 1e-2f &&
              rows[KILN_UI_PLAYERBAR_FOCUS].tick_spacing == 25.0f,
          "playerbars GF: focus anchor in canvas and screen units with its tick spacing");
    CHECK(std::fabs(s_focus_tick_drawn - 0.25f) < 1e-6f && focus_tick_after == 0.0f,
          "playerbars GF: the widget drew 25/100 and the game's 0 is back");
    CHECK(s_posts == 1 && s_post_type == 0xf, "playerbars GF: the HUD cue went through ui.hudEventPost once");

    // Unwind inside the focus bar: the game's fraction is still put back; the frame still commits the other bars.
    s_throw_bar = true;
    run_frame();
    s_throw_bar = false;
    std::memcpy(&focus_tick_after, s_bars[3] + 0x54, 4);
    T->copy(rows, 4, &n, &frame);
    CHECK(focus_tick_after == 0.0f && frame == 2 && (rows[KILN_UI_PLAYERBAR_HEALTH].flags & KILN_UI_PLAYERBAR_SNAP_VISIBLE) &&
              !(rows[KILN_UI_PLAYERBAR_FOCUS].flags & KILN_UI_PLAYERBAR_SNAP_VISIBLE),
          "playerbars GF: an unwinding bar draw restores the game's fraction and is not published");
    run_frame();
    T->copy(rows, 4, &n, &frame);
    CHECK(frame == 3 && (rows[KILN_UI_PLAYERBAR_FOCUS].flags & KILN_UI_PLAYERBAR_SNAP_VISIBLE),
          "playerbars GF: the next frame is clean");

    // The original rising style is inactive and not writable.
    std::memset(s_bundle + 0x100, 0x5a, 0x28);
    auto ward = [&](int hp, int amount, float start, float end) {
        const int32_t values[] = {hp, 1000};
        const float scale = 0.75f, fill = scale * hp / 1000.0f;
        std::memcpy(s_bars[0] + 0x18, values, sizeof values);
        std::memcpy(s_bars[0] + 4, &scale, 4);
        std::memcpy(s_bars[0] + 0x34, &fill, 4);
        s_bars[0][0x50] = 1;
        uint8_t original[sizeof s_bars[0]];
        std::memcpy(original, s_bars[0], sizeof original);
        CHECK(T->set_own_shield(amount, 0xf4eedcff) == KILN_OK, "playerbars GF: own shield accepted");
        run_frame();
        T->copy(rows, 4, &n, &frame);
        CHECK(rows[0].shield == amount && rows[0].value == hp && rows[0].max == 1000 &&
                  !std::memcmp(original, s_bars[0], sizeof original),
              "playerbars GF: the anchor tracks the pool and the bar is restored");
        if (amount) {
            CHECK(s_draw.rising && s_draw.private_style && s_draw.abgr == 0xffdceef4 && s_draw.strength == 1 &&
                      std::fabs(s_draw.fill - start) < 1e-6f && std::fabs(s_draw.trail - end) < 1e-6f,
                  "playerbars GF: ivory segment for %d points at %d HP", amount, hp);
        } else {
            CHECK(!s_draw.rising && !s_draw.private_style && !s_draw.abgr && !s_draw.strength,
                  "playerbars GF: spent shield immediately returns the original style");
        }
    };
    ward(1000, 30, 0.97f, 1);
    ward(500, 30, 0.50f, 0.53f);
    ward(500, 10, 0.50f, 0.51f);
    const float sliver = 2.0f / (260 * ppu);
    ward(500, 1, 0.50f, 0.50f + sliver);
    ward(1000, 1, 1 - sliver, 1);
    ward(500, 0, 0, 0);
    ward(990, 30, 0.97f, 1);
    ward(1000, 2000, 0, 1);
    uint8_t original[sizeof s_bars[0]];
    std::memcpy(original, s_bars[0], sizeof original);
    s_throw_health = true;
    run_frame();
    s_throw_health = false;
    T->copy(rows, 4, &n, &frame);
    CHECK(!std::memcmp(original, s_bars[0], sizeof original) && !(rows[0].flags & KILN_UI_PLAYERBAR_SNAP_VISIBLE),
          "playerbars GF: shielded bar restored and skipped on unwind");
    ward(1000, 0, 0, 0);
    CHECK(!s_style_writes, "playerbars GF: never writes the shared UI bundle");

    playerbars_reset_for_tests();
    gf::bind(nullptr);
}

// =====================================================================================================================
// Test: the bar edits of ui_native_playerbars on GameFunctionsCore (production path, no legacy hooks): the scope taps
// (ui.uiScopeOpen after, ui.uiScopeClose before and after), a translation pushed on the layer around each ResourceBar call and
// popped after it, the rectangle shifted, a private style with the player's colours, the panel's tint at the mid tap, the status
// list pushed at its open and popped after its close, and a close that never comes.
// =====================================================================================================================
namespace edits_gf {

struct FScope {
    alignas(16) uint8_t scope[0x28]{};
    alignas(16) uint8_t node[0x170]{};
    void link() {
        const uint8_t* n = node;
        std::memcpy(scope + 0x08, &n, 8);
    }
    void rect(float x, float y, float w, float h) {
        const float r[4] = {x, y, w, h};
        std::memcpy(node + 0x114, r, sizeof r);
    }
};

struct FLayer {
    uint8_t owner[0x20]{};
    uint8_t ctx[0x6ce8]{};
    uint8_t dl[0x352d8]{};
    float table[16 * 4]{};
    uint16_t index[16]{};
    int pops = 0;
    std::vector<std::array<float, 3>> pushed;  // every push, in order
    uint64_t count() const {
        uint64_t c;
        std::memcpy(&c, ctx + 0x4210, 8);
        return c;
    }
    void set_count(uint64_t c) { std::memcpy(ctx + 0x4210, &c, 8); }
    void top(float* out) const {
        const uint64_t c = count();
        for (uint64_t i = 0; i < 3; ++i) out[i] = c ? table[(c - 1) * 4 + i] : (i == 0 ? 1.0f : 0.0f);
    }
    void init() {
        const uint8_t* ctxp = ctx;
        const uint8_t* dlp = dl;
        const uint8_t* tp = reinterpret_cast<const uint8_t*>(table);
        const uint8_t* ip = reinterpret_cast<const uint8_t*>(index);
        std::memcpy(owner + 0x18, &ctxp, 8);
        const int kind = 4;
        std::memcpy(ctx + 0x08, &kind, 4);
        std::memcpy(ctx + 0x6ce0, &dlp, 8);
        std::memcpy(ctx + 0x21e0, &tp, 8);
        std::memcpy(ctx + 0x4208, &ip, 8);
        set_count(0);
    }
    void attach(FScope& n) {
        const uint8_t* o = owner;
        std::memcpy(n.node + 0x50, &o, 8);
    }
};

struct Seen {  // what the game's ResourceBar saw when it drew a bar
    float top[3];
    uint64_t depth;
    uint8_t style[48];
    bool private_style;
    bool drawn;
};

alignas(16) uint8_t g_sys[0x120];
alignas(16) uint8_t g_app[0x200];
alignas(16) uint8_t g_bundle[0x400];
alignas(16) uint8_t g_bars[4][0xd8];
uint64_t g_app_ptr = 0;
FScope g_space, g_food, g_list, g_vitals;
FLayer g_layer;
Seen g_seen[4];
int g_op = 0;  // what the fake game's original does: 0 the HUD, 1 a resource bar, 2 nothing
int g_style_writes = 0;
bool g_mana_drawn = true, g_list_closes = true, g_panel_feature = true;
uint64_t g_panel_in = 0, g_panel_out = 0;
uint8_t g_stack[0x60];
kiln::uivalues::gamehud::TextView g_name;
const HookInstallLog::EntryInstall *g_open, *g_close, *g_bar;
const HookInstallLog::TapInstall* g_panel;
constexpr int64_t kStyles[4] = {0x100, 0x180, 0x140, 0x1c0};

void scope_open(FScope& n, const char* text) {
    g_name = {text, std::strlen(text), kiln::uivalues::gamehud::parts::fnv1a64(text)};
    KilnCallFrame f{};
    f.gpr[0] = reinterpret_cast<uintptr_t>(n.scope);
    f.gpr[1] = reinterpret_cast<uintptr_t>(&g_name);
    g_op = 2;
    g_open->trampoline(&f, g_open->user);
}
void scope_close(FScope& n) {
    KilnCallFrame f{};
    f.gpr[0] = reinterpret_cast<uintptr_t>(n.scope);
    g_op = 2;
    g_close->trampoline(&f, g_close->user);
}
void draw_bar(int i) {
    float rect[4]{};
    KilnCallFrame f{};
    f.gpr[0] = reinterpret_cast<uintptr_t>(rect);
    f.gpr[1] = reinterpret_cast<uintptr_t>(g_bars[i]);
    f.gpr[2] = reinterpret_cast<uintptr_t>(g_bundle) + static_cast<uintptr_t>(kStyles[i]);
    g_op = 1;
    g_bar->trampoline(&f, g_bar->user);
}
// the panel's call: r9 is health's frame colour, the enable byte and the rectangle pointer are on the stack
void panel_call() {
    std::memset(g_stack, 0, sizeof g_stack);
    g_stack[0x20] = 1;
    KilnRegisters regs{};
    regs.rsp = reinterpret_cast<uintptr_t>(g_stack);
    std::memcpy(&g_panel_in, g_bundle + kStyles[0], 8);
    regs.r9 = g_panel_in;
    g_panel->trampoline(&regs, g_panel->user);
    g_panel_out = regs.r9;
}

// The HUD: the UI space, the food column, the status list (its close is left out once), the three bars and the panel's call.
void hud() {
    scope_open(g_space, "doPlayStateUi()");
    scope_open(g_food, "foodIconParent");
    scope_close(g_food);
    scope_open(g_list, "buffDebuffParent");
    if (g_list_closes) scope_close(g_list);
    scope_open(g_vitals, "vitalBars");
    draw_bar(0);
    if (g_mana_drawn) draw_bar(1);
    draw_bar(2);
    scope_close(g_vitals);
    panel_call();
    scope_close(g_space);
}

KilnResult original(KilnCallFrame* f) {
    if (g_op == 1) {  // ResourceBar(out, bar, style): lays the bar out and notes what it was given
        const int i = static_cast<int>((reinterpret_cast<uint8_t*>(f->gpr[1]) - &g_bars[0][0]) / 0xd8);
        const auto* style = reinterpret_cast<const uint8_t*>(f->gpr[2]);
        Seen& s = g_seen[i];
        g_layer.top(s.top);
        s.depth = g_layer.count();
        std::memcpy(s.style, style, 48);
        s.private_style = style < g_bundle || style >= g_bundle + sizeof g_bundle;
        s.drawn = true;
        const float rect[4] = {24.4f, 33.4f + 24.0f * static_cast<float>(i), 320.0f, 18.0f};
        std::memcpy(reinterpret_cast<void*>(f->gpr[0]), rect, sizeof rect);
        f->rax = f->gpr[0];
    } else if (g_op == 0) {  // the UI frame
        hud();
    }
    return KILN_OK;
}

}  // namespace edits_gf

void test_playerbars_edits_gf() {
    using namespace edits_gf;
    static std::map<std::string, uintptr_t> s_syms;
    static std::map<std::string, int64_t> s_csts;
    constexpr uintptr_t kFrame = 0x140d21000ull, kBar = 0x140d22000ull, kOpen = 0x140d23000ull, kClose = 0x140d24000ull,
                        kPush = 0x140d25000ull, kPop = 0x140d26000ull, kPanel = 0x140d27000ull, kStatus = 0x140d28000ull;
    s_syms = {{"ui/GameUiFrame", kFrame},    {"ui/ResourceBar", kBar}, {"ui/UiScopeOpen", kOpen},
              {"ui/UiScopeClose", kClose},   {"ui/UiPushTransform", kPush}, {"ui/UiPopTransform", kPop},
              {"ui/VitalPanelCall", kPanel}, {"ui/HudStatus", kStatus},
              {"ui/UiApp", reinterpret_cast<uintptr_t>(&g_app_ptr)}};
    s_csts = {{"ui/pb.bundle", 0xc8},         {"ui/pb.style_health", 0x100}, {"ui/pb.style_mana", 0x180},
              {"ui/pb.style_stamina", 0x140}, {"ui/pb.style_focus", 0x1c0},  {"ui/pb.bar_tick", 0x54},
              {"ui/pb.bar_values", 0x18},     {"ui/sys.frame_arg", 0x10},    {"ui/sys.viewport", 0x40},
              {"ui/sys.px_per_unit", 0x50},   {"ui/scope.node", 0x08},       {"ui/scope.outline", 0x20},
              {"ui/node.pos", 0x70},          {"ui/node.rect", 0x114},       {"ui/node.owner", 0x50},
              {"ui/owner.ctx", 0x18},         {"ui/ctx.kind", 0x08},         {"ui/ctx.kind_draw", 4},
              {"ui/ctx.draw_list", 0x6ce0},   {"ui/ctx.clip", 0x21d0},       {"ui/ctx.xforms", 0x21e0},
              {"ui/ctx.xform_index", 0x4208}, {"ui/ctx.xform_count", 0x4210}, {"ui/xform.entry_size", 16},
              {"ui/dl.xform_index", 0x3522c}, {"ui/dl.xform_flag", 0x352d2}, {"ui/pb.bar_scale", 4},
              {"ui/pb.bar_fill", 0x34},       {"ui/pb.bar_trail", 0x7c},     {"ui/pb.bar_falling", 0x50},
              {"ui/pb.bar_rising", 0xd5},     {"ui/pb.style_rising", 0x28}};
    std::memset(g_sys, 0, sizeof g_sys);
    std::memset(g_app, 0, sizeof g_app);
    std::memset(g_bundle, 0, sizeof g_bundle);
    std::memset(g_bars, 0, sizeof g_bars);
    const float vp[4] = {0.0f, 0.0f, 2560.0f, 1440.0f};
    std::memcpy(g_sys + 0x40, vp, sizeof vp);
    const float ppu = 2.0f;
    std::memcpy(g_sys + 0x50, &ppu, 4);
    g_app_ptr = reinterpret_cast<uintptr_t>(g_app);
    const uintptr_t bundle = reinterpret_cast<uintptr_t>(g_bundle);
    std::memcpy(g_app + 0xc8, &bundle, 8);
    // the game's colour blocks (frame, empty, fill, end, damage, heal): ABGR with the intensities 1, 1.25, 1.5, 1.75, 2, 2.25
    for (int i = 0; i < 4; ++i) {
        const uint32_t abgr[6] = {0xff202020u + static_cast<uint32_t>(i), 0xff303030u, 0xffd0d0d0u, 0xff909090u, 0xff0000a0u, 0xff00c000u};
        for (int c = 0; c < 6; ++c) {
            const float intensity = 1.0f + static_cast<float>(c) * 0.25f;
            std::memcpy(g_bundle + kStyles[i] + c * 8, &abgr[c], 4);
            std::memcpy(g_bundle + kStyles[i] + c * 8 + 4, &intensity, 4);
        }
        const int32_t v[2] = {80, 100};
        std::memcpy(g_bars[i] + 0x18, v, sizeof v);
    }
    g_layer = FLayer{};
    g_layer.init();
    g_space = FScope{};
    g_food = FScope{};
    g_list = FScope{};
    g_vitals = FScope{};
    for (FScope* n : {&g_space, &g_food, &g_list, &g_vitals}) {
        n->link();
        g_layer.attach(*n);
    }
    g_space.rect(0, 0, 2084.2f, 1080);
    g_food.rect(10, 20, 60, 120);
    g_list.rect(90, 20, 200, 21.6f);
    g_style_writes = 0;
    g_mana_drawn = true;
    g_list_closes = true;
    g_panel_feature = true;

    HookInstallLog log;
    log.symbols = s_syms;
    log.features = {"ui.player_bars", "ui.player_bar_edits", "ui.player_bar_panel", "ui.game_hud_parts", "ui.game_hud_scale", "ui.shield_bars"};
    kiln::gate::GameFunctionsCore core(make_gf_env(&log));
    const KilnGateFunctionsApi* api = core.table();
    gf::bind(api);
    auto push_fake = gf::ui::uiPushTransform::set_fake(api, [](void*, const void* xf) {
        const float* f = static_cast<const float*>(xf);
        const uint64_t c = g_layer.count();
        g_layer.table[c * 4] = f[0], g_layer.table[c * 4 + 1] = f[1], g_layer.table[c * 4 + 2] = f[2];
        g_layer.index[c] = static_cast<uint16_t>(c);
        g_layer.set_count(c + 1);
        g_layer.pushed.push_back({f[0], f[1], f[2]});
    });
    auto pop_fake = gf::ui::uiPopTransform::set_fake(api, [](void*) {
        g_layer.set_count(g_layer.count() - 1);
        ++g_layer.pops;
    });

    playerbars_reset_for_tests();
    kiln::uivalues::env() = kiln::uivalues::Env{};
    kiln::uivalues::env().client_side = [] { return true; };
    kiln::uivalues::env().layout_supported = [] { return true; };
    kiln::uivalues::env().owner_alive = [](KilnOwner o) { return o != 9; };  // owner 9 is gone
    kiln::uivalues::env().feature_open = [](const char* n) {
        return n && (g_panel_feature || std::strcmp(n, "ui.player_bar_panel") != 0) && (std::strcmp(n, "ui.player_bars") == 0 || std::strcmp(n, "ui.player_bar_edits") == 0 ||
                     std::strcmp(n, "ui.player_bar_panel") == 0 || std::strcmp(n, "ui.shield_bars") == 0);
    };
    kiln::uivalues::env().symbol = [](const char* n, uintptr_t* out) {
        auto it = s_syms.find(n);
        if (it == s_syms.end()) return false;
        *out = it->second;
        return true;
    };
    kiln::uivalues::env().constant = [](const char* n, int64_t* out) {
        auto it = s_csts.find(n);
        if (it == s_csts.end()) return false;
        *out = it->second;
        return true;
    };
    kiln::uivalues::env().read = [](void* dst, uintptr_t src, size_t n) {
        if (src < 0x10000) return false;
        std::memcpy(dst, reinterpret_cast<const void*>(src), n);
        return true;
    };
    kiln::uivalues::env().write = [](uintptr_t dst, const void* src, size_t n) {
        if (dst < 0x10000) return false;
        if (dst - reinterpret_cast<uintptr_t>(g_bundle) < sizeof g_bundle) {
            ++g_style_writes;
            return false;  // a read-only UI bundle
        }
        std::memcpy(reinterpret_cast<void*>(dst), src, n);
        return true;
    };
    kiln::uivalues::env().hook_raw = nullptr;  // no legacy fallback
    kiln::uivalues::env().hook_mid = nullptr;
    kiln::uivalues::env().call_game = nullptr;
    log.original_handler = &original;

    const auto* T = playerbars_table();
    CHECK(T->header.size == sizeof(KilnUiPlayerBarsApi) && T->set_bar_edits, "playerbars edits: the table has set_bar_edits");
    KilnUiPlayerBarsStatus st{};
    st.size = sizeof st;
    CHECK(T->prepare(&st) == KILN_OK && st.ready == 1 && st.edits == 0, "playerbars edits: prepare installs nothing of the edits (edits %u)", st.edits);
    CHECK(log.entry_for(kOpen) == nullptr && log.tap_for(kPanel) == nullptr, "playerbars edits: no scope tap before the first edit");

    // a bad edit set is refused whatever the state; clearing before the install installs nothing
    KilnUiPlayerBarEdit bad{};
    bad.bar = KILN_UI_PLAYERBAR_FOCUS;
    CHECK(T->set_bar_edits(0, &bad, 1, nullptr) == KILN_ERR_INVALID_ARGUMENT, "playerbars edits: the focus bar cannot be edited");
    CHECK(T->set_bar_edits(0, nullptr, 0, nullptr) == KILN_OK && log.entry_for(kOpen) == nullptr, "playerbars edits: clearing installs nothing");

    // health moved and recoloured, mana hidden, the panel tinted, the status list grown upward
    KilnUiPlayerBarEdit e[2]{};
    e[0].bar = KILN_UI_PLAYERBAR_HEALTH;
    e[0].dx = 30.0f;
    e[0].dy = 10.0f;
    e[0].flags = KILN_UI_PLAYERBAR_EDIT_PLACE_SET | KILN_UI_PLAYERBAR_EDIT_FILL_SET;
    e[0].fill = 0x2040a000u;
    e[1].bar = KILN_UI_PLAYERBAR_MANA;
    e[1].flags = KILN_UI_PLAYERBAR_EDIT_PLACE_SET | KILN_UI_PLAYERBAR_EDIT_HIDDEN;
    const KilnUiPlayerBarsLayout lay{{0, 1, 2}, KILN_UI_PLAYERBARS_LAYOUT_ORDER_SET | KILN_UI_PLAYERBARS_LAYOUT_PANEL_COLOR_SET |
                                       KILN_UI_PLAYERBARS_LAYOUT_STATUS_SET | KILN_UI_PLAYERBARS_LAYOUT_STATUS_UP, 0x336699ffu};
    CHECK(T->set_bar_edits(0, e, 2, &lay) == KILN_OK, "playerbars edits: set_bar_edits installs on its first call");
    CHECK(T->prepare(&st) == KILN_OK && (st.edits & 0xffu) == (KILN_UI_PLAYERBARS_EDITS_BARS | KILN_UI_PLAYERBARS_EDITS_PANEL),
          "playerbars edits: prepare reports both kinds (edits %u, why %s)", st.edits, st.reason);
    g_open = log.entry_for(kOpen);
    g_close = log.entry_for(kClose);
    g_bar = log.entry_for(kBar);
    g_panel = log.tap_for(kPanel);
    const auto* frame = log.entry_for(kFrame);
    CHECK(g_open && g_open->trampoline && g_close && g_close->trampoline && g_bar && frame && g_panel && g_panel->trampoline,
          "playerbars edits: the scope open and close taps and the panel tap are installed");
    if (!(g_open && g_close && g_bar && frame && g_panel)) {
        playerbars_reset_for_tests();
        gf::bind(nullptr);
        return;
    }
    const size_t installs = log.entry_installs.size() + log.tap_installs.size();
    CHECK(T->set_bar_edits(0, e, 2, &lay) == KILN_OK && log.entry_installs.size() + log.tap_installs.size() == installs,
          "playerbars edits: a second call installs nothing more");

    auto run_frame = [&]() {
        for (Seen& s : g_seen) s = Seen{};
        g_layer.pushed.clear();
        KilnCallFrame f{};
        f.gpr[0] = reinterpret_cast<uintptr_t>(g_sys + 0x10);
        g_op = 0;
        frame->trampoline(&f, frame->user);
    };
    auto near = [](float a, float b) { return std::fabs(a - b) < 1e-3f; };
    KilnUiPlayerBarSnapshot rows[4]{};
    uint32_t n = 0;
    uint64_t fr = 0;

    // frame 1: no rectangles from a frame before, so the bars stack where the game has them; health is moved, mana is hidden
    run_frame();
    CHECK(g_seen[0].drawn && g_seen[0].depth == 1 && near(g_seen[0].top[0], 1) && near(g_seen[0].top[1], 30) && near(g_seen[0].top[2], 10),
          "playerbars edits: health is drawn under a translation of (30, 10)");
    CHECK(g_seen[1].depth == 1 && near(g_seen[1].top[1], -20000) && near(g_seen[1].top[2], -20000),
          "playerbars edits: mana is drawn 20000 units up and left");
    CHECK(g_seen[2].depth == 0, "playerbars edits: stamina is not translated in the first frame");
    CHECK(g_layer.count() == 0 && g_layer.pushed.size() == 3 && static_cast<size_t>(g_layer.pops) == g_layer.pushed.size(),
          "playerbars edits: every translation is popped (%zu pushed, %d popped)", g_layer.pushed.size(), g_layer.pops);
    CHECK(near(g_layer.pushed[0][2], 98.4f) && g_layer.pushed[0][1] == 0,
          "playerbars edits: the status list moved 98.4 units down, to the food column's bottom");
    // the game's colour block, with the player's fill and the end that follows it: a private copy, the bundle untouched
    CHECK(g_seen[0].private_style && !g_seen[1].private_style && !g_seen[2].private_style, "playerbars edits: only health has a private style");
    uint32_t fill, fill_end, empty;
    float fill_intensity, end_intensity;
    std::memcpy(&fill, g_seen[0].style + 16, 4);
    std::memcpy(&fill_intensity, g_seen[0].style + 20, 4);
    std::memcpy(&fill_end, g_seen[0].style + 24, 4);
    std::memcpy(&end_intensity, g_seen[0].style + 28, 4);
    std::memcpy(&empty, g_seen[0].style + 8, 4);
    CHECK(fill == 0xffa04020u && fill_intensity == 1.5f && fill_end == 0xffc68c79u && end_intensity == 1.75f && empty == 0xff303030u,
          "playerbars edits: health's fill 0xffa04020 (the game's alpha and intensity), its end lightened, the rest the game's (%08x %08x)", fill, fill_end);
    CHECK(g_style_writes == 0, "playerbars edits: the UI bundle is never written");
    CHECK(g_panel_out != g_panel_in, "playerbars edits: the panel's tint was replaced");
    uint32_t panel_abgr;
    float panel_intensity;
    std::memcpy(&panel_abgr, &g_panel_out, 4);
    std::memcpy(&panel_intensity, reinterpret_cast<const uint8_t*>(&g_panel_out) + 4, 4);
    CHECK(panel_abgr == 0xff996633u && panel_intensity == 1.0f, "playerbars edits: the panel is 0x336699 with the game's alpha and intensity (%08x)", panel_abgr);

    // frame 2: stacked from the first frame's rectangles; mana is hidden, so stamina closes up under health
    run_frame();
    CHECK(g_seen[2].depth == 1 && near(g_seen[2].top[1], 0) && near(g_seen[2].top[2], -24.0f), "playerbars edits: stamina closes up under health (dy %g)", g_seen[2].top[2]);
    CHECK(g_layer.count() == 0 && g_layer.pushed.size() == 4 && static_cast<size_t>(g_layer.pops) == 7, "playerbars edits: four translations in the frame, all popped");
    T->copy(rows, 4, &n, &fr);
    CHECK(rows[KILN_UI_PLAYERBAR_HEALTH].flags & KILN_UI_PLAYERBAR_SNAP_VISIBLE, "playerbars edits: health is reported");
    CHECK(near(rows[KILN_UI_PLAYERBAR_HEALTH].canvas_x, 54.4f) && near(rows[KILN_UI_PLAYERBAR_HEALTH].canvas_y, 43.4f) &&
              near(rows[KILN_UI_PLAYERBAR_HEALTH].canvas_w, 320.0f),
          "playerbars edits: health's reported rectangle is where it is drawn (%g, %g)", rows[0].canvas_x, rows[0].canvas_y);
    CHECK(!(rows[KILN_UI_PLAYERBAR_MANA].flags & KILN_UI_PLAYERBAR_SNAP_VISIBLE), "playerbars edits: a hidden bar is not reported as visible");
    CHECK(near(rows[KILN_UI_PLAYERBAR_STAMINA].canvas_y, 57.4f), "playerbars edits: stamina is reported in its new place (%g)", rows[2].canvas_y);

    // a second owner: Kiln's own word (owner 0) wins where it has the field, the mod's stands where Kiln said nothing
    KilnUiPlayerBarEdit mod[1]{};
    mod[0].bar = KILN_UI_PLAYERBAR_HEALTH;
    mod[0].dx = 200.0f;
    mod[0].flags = KILN_UI_PLAYERBAR_EDIT_PLACE_SET | KILN_UI_PLAYERBAR_EDIT_HEAL_SET;
    mod[0].heal = 0x00ff0000u;
    CHECK(T->set_bar_edits(9, mod, 1, nullptr) == KILN_ERR_REVOKED, "playerbars edits: a dead owner is refused");
    CHECK(T->set_bar_edits(5, mod, 1, nullptr) == KILN_OK, "playerbars edits: a mod's set is accepted");
    CHECK(T->prepare(&st) == KILN_OK && ((st.edits >> KILN_UI_PLAYERBARS_EDITS_OWNERS_SHIFT) & KILN_UI_PLAYERBARS_EDITS_OWNERS_MASK) == 2,
          "playerbars edits: status reports two owners with a set (edits %x)", st.edits);
    run_frame();
    uint32_t heal;
    std::memcpy(&heal, g_seen[0].style + 40, 4);
    CHECK(near(g_seen[0].top[1], 30) && heal == 0xff00ff00u, "playerbars edits: owner 0's placement wins, the mod's heal colour stands (x %g, heal %08x)", g_seen[0].top[1], heal);
    T->copy(rows, 4, &n, &fr);
    CHECK((rows[KILN_UI_PLAYERBAR_HEALTH].flags & KILN_UI_PLAYERBAR_SNAP_EDITED) && (rows[KILN_UI_PLAYERBAR_STAMINA].flags & KILN_UI_PLAYERBAR_SNAP_EDITED),
          "playerbars edits: the moved and recoloured bars are EDITED");
    playerbars_owner_retired(5);
    run_frame();
    std::memcpy(&heal, g_seen[0].style + 40, 4);
    CHECK(near(g_seen[0].top[1], 30) && heal == 0xff00c000u, "playerbars edits: when the owner unloads its colour is gone");
    CHECK(T->prepare(&st) == KILN_OK && ((st.edits >> KILN_UI_PLAYERBARS_EDITS_OWNERS_SHIFT) & KILN_UI_PLAYERBARS_EDITS_OWNERS_MASK) == 1, "playerbars edits: one owner left");
    CHECK(T->set_bar_edits(5, mod, 1, nullptr) == KILN_OK && T->set_bar_edits(0, nullptr, 0, nullptr) == KILN_OK, "playerbars edits: Kiln drops its own set");
    run_frame();
    CHECK(near(g_seen[0].top[1], 200), "playerbars edits: the mod's placement takes over when Kiln clears its own (x %g)", g_seen[0].top[1]);
    T->copy(rows, 4, &n, &fr);
    CHECK(!(rows[KILN_UI_PLAYERBAR_MANA].flags & KILN_UI_PLAYERBAR_SNAP_EDITED), "playerbars edits: a bar nobody edited is not EDITED");
    playerbars_owner_retired(5);

    // clearing: the next frame is the game's own
    CHECK(T->set_bar_edits(0, nullptr, 0, nullptr) == KILN_OK, "playerbars edits: edits cleared");
    run_frame();
    CHECK(g_layer.pushed.empty() && !g_seen[0].private_style && g_panel_out == g_panel_in && g_seen[0].depth == 0,
          "playerbars edits: with no edits the frame is the game's own");

    // a shield on the health bar and a colour edit: one private copy of the style carries both (the shield's colour in the heal slot)
    CHECK(T->set_bar_edits(0, e, 2, &lay) == KILN_OK, "playerbars edits: edits set for the shield");
    const float whole = 1.0f, half = 0.5f;
    std::memcpy(g_bars[0] + 4, &whole, 4);   // the bar's full width, in fill units
    std::memcpy(g_bars[0] + 0x34, &half, 4);  // half full
    CHECK(T->set_own_shield(10, 0xf4eedcff) == KILN_OK, "playerbars edits: the shield is accepted");
    run_frame();
    uint32_t shield_abgr;
    float shield_strength;
    std::memcpy(&fill, g_seen[0].style + 16, 4);
    std::memcpy(&shield_abgr, g_seen[0].style + 40, 4);
    std::memcpy(&shield_strength, g_seen[0].style + 44, 4);
    CHECK(g_seen[0].private_style && fill == 0xffa04020u && shield_abgr == 0xffdceef4u && shield_strength == 1.0f,
          "playerbars edits: the health style is one private copy with the player's fill and the shield's colour (%08x, %08x)", fill, shield_abgr);
    CHECK(g_style_writes == 0, "playerbars edits: the shield and the edit leave the UI bundle alone");
    // a failed shield bar write must not clobber the player's edited heal colour on the shared private copy
    KilnUiPlayerBarEdit heal_edit{};
    heal_edit.bar = KILN_UI_PLAYERBAR_HEALTH;
    heal_edit.flags = KILN_UI_PLAYERBAR_EDIT_FILL_SET | KILN_UI_PLAYERBAR_EDIT_HEAL_SET;
    heal_edit.fill = 0x2040a000u;
    heal_edit.heal = 0x10e030ffu;
    CHECK(T->set_bar_edits(0, &heal_edit, 1, nullptr) == KILN_OK, "playerbars edits: heal colour set for shield rollback check");
    const auto saved_write = kiln::uivalues::env().write;
    kiln::uivalues::env().write = [](uintptr_t dst, const void* src, size_t n) {
        if (dst == reinterpret_cast<uintptr_t>(g_bars[0] + 0xd5)) return false;  // bar_rising write fails
        if (dst < 0x10000 || dst - reinterpret_cast<uintptr_t>(g_bundle) < sizeof g_bundle) return false;
        std::memcpy(reinterpret_cast<void*>(dst), src, n);
        return true;
    };
    run_frame();
    kiln::uivalues::env().write = saved_write;
    std::memcpy(&heal, g_seen[0].style + 40, 4);
    CHECK(g_seen[0].private_style && heal == 0xff30e010u,
          "playerbars edits: failed shield write keeps the player's edited heal colour (%08x)", heal);
    T->set_own_shield(0, 0);

    // the status list's close never comes: dropped at the frame's end, moving turns off, colours and the panel go on
    CHECK(T->set_bar_edits(0, e, 2, &lay) == KILN_OK, "playerbars edits: edits set again");
    g_list_closes = false;
    run_frame();
    CHECK(g_layer.pushed.size() >= 1 && g_layer.count() != 0, "playerbars edits: the unclosed status list's translation is left on the stack, not popped by guesswork");
    g_layer.set_count(0);  // (the game's own frame end resets the stack)
    g_list_closes = true;
    g_layer.pushed.clear();
    run_frame();
    CHECK(g_layer.pushed.empty() && g_seen[0].private_style && g_panel_out != g_panel_in,
          "playerbars edits: after the lost close nothing is moved but the colours and the panel's tint go on");
    CHECK(T->prepare(&st) == KILN_OK && (st.edits & KILN_UI_PLAYERBARS_EDITS_BARS) && (st.edits & KILN_UI_PLAYERBARS_EDITS_PANEL),
          "playerbars edits: both kinds still reported");
    CHECK(g_style_writes == 0, "playerbars edits: the UI bundle was never written");

    // the panel's call does not resolve on this build (its feature is off): the bars still work, and status.reason says why
    playerbars_reset_for_tests();
    g_panel_feature = false;
    log.features.erase("ui.player_bar_panel");
    CHECK(T->set_bar_edits(0, e, 2, &lay) == KILN_OK, "playerbars edits: set_bar_edits works with the panel's feature off");
    CHECK(T->prepare(&st) == KILN_OK && st.edits == ((1u << KILN_UI_PLAYERBARS_EDITS_OWNERS_SHIFT) | KILN_UI_PLAYERBARS_EDITS_BARS) &&
              std::string(st.reason).find("ui.player_bar_panel is off") != std::string::npos,
          "playerbars edits: only the bars are on, and status.reason names the panel (edits %x, reason '%s')", st.edits, st.reason);

    // ui.game_hud_scale off (transform calls unavailable): EDITS_BARS is cleanly refused with reason, EDITS_PANEL still works
    playerbars_reset_for_tests();
    g_panel_feature = true;
    log.features.insert("ui.player_bar_panel");
    log.features.erase("ui.game_hud_scale");
    CHECK(T->set_bar_edits(0, e, 2, &lay) == KILN_OK, "playerbars edits: set_bar_edits keeps panel on when ui.game_hud_scale is off");
    CHECK(T->prepare(&st) == KILN_OK && st.edits == ((1u << KILN_UI_PLAYERBARS_EDITS_OWNERS_SHIFT) | KILN_UI_PLAYERBARS_EDITS_PANEL) &&
              std::string(st.reason).find("ui.player_bar_edits is off") != std::string::npos,
          "playerbars edits: bars refused cleanly without ui.game_hud_scale while panel stays on (edits %x, reason '%s')", st.edits, st.reason);
    g_open = log.entry_for(kOpen);
    g_close = log.entry_for(kClose);
    g_bar = log.entry_for(kBar);
    g_panel = log.tap_for(kPanel);
    frame = log.entry_for(kFrame);
    run_frame();
    CHECK(g_layer.pushed.empty() && g_panel_out != g_panel_in,
          "playerbars edits: panel tint still works when ui.game_hud_scale is off");

    // a runtime HUD memory read fault turns edits off, reports the reason in status.reason, and refuses further edits (clear still OK)
    log.features.insert("ui.game_hud_scale");
    playerbars_reset_for_tests();
    CHECK(T->set_bar_edits(0, e, 2, &lay) == KILN_OK, "playerbars edits: installed for memory-fault test");
    g_open = log.entry_for(kOpen);
    g_close = log.entry_for(kClose);
    g_bar = log.entry_for(kBar);
    g_panel = log.tap_for(kPanel);
    frame = log.entry_for(kFrame);
    const auto saved_read = kiln::uivalues::env().read;
    kiln::uivalues::env().read = [](void* dst, uintptr_t src, size_t n) {
        if (src == reinterpret_cast<uintptr_t>(g_bundle) + static_cast<uintptr_t>(kStyles[0])) return false;
        if (src < 0x10000) return false;
        std::memcpy(dst, reinterpret_cast<const void*>(src), n);
        return true;
    };
    run_frame();
    kiln::uivalues::env().read = saved_read;
    CHECK(T->prepare(&st) == KILN_OK && (st.edits & 0xffu) == 0 &&
              std::string(st.reason).find("HUD memory failed") != std::string::npos,
          "playerbars edits: memory fault turns edits off and explains why in status.reason (edits %x, reason '%s')", st.edits, st.reason);
    CHECK(T->set_bar_edits(0, e, 2, &lay) == KILN_ERR_UNAVAILABLE,
          "playerbars edits: set_bar_edits returns UNAVAILABLE after a memory fault");
    CHECK(T->set_bar_edits(0, nullptr, 0, nullptr) == KILN_OK,
          "playerbars edits: clearing still succeeds after a memory fault");

    playerbars_reset_for_tests();
    (void)push_fake;
    (void)pop_fake;
    gf::bind(nullptr);
}

}  // namespace

int main() {
    test_exact_4_consumer_order_and_revocation();
    real_e2e::run();
    test_preview_taps_and_isolation();
    test_enemybars_and_damagenumbers_gf();
    test_playerbars_gf();
    test_playerbars_edits_gf();
    test_tints_lazy_sub_and_noop_skip_gf();
    test_tints_add_remove_threads_gf();
    std::printf("game_functions_pilot_test: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}

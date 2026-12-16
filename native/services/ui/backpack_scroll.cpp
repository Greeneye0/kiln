// SPDX-License-Identifier: MIT
// gate: binder localRender (kiln.ui's own drawing and the game client's window, UI, render and upscaler memory it
// hooks or reads: the client-owned kind localRender, schema/registry/localRender.json (outlines, the overlay, Kiln's
// menu lines, backpack scrolling; nothing of it reaches another player); DESIGN 8.1 G15)
// gate: raw-function resolves non-function global data pointer ui/UiApp via api->symbol; all UI functions and mid-hooks use kiln::gate::functions
// kiln.ui: native Backpack grid scrolling and >128 slot vector growth (kiln#206, contributed by sdfox945;
// backpack_scroll.h has the portable logic, docs/kiln/ui.md and docs/re/game-ui.md the details).
// Feature ui.backpack_scroll (sigdb/symbols/client.d/backpack-scroll.json).
//
// Hooks on the UI thread:
//  - ui/BackpackLocalModelFill: before player_ui fills the local player's fresh inventory model, equips its two
//    128-item inline vectors (generic slot indices and item views) with Kiln's bounded tagged allocator so the game's
//    own resize and frame-teardown paths can grow and free them past 128 items. Vanilla inventories (<=128) stay inline
//    and never allocate.
//  - ui/BackpackCollectSlots, ui/BackpackChestCollectSlots, ui/EntityChestFactoryCollectSlots,
//    ui/EntityChestStorageCollectSlots: before BackpackTab, ChestBackpackPane, or EntityChestWindow filters the
//    model's indices into a 128-item stack vector, equips that stack vector with the same bounded allocator only when
//    the model holds >128 generic indices.
//  - ui/BackpackGridDrawCall / ui/BackpackGridAfterDraw: bracket the grid-draw call inside BackpackTab (also shared by
//    InGameMenu, NpcCrafting, StationBasedCrafting).
//  - ui/BackpackChestContainerCall / ui/BackpackChestContainerReturn and ui/BackpackChestGridDrawCall /
//    ui/BackpackChestGridAfterDraw: track ChestBackpackPane's backpack container root node around GridContainerDraw so
//    StorageChest, CommerceProductChest, and FactoryCrafting wrap ONLY the left Backpack grid, never ChestRightPane.
//  - ui/ScrollInputEval: on dual-pane transfer screens when mouse input is active, passes a local stack copy of
//    ScrollParams with useGlobalFocus cleared (and gamepad/right-stick hotkey bits cleared) so ScrollLayoutSpeed runs
//    the game's own hover + clip + z-order occlusion check on each pane's outer node instead of the shared fullscreen
//    layer root. Keyboard-only scrollers, focus-follow, and scrollbar dragging pass through untouched; in gamepad mode
//    only the right-stick keys of the pane without the selector are taken out (kiln#258, below).
//  - ui/ScrollLayoutInputTarget / ui/ScrollLayoutWheelTarget: isolate the fallback ScrollLayoutEnd direct-wheel and
//    Backpack Right-Stick targets when a scroll layout does not use external ScrollLayoutSetSpeed input.
//  - ui/BackpackGridItemSlotCall (kiln#258, based on sdfox945's prototype; feature ui.backpack_chest_viewport):
//    BackpackGridDraw's call of ItemSlot per cell. In the wrapped chest backpack pane past 128 slots a cell outside the
//    viewport (and its one-row margins) takes ItemSlot's sized placeholder path, so a transfer window with a 152-slot
//    backpack and a large chest keeps its split dialog and lower cells clickable; the selected cell stays a full slot,
//    and in mouse mode the pane's view uses local focus. The cells also say whether the selector is in the backpack
//    pane: in gamepad mode ScrollInputEval then gives the right stick only to the pane with the selector.
//  When the slot grid exceeds the available height (leaving room for action bars/hints), Kiln wraps it in the game's
//  own scroll view with a fixed viewport height, native scrollbar styling, global focus-follow (controller/keyboard)
//  and wheel/thumb scrolling, with content-drag and consumeInput off so native slot drag-and-drop stays with the game.
//  Vanilla backpacks and action-bar groups are left untouched.
//
// Modular switch: on by default when ui.backpack_scroll resolves; kiln.json "ui": {"backpackScroll": false} or
// KILN_BACKPACK_SCROLL=0 turns it off (KILN_BACKPACK_SCROLL=0/1 wins over kiln.json).
// Crash guard: kiln/state/backpack-scroll.trying / .off / .gave-up (same trial/idle/world-stop/exit contract as
// menu_scroll.cpp).
#include <windows.h>
#include <malloc.h>

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>
#include <type_traits>
#include <utility>

#include "backpack_scroll.h"
#include "chat_setting.h"
#include "game_functions/ui.g.h"
#include "kiln_game_enum.hpp"
#include "services/kiln_caps.h"
#include "theme.h"
#include "ui.h"

namespace kui {
namespace {

// Storage the game's scroll calls fill (UI thread only; one Backpack grid at a time), checked to fit at install.
constexpr size_t kLayoutRoom = 0x800;   // kiln-game-value: sigdb ui/scroll.layout_tail (checked to fit at install)
constexpr size_t kParamsRoom = 0x200;   // kiln-game-value: sigdb ui/params.tail (checked to fit at install)
constexpr size_t kBarRoom = 0x100;      // kiln-game-value: sigdb ui/list.bar_copy_tail (checked to fit at install)
constexpr size_t kBuilderRoom = 0x80;   // kiln-game-value: sigdb ui/frame.tail (checked to fit at install)

// Top-left ({Start=1, Start=1}) node alignment for the scroll view's inner vertical stack.
constexpr uint16_t kInnerAlign = 0x0101;  // kiln-game-value: kept: UI node alignment {Start=1, Start=1} for scroll VStack (kiln#206, verified on client 27093864)
constexpr uintptr_t kMinUserAddr = 0x10000;  // kiln-game-value: not a game value: Win64 null-guard page floor (same as ui.cpp rd())

// Process-lifetime trivially-destructible allocator runtime: remains valid across mid-session turn-off, world switches,
// and process-exit static teardown so any armed vector still grows (bounded) and frees cleanly.
struct AllocatorRuntime {
    void* table[backpack_scroll::kAllocTableSlots]{};
    struct alignas(16) Obj {
        void** table;
    } obj{table};
    std::atomic<size_t> max_bytes{0};
    std::atomic<size_t> min_align{0};
    backpack_scroll::AllocatorStats stats{};
} g_alloc;
static_assert(std::is_trivially_destructible_v<AllocatorRuntime>);

struct BackpackSubs {
    kiln::gate::functions::Subscription close;
    kiln::gate::functions::Subscription open;
    kiln::gate::functions::Subscription chest_close;
    kiln::gate::functions::Subscription chest_open;
    kiln::gate::functions::Subscription chest_container_return;
    kiln::gate::functions::Subscription chest_container_call;
    kiln::gate::functions::Subscription scroll_wheel_target;
    kiln::gate::functions::Subscription scroll_input_target;
    kiln::gate::functions::Subscription collect;
    kiln::gate::functions::Subscription chest_collect;
    kiln::gate::functions::Subscription factory_collect;
    kiln::gate::functions::Subscription storage_collect;
    kiln::gate::functions::Subscription storage_size;
    kiln::gate::functions::Subscription scroll_input_eval;
    kiln::gate::functions::Subscription model;
    kiln::gate::functions::Subscription item_slot;  // kiln#258: ui.backpack_chest_viewport (installed last, alone)

    // Tear down in exact reverse install order (upstream/open hooks first, close/downstream hooks last).
    void reset() noexcept {
        item_slot.reset();
        model.reset();
        scroll_input_eval.reset();
        storage_size.reset();
        storage_collect.reset();
        factory_collect.reset();
        chest_collect.reset();
        collect.reset();
        scroll_input_target.reset();
        scroll_wheel_target.reset();
        chest_container_call.reset();
        chest_container_return.reset();
        chest_open.reset();
        chest_close.reset();
        open.reset();
        close.reset();
    }
};
BackpackSubs& bp_subs() {
    static auto* s = new BackpackSubs;  // never destroyed: static dtors must not call into kiln-core at process exit
    return *s;
}
const KilnGateFunctionsApi* bp_gf_api() noexcept {
    if (const auto* t = kiln::gate::functions::bound()) return t;
    if (g_api && g_api->size >= offsetof(KilnApi, service) + sizeof(g_api->service) && g_api->service) {
        return kiln::gate::functions::bind_from(g_api);
    }
    return nullptr;
}

struct BackpackState {
    uintptr_t ui_app = 0;
    int64_t ui_config = 0;
    void* state_nop = nullptr;

    menu_scroll::ParamsLayout params_layout{};
    menu_scroll::FrameLayout frame{};
    backpack_scroll::Layout layout{};
    backpack_scroll::BackpackScreens screens{};
    std::atomic<bool> screens_read{false};

    std::atomic<bool> on{false};
    bool broken = false;
    menu_scroll::Pair pair{};
    menu_scroll::Nest nest{};
    void* chest_root_node = nullptr;
    uintptr_t active_chest_layout = 0;
    bool chest_wrapped_frame = false;
    bool storage_capped_frame = false;

    // Tagged allocator pointer handed to fresh vectors (points into trivially-destructible g_alloc).
    uintptr_t tagged_allocator = 0;

    // kiln#258 (ui.backpack_chest_viewport; UI thread): the wrapped chest backpack grid's viewport while it draws, the
    // outer nodes of this frame's backpack and storage scroll views, and whether the pane context's selected slot was
    // one of the backpack's cells (this frame, and the last frame's for the stick)
    backpack_scroll::ViewportLayout viewport_layout{};
    bool viewport_on = false;
    backpack_scroll::ChestViewport viewport{};
    void* chest_outer = nullptr;
    void* storage_outer = nullptr;
    bool selector_bp_frame = false;
    bool selector_in_backpack = false;
    int64_t selected_cell_frame = -1;  // the selected backpack cell's index this frame, and the last frame's
    int64_t selected_cell = -1;
    bool viewport_logged = false;

    // Scroll layout scratch storage (UI thread only).
    alignas(16) uint8_t scroll_layout[kLayoutRoom]{};
    alignas(16) uint8_t scroll_params[kParamsRoom]{};
    alignas(16) uint8_t scroll_inner[kBuilderRoom]{};
    alignas(16) uint8_t scroll_bar[kBarRoom]{};
    float* state = nullptr;
    float last_offset = 0.0f;
    unsigned offset_lines = 0;
    bool begin_logged = false;
    bool chest_begin_logged = false;
    bool storage_size_logged = false;
    bool inventory_logged = false;

    // Crash guard (UI thread, world-destroying thread and exit call share under guard_mu).
    std::mutex guard_mu;
    menu_scroll::Guard guard{};
    std::atomic<bool> guard_active{false};  // fast-bail for backpack_scroll_after_frame when guard is idle
    std::atomic<bool> clear_marker{false};
    uint32_t clear_retry = 0;
    std::wstring trying, off, gave_up;
    std::string trying_u8, off_u8;
} g_bp;

// ---- bounded allocator vtable (process lifetime, same tagged interface as worldtables/preview.cpp) ----
void* __fastcall alloc_fn(void*, size_t bytes, size_t alignment, uintptr_t, uint8_t) {
    return backpack_scroll::bounded_alloc(bytes, alignment, g_alloc.max_bytes.load(std::memory_order_acquire),
                                          g_alloc.min_align.load(std::memory_order_acquire), &g_alloc.stats,
                                          [](size_t n, size_t a) { return _aligned_malloc(n, a); });
}
void __fastcall free_fn(void*, void* data, uintptr_t) {
    backpack_scroll::bounded_free(data, &g_alloc.stats, [](void* p) { _aligned_free(p); });
}
void* __fastcall none_fn(void*) { return nullptr; }

// ---- helpers ----
std::wstring widen(const std::string& s) {
    if (s.empty()) return {};
    const int n = MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), nullptr, 0);
    std::wstring w(static_cast<size_t>(n), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), w.data(), n);
    return w;
}

menu_scroll::File read_file(const std::wstring& path, std::string& out) {
    out.clear();
    HANDLE h = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, 0, nullptr);
    if (h == INVALID_HANDLE_VALUE) {
        const DWORD e = GetLastError();
        return e == ERROR_FILE_NOT_FOUND || e == ERROR_PATH_NOT_FOUND ? menu_scroll::File::absent
                                                                      : menu_scroll::File::unreadable;
    }
    char buf[512];
    DWORD n = 0;
    const bool ok = ReadFile(h, buf, sizeof buf, &n, nullptr);
    if (ok) out.assign(buf, n);
    CloseHandle(h);
    return ok ? menu_scroll::File::read : menu_scroll::File::unreadable;
}

bool write_file(const std::wstring& path, const std::string& text) {
    HANDLE h = CreateFileW(path.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_FLAG_WRITE_THROUGH, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    DWORD n = 0;
    const bool ok = WriteFile(h, text.data(), static_cast<DWORD>(text.size()), &n, nullptr) && n == text.size() &&
                    FlushFileBuffers(h);
    CloseHandle(h);
    return ok;
}

void report(uint32_t state, uint32_t reason, const char* text) {
    const auto* caps = static_cast<const KilnCapsApi*>(
        g_api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, 1));
    if (!caps || !caps->report) return;
    static const char kRow[] = "ui.backpack_scroll";
    caps->report(g_owner, KilnStr{kRow, sizeof(kRow) - 1}, state, reason, KilnStr{text, std::strlen(text)});
}

void turn_off(const char* why) {
    if (!g_bp.on.exchange(false, std::memory_order_acq_rel)) return;
    logf(KILN_LOG_WARN, "ui: native backpack scrolling turned off in this game: %s", why);
    report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
}

void say_on_disk(const char* what) noexcept {
    try {
        if (g_bp.gave_up.empty()) return;
        HANDLE h = CreateFileW(g_bp.gave_up.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_FLAG_WRITE_THROUGH, nullptr);
        if (h == INVALID_HANDLE_VALUE) return;
        static const char kHead[] = "Kiln ended the game on purpose: native backpack scrolling ";
        static const char kTail[] = " and the game's UI layout could not be put back in order. Backpack scrolling stays off "
                                    "from the next start (backpack-scroll.off).\r\n";
        DWORD n = 0;
        WriteFile(h, kHead, sizeof kHead - 1, &n, nullptr);
        WriteFile(h, what, static_cast<DWORD>(std::strlen(what)), &n, nullptr);
        WriteFile(h, kTail, sizeof kTail - 1, &n, nullptr);
        FlushFileBuffers(h);
        CloseHandle(h);
    } catch (...) {
    }
}

void say_in_log(const char* what) noexcept {
    try {
        logf(KILN_LOG_ERROR, "ui: native backpack scrolling %s and the game's UI layout cannot be put back in order: "
                             "the game ends now; backpack scrolling stays off on the next start (kiln/state/backpack-scroll.off)",
             what);
        Sleep(250);
    } catch (...) {
    }
}

[[noreturn]] void give_up(const char* what) noexcept {
    say_on_disk(what);
    say_in_log(what);
    __fastfail(7);
}

bool write_marker() {
    KilnBuildInfo bi{};
    bi.size = sizeof bi;
    std::string kiln = "?", build = "?";
    if (g_api->build_info(&bi) == KILN_OK) {
        build = bi.exe_sha256;
        if (bi.kiln_version.ptr) kiln.assign(bi.kiln_version.ptr, bi.kiln_version.len);
    }
    return write_file(g_bp.trying, menu_scroll::marker_text(kiln, build));
}

bool arm_guard() {
    std::lock_guard lk(g_bp.guard_mu);
    const bool need_write = menu_scroll::guard_begin(g_bp.guard, menu_scroll::Try::wrap);
    if (g_bp.guard.busy || g_bp.guard.on_disk) g_bp.guard_active.store(true, std::memory_order_release);
    if (!need_write) return true;
    g_bp.clear_marker = false;
    g_bp.clear_retry = 0;
    if (write_marker()) return true;
    g_bp.guard.on_disk = false;
    g_bp.guard.busy = false;
    return false;
}

void clear_marker(const char* why) {
    const bool deleted = DeleteFileW(g_bp.trying.c_str());
    const DWORD error = deleted ? 0 : GetLastError();
    const bool gone = deleted || error == ERROR_FILE_NOT_FOUND || error == ERROR_PATH_NOT_FOUND;
    g_bp.clear_marker = !gone;
    g_bp.clear_retry = gone ? 0 : menu_scroll::kIdleFrames;
    if (gone) logf(KILN_LOG_INFO, "ui: backpack scrolling's crash guard is cleared: %s", why);
}

void* node_of(const uint8_t* builder) {
    void* p = nullptr;
    std::memcpy(&p, builder + g_bp.frame.node, sizeof p);
    return p;
}

uint64_t pack_f32(float a, float b) {
    uint64_t v = 0;
    std::memcpy(&v, &a, 4);
    std::memcpy(reinterpret_cast<uint8_t*>(&v) + 4, &b, 4);
    return v;
}

// ---- guarded game-memory helpers (no C++ objects with destructors inside __try) ----
__declspec(noinline) bool seh_arm_model_vectors(uintptr_t model_ptr) {
    if (model_ptr < kMinUserAddr) return false;
    __try {
        auto* base = reinterpret_cast<uint8_t*>(model_ptr);
        backpack_scroll::arm_vector(base + g_bp.layout.model_indices, g_bp.layout, g_bp.tagged_allocator);
        backpack_scroll::arm_vector(base + g_bp.layout.model_views, g_bp.layout, g_bp.tagged_allocator);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

__declspec(noinline) bool seh_arm_collection_vector(uintptr_t model_ptr, uintptr_t out_vec_ptr) {
    if (model_ptr < kMinUserAddr || out_vec_ptr < kMinUserAddr) return false;
    __try {
        const auto* model = reinterpret_cast<const uint8_t*>(model_ptr);
        const uint64_t count = backpack_scroll::read_u64(model + g_bp.layout.model_indices + g_bp.layout.vec_count);
        if (backpack_scroll::wants_collection_growth(count, g_bp.layout))
            backpack_scroll::arm_vector(reinterpret_cast<uint8_t*>(out_vec_ptr), g_bp.layout, g_bp.tagged_allocator);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

struct GridInputs {
    uint8_t group_kind = 0;
    uint8_t columns = 0;
    uint64_t slots = 0;
    float cell_size = 0.0f;
    void* root_node = nullptr;
    void* grid_node = nullptr;
    const uint8_t* config = nullptr;
    bool have_model_counts = false;
    uint64_t model_indices = 0;
    uint64_t model_views = 0;
};

__declspec(noinline) bool seh_read_ptr(uintptr_t base, size_t offset, void** out) {
    if (base < kMinUserAddr) return false;
    __try {
        std::memcpy(out, reinterpret_cast<const uint8_t*>(base) + offset, sizeof *out);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void copy_group_fields(const uint8_t* group, GridInputs* out) {
    out->group_kind = group[g_bp.layout.group_kind];
    out->columns = group[g_bp.layout.group_columns];
    std::memcpy(&out->slots, group + g_bp.layout.group_slots, sizeof out->slots);
    std::memcpy(&out->cell_size, group + g_bp.layout.group_cell_size, sizeof out->cell_size);
}

__declspec(noinline) bool seh_read_grid_inputs(uintptr_t root_frame_ptr, size_t root_off, void* preset_root,
                                               uintptr_t grid_frame_ptr, size_t grid_off, uintptr_t group_ptr,
                                               uintptr_t model_ptr, bool want_model_counts, GridInputs* out) {
    if (grid_frame_ptr < kMinUserAddr || group_ptr < kMinUserAddr) return false;
    if (!preset_root && root_frame_ptr < kMinUserAddr) return false;
    __try {
        copy_group_fields(reinterpret_cast<const uint8_t*>(group_ptr), out);
        if (preset_root) {
            out->root_node = preset_root;
        } else {
            const auto* rf = reinterpret_cast<const uint8_t*>(root_frame_ptr);
            std::memcpy(&out->root_node, rf + root_off, sizeof out->root_node);
        }
        const auto* gf = reinterpret_cast<const uint8_t*>(grid_frame_ptr);
        std::memcpy(&out->grid_node, gf + grid_off, sizeof out->grid_node);
        const auto* app = *reinterpret_cast<const uint8_t* const*>(g_bp.ui_app);
        if (reinterpret_cast<uintptr_t>(app) >= kMinUserAddr)
            out->config = *reinterpret_cast<const uint8_t* const*>(app + g_bp.ui_config);
        if (want_model_counts && model_ptr >= kMinUserAddr) {
            const auto* model = reinterpret_cast<const uint8_t*>(model_ptr);
            out->model_indices = backpack_scroll::read_u64(model + g_bp.layout.model_indices + g_bp.layout.vec_count);
            out->model_views = backpack_scroll::read_u64(model + g_bp.layout.model_views + g_bp.layout.vec_count);
            out->have_model_counts = true;
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

__declspec(noinline) bool seh_read_storage_pane(uintptr_t frame_ptr, GridInputs* out, void** out_node) {
    if (frame_ptr < kMinUserAddr) return false;
    __try {
        const auto* frame = reinterpret_cast<const uint8_t*>(frame_ptr);
        copy_group_fields(frame + g_bp.layout.storage_group, out);
        std::memcpy(out_node, frame + g_bp.layout.storage_layout + g_bp.frame.node, sizeof *out_node);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool seh_fixed_height(void* node, float height) {
    if (reinterpret_cast<uintptr_t>(node) < kMinUserAddr) return false;
    return kiln::gate::functions::ui::nodeFixedHeight::call(bp_gf_api(), g_owner, node, height).ok();
}

__declspec(noinline) bool seh_copy_rect(const float* r, float out[4]) {
    if (reinterpret_cast<uintptr_t>(r) < kMinUserAddr) return false;
    __try {
        for (int i = 0; i < 4; ++i) out[i] = r[i];
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void rect_of(void* node, float out[4]) {
    out[0] = out[1] = out[2] = out[3] = NAN;
    if (reinterpret_cast<uintptr_t>(node) < kMinUserAddr) return;
    const auto res = kiln::gate::functions::ui::nodeRect::call(bp_gf_api(), g_owner, node);
    if (!res.ok() || !res.value) return;
    seh_copy_rect(static_cast<const float*>(res.value), out);
}

__declspec(noinline) bool seh_configure_params(const uint8_t* config) {
    __try {
        backpack_scroll::configure_params(g_bp.scroll_params, g_bp.scroll_bar, config, g_bp.params_layout, g_bp.layout);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

__declspec(noinline) bool seh_zero_float(float* p) {
    if (reinterpret_cast<uintptr_t>(p) < kMinUserAddr) return false;
    __try {
        *p = 0.0f;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

__declspec(noinline) bool seh_node_of(const uint8_t* builder, void** out) {
    __try {
        *out = node_of(builder);
        return *out != nullptr;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *out = nullptr;
        return false;
    }
}

// `local_focus` (kiln#258): the view looks focus up in its own scope, not the UI's global focus. For the chest backpack
// pane past 128 slots in mouse mode (its cells outside the viewport are placeholders, and focus-follow is a controller
// matter): with global focus the pane's offset went back when the pointer crossed from the chest (sdfox945's runs).
bool prepare_scroll(void* grid_node, const uint8_t* config, bool local_focus, float** out_state, bool* out_is_new) {
    namespace gf = kiln::gate::functions;
    const KilnGateFunctionsApi* gf_api = bp_gf_api();
    std::memset(g_bp.scroll_params, 0, sizeof g_bp.scroll_params);
    std::memset(g_bp.scroll_bar, 0, sizeof g_bp.scroll_bar);
    if (!gf::ui::scrollParamsInit::call(gf_api, g_owner, g_bp.scroll_params).ok()) return false;
    if (!gf::ui::scrollbarParamsInit::call(gf_api, g_owner, g_bp.scroll_bar).ok()) return false;
    if (!seh_configure_params(config)) return false;
    if (local_focus) g_bp.scroll_params[g_bp.params_layout.global_focus] = 0;
    const auto st_res = gf::ui::frameState::call(gf_api, g_owner, grid_node, backpack_scroll::kStateHash, sizeof(float),
                                                 g_bp.state_nop, 1);
    if (!st_res.ok() || !st_res.value) return false;
    auto* st = static_cast<float*>(st_res.value);
    const auto new_res = gf::ui::stateIsNew::call(gf_api, g_owner, st);
    if (!new_res.ok()) return false;
    const bool fresh = new_res.value;
    if (fresh && !seh_zero_float(st)) return false;
    *out_state = st;
    if (out_is_new) *out_is_new = fresh;
    return true;
}

bool style_outer(float height) {
    namespace gf = kiln::gate::functions;
    const KilnGateFunctionsApi* gf_api = bp_gf_api();
    const auto sp_res = gf::ui::scrollLayoutSpeed::call(gf_api, g_owner, g_bp.scroll_layout);
    if (!sp_res.ok() || !gf::ui::scrollLayoutSetSpeed::call(gf_api, g_owner, g_bp.scroll_layout, sp_res.value).ok())
        return false;
    void* outer = nullptr;
    if (!seh_node_of(g_bp.scroll_layout, &outer)) return false;
    return gf::ui::nodeSize::call(gf_api, g_owner, outer, pack_f32(1.0f, 0.0f)).ok() &&
           gf::ui::nodeFixedHeight::call(gf_api, g_owner, outer, height).ok();
}

bool style_inner() {
    namespace gf = kiln::gate::functions;
    const KilnGateFunctionsApi* gf_api = bp_gf_api();
    void* inner = nullptr;
    if (!seh_node_of(g_bp.scroll_inner, &inner)) return false;
    return gf::ui::nodeAlign::call(gf_api, g_owner, inner, &kInnerAlign).ok() &&
           gf::ui::nodeSize::call(gf_api, g_owner, inner, pack_f32(1.0f, 0.0f)).ok();
}

__declspec(noinline) bool seh_read_float(const float* p, float* out) {
    if (reinterpret_cast<uintptr_t>(p) < kMinUserAddr) return false;
    __try {
        *out = *p;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

__declspec(noinline) bool seh_read_ui_app(void** out) {
    if (g_bp.ui_app < kMinUserAddr) return false;
    __try {
        *out = *reinterpret_cast<void* const*>(g_bp.ui_app);
        return reinterpret_cast<uintptr_t>(*out) >= kMinUserAddr;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool seh_gamepad_active(bool* out) {
    void* app = nullptr;
    if (!seh_read_ui_app(&app)) return false;
    const auto res = kiln::gate::functions::ui::scrollGamepadActive::call(bp_gf_api(), g_owner, app);
    if (!res.ok()) return false;
    *out = res.value != 0;
    return true;
}

__declspec(noinline) bool seh_prepare_isolated_scroll_params(const uint8_t* params, uint8_t* local_params,
                                                             size_t local_cap) {
    if (reinterpret_cast<uintptr_t>(params) < kMinUserAddr) return false;
    __try {
        return backpack_scroll::prepare_isolated_scroll_params(params, local_params, local_cap, g_bp.params_layout,
                                                               true, false);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

__declspec(noinline) bool seh_prepare_stick_params(const uint8_t* params, uint8_t* local_params, size_t local_cap) {
    if (reinterpret_cast<uintptr_t>(params) < kMinUserAddr) return false;
    __try {
        return backpack_scroll::prepare_stick_params(params, local_params, local_cap, g_bp.params_layout);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool unwind() {
    namespace gf = kiln::gate::functions;
    const KilnGateFunctionsApi* gf_api = bp_gf_api();
    menu_scroll::Close order[2];
    const int n = menu_scroll::unwind_order(g_bp.nest, order);
    bool ok = true;
    for (int i = 0; i < n && ok; ++i)
        ok = order[i] == menu_scroll::Close::inner ? gf::ui::frameEnd::call(gf_api, g_owner, g_bp.scroll_inner).ok()
                                                   : gf::ui::scrollLayoutEnd::call(gf_api, g_owner, g_bp.scroll_layout).ok();
    g_bp.nest = {};
    g_bp.active_chest_layout = 0;
    return ok;
}

bool ready_for_grid_wrap(bool chest) {
    if (!g_bp.on.load(std::memory_order_acquire) || g_bp.broken) return false;
    if (g_bp.pair.open) {
        g_bp.broken = true;
        turn_off("a backpack grid began before the last one ended");
        return false;
    }
    if (!g_bp.screens_read.load(std::memory_order_acquire)) return false;
    KilnUiScreen screen{};
    screen.size = sizeof screen;
    if (game_screen(&screen) != KILN_OK || screen.ui_state != KILN_UI_STATE_PLAY) return false;
    return chest ? backpack_scroll::is_chest_screen(g_bp.screens, screen.hud_screen)
                 : backpack_scroll::is_tab_screen(g_bp.screens, screen.hud_screen);
}

void wrap_grid_scroll(const GridInputs& in, bool is_chest) {
    if (in.have_model_counts && in.slots >= 88 && !g_bp.inventory_logged) {
        g_bp.inventory_logged = true;
        logf(KILN_LOG_INFO, "ui: backpack model %llu views, %llu inventory indices, %llu grid cells",
             static_cast<unsigned long long>(in.model_views), static_cast<unsigned long long>(in.model_indices),
             static_cast<unsigned long long>(in.slots));
    }
    if (!in.root_node || !in.grid_node || !in.config) return;

    float root_rect[4]{}, grid_rect[4]{};
    backpack_scroll::Viewport vp{};
    if (is_chest) {
        const float canvas_h = scale_now(0.0f, 0.0f, 1.0f).canvas_height;
        vp = backpack_scroll::compute_chest_viewport(g_bp.layout, in.group_kind, in.slots, in.columns, in.cell_size,
                                                     canvas_h, true);
        if (!vp.wrap && (canvas_h <= 0.0f || in.cell_size < backpack_scroll::kMinRowPitch)) {
            rect_of(in.root_node, root_rect);
            rect_of(in.grid_node, grid_rect);
            vp = backpack_scroll::compute_viewport(g_bp.layout, in.group_kind, in.slots, in.columns, root_rect,
                                                   grid_rect);
        }
    } else {
        rect_of(in.root_node, root_rect);
        rect_of(in.grid_node, grid_rect);
        vp = backpack_scroll::compute_viewport(g_bp.layout, in.group_kind, in.slots, in.columns, root_rect, grid_rect);
    }
    if (!vp.wrap) return;

    if (!arm_guard()) {
        g_bp.broken = true;
        turn_off("its crash guard could not write kiln/state/backpack-scroll.trying");
        return;
    }

    // kiln#258: the chest pane past the inline vectors draws only the cells it shows (ui.backpack_chest_viewport)
    const bool viewport = is_chest && g_bp.viewport_on && in.slots > g_bp.layout.inline_cap;
    bool gamepad = false;
    const bool local_focus = viewport && seh_gamepad_active(&gamepad) && !gamepad;
    float* state = nullptr;
    bool state_is_new = false;
    if (!prepare_scroll(in.grid_node, in.config, local_focus, &state, &state_is_new)) {
        g_bp.broken = true;
        turn_off("its game-owned scroll state was unavailable");
        return;
    }
    namespace gf = kiln::gate::functions;
    const KilnGateFunctionsApi* gf_api = bp_gf_api();
    if (state_is_new) g_bp.last_offset = 0.0f;
    g_bp.state = state;
    g_bp.nest = {};
    g_bp.viewport = {};
    if (is_chest) {
        g_bp.chest_wrapped_frame = true;
        g_bp.active_chest_layout = reinterpret_cast<uintptr_t>(g_bp.scroll_layout);
        float offset = 0.0f;
        if (viewport && seh_read_float(state, &offset)) {
            g_bp.viewport = backpack_scroll::chest_viewport(g_bp.layout, in.slots, in.columns, vp, offset);
            g_bp.viewport.selected = g_bp.selected_cell;
        }
    } else {
        g_bp.active_chest_layout = 0;
    }
    std::memset(g_bp.scroll_layout, 0, sizeof g_bp.scroll_layout);
    if (!gf::ui::scrollLayoutBegin::call(gf_api, g_owner, g_bp.scroll_layout, 1, state, nullptr, g_bp.scroll_params).ok())
        give_up("faulted inside the game's scroll begin");
    g_bp.nest.layout = true;
    g_bp.pair.open = true;
    // the backpack view's outer node, as its ScrollLayoutSpeed (in style_outer, next) hands it to ScrollInputEval
    if (is_chest && !seh_node_of(g_bp.scroll_layout, &g_bp.chest_outer)) g_bp.chest_outer = nullptr;

    if (!style_outer(vp.height)) {
        if (!unwind()) give_up("faulted while sizing its scroll view, and so did closing it");
        g_bp.pair.open = false;
        g_bp.broken = true;
        turn_off("sizing its scroll view faulted (closed again in order)");
        return;
    }

    std::memset(g_bp.scroll_inner, 0, sizeof g_bp.scroll_inner);
    if (!gf::ui::vstack::call(gf_api, g_owner, g_bp.scroll_inner, 0.0f).ok())
        give_up("faulted inside the game's scroll content stack");
    g_bp.nest.inner = true;

    if (!style_inner()) {
        if (!unwind()) give_up("faulted while aligning its scroll content, and so did closing it");
        g_bp.pair.open = false;
        g_bp.broken = true;
        turn_off("aligning its scroll content faulted (closed again in order)");
        return;
    }

    if (is_chest && !g_bp.chest_begin_logged) {
        g_bp.chest_begin_logged = true;
        logf(KILN_LOG_INFO, "ui: chest player backpack scroll begins: %llu slots, %.0f rows, cell %.0f, viewport height %.0f",
             static_cast<unsigned long long>(in.slots), vp.rows, vp.row_pitch, vp.height);
    } else if (!is_chest && !g_bp.begin_logged) {
        g_bp.begin_logged = true;
        logf(KILN_LOG_INFO, "ui: backpack scroll begins: %llu slots, %.0f rows, grid %.0fx%.0f, viewport height %.0f",
             static_cast<unsigned long long>(in.slots), vp.rows, grid_rect[2], grid_rect[3], vp.height);
    }
    if (g_bp.viewport.columns && !g_bp.viewport_logged) {
        g_bp.viewport_logged = true;
        logf(KILN_LOG_INFO, "ui: chest backpack pane past %zu slots: the cells outside its viewport draw as the game's sized "
                            "placeholders (%s focus)", g_bp.layout.inline_cap, local_focus ? "local" : "global");
    }
}

// ---- hooks ----
void before_local_inventory_model(const kiln::gate::functions::ui::playerUiUpdate::tap_backpackLocalModelFill::Event& ev) {
    const uintptr_t model = reinterpret_cast<uintptr_t>(ev.inventoryModel);
    if (!g_bp.on.load(std::memory_order_acquire) || g_bp.broken || !model) return;
    seh_arm_model_vectors(model);
}

void before_backpack_collection_impl(const void* model, void* stack_vec) {
    const uintptr_t model_ptr = reinterpret_cast<uintptr_t>(model);
    const uintptr_t out_vec_ptr = reinterpret_cast<uintptr_t>(stack_vec);
    if (!g_bp.on.load(std::memory_order_acquire) || g_bp.broken || !model_ptr || !out_vec_ptr) return;
    seh_arm_collection_vector(model_ptr, out_vec_ptr);
}

void on_backpack_grid(const kiln::gate::functions::ui::backpackScreen::tap_gridDrawCall::Event& ev) {
    if (!ready_for_grid_wrap(false)) return;
    const uintptr_t rbp = reinterpret_cast<uintptr_t>(ev.frameBase);
    const uintptr_t r14 = reinterpret_cast<uintptr_t>(ev.groupDesc);
    const uintptr_t r15 = reinterpret_cast<uintptr_t>(ev.builder);
    if (!rbp || !r14) return;
    GridInputs in{};
    if (!seh_read_grid_inputs(rbp, g_bp.layout.root_node, nullptr, rbp, g_bp.layout.grid_node, r14, r15,
                              !g_bp.inventory_logged, &in))
        return;
    wrap_grid_scroll(in, false);
}

void before_chest_container(const kiln::gate::functions::ui::chestBackpackPane::tap_containerCall::Event& ev) {
    g_bp.chest_root_node = nullptr;
    if (!g_bp.on.load(std::memory_order_acquire) || g_bp.broken || !g_bp.screens_read.load(std::memory_order_acquire))
        return;
    KilnUiScreen screen{};
    screen.size = sizeof screen;
    if (game_screen(&screen) != KILN_OK || screen.ui_state != KILN_UI_STATE_PLAY ||
        !backpack_scroll::is_chest_screen(g_bp.screens, screen.hud_screen))
        return;
    void* root = nullptr;
    if (seh_read_ptr(reinterpret_cast<uintptr_t>(ev.frameBase), g_bp.layout.chest_root_node, &root) &&
        reinterpret_cast<uintptr_t>(root) >= kMinUserAddr)
        g_bp.chest_root_node = root;
}

void after_chest_container(const kiln::gate::functions::ui::chestBackpackPane::tap_containerReturn::Event&) {
    g_bp.chest_root_node = nullptr;
    g_bp.active_chest_layout = 0;
}

void on_chest_backpack_grid(const kiln::gate::functions::ui::gridContainerDraw::tap_gridDrawCall::Event& ev) {
    const uintptr_t rsp = reinterpret_cast<uintptr_t>(ev.stackPtr);
    const uintptr_t rdi = reinterpret_cast<uintptr_t>(ev.groupDesc);
    if (!g_bp.chest_root_node || !ready_for_grid_wrap(true) || !rsp || !rdi) return;
    GridInputs in{};
    if (!seh_read_grid_inputs(0, 0, g_bp.chest_root_node, rsp, g_bp.layout.chest_grid_node, rdi, 0, false, &in))
        return;
    wrap_grid_scroll(in, true);
}

// kiln#258: whether a cell's item view is the pane context's selected slot (ItemSlot writes the focused cell's
// {link, slot} there; both panes of a transfer window share the context). Plain reads, SEH-guarded.
__declspec(noinline) bool seh_cell_selected(const void* context, const void* view, bool* out) {
    if (reinterpret_cast<uintptr_t>(context) < kMinUserAddr || reinterpret_cast<uintptr_t>(view) < kMinUserAddr) return false;
    __try {
        const auto* c = static_cast<const uint8_t*>(context);
        const auto* v = static_cast<const uint8_t*>(view);
        uint32_t link = 0, view_link = 0;
        std::memcpy(&link, c + g_bp.viewport_layout.focus_link, sizeof link);
        std::memcpy(&view_link, v, sizeof view_link);
        *out = link != 0 && link == view_link && c[g_bp.viewport_layout.focus_slot] == v[g_bp.viewport_layout.view_slot];
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

__declspec(noinline) bool seh_clear_draw(void* descriptor) {
    __try {
        static_cast<uint8_t*>(descriptor)[g_bp.viewport_layout.draw] = 0;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// kiln#258 (based on sdfox945's prototype): BackpackGridDraw's call of ItemSlot for one cell. Only the chest backpack
// grid Kiln wrapped (its pair is open, a chest layout is active): notes a selected cell for the stick, and past 128 slots
// a cell outside the viewport and its margins takes the placeholder path (its descriptor's draw byte cleared).
void on_grid_item_slot(const kiln::gate::functions::ui::backpackGridDraw::tap_itemSlotCall::Event& ev) {
    if (!g_bp.viewport_on || !g_bp.on.load(std::memory_order_acquire) || !g_bp.pair.open || !g_bp.active_chest_layout ||
        g_bp.broken)
        return;
    const uintptr_t desc = reinterpret_cast<uintptr_t>(ev.descriptor);
    if (!desc || desc != reinterpret_cast<uintptr_t>(ev.frameBase) + g_bp.viewport_layout.descriptor) return;
    bool selected = false;
    if (!seh_cell_selected(ev.context, ev.itemView, &selected)) return;
    if (selected) {
        g_bp.selector_bp_frame = true;
        g_bp.selected_cell_frame = static_cast<int64_t>(ev.cellIndex);
    }
    if (backpack_scroll::cell_placeholder(g_bp.viewport, ev.cellIndex, selected)) seh_clear_draw(ev.descriptor);
}

void on_scroll_input_target(kiln::gate::functions::ui::scrollLayoutEnd::tap_inputTarget::ModifyEvent& ev) {
    if (!g_bp.on.load(std::memory_order_acquire) || g_bp.broken) return;
    const uintptr_t layout = reinterpret_cast<uintptr_t>(ev.layout);
    if (!g_bp.active_chest_layout || layout != g_bp.active_chest_layout) return;
    if (g_bp.frame.node != sizeof(void*)) return;
    void* outer = nullptr;
    if (seh_read_ptr(layout, g_bp.frame.node, &outer) && reinterpret_cast<uintptr_t>(outer) >= kMinUserAddr)
        ev.inputFrame = ev.layout;
}

void on_scroll_wheel_target(kiln::gate::functions::ui::scrollLayoutEnd::tap_wheelTarget::ModifyEvent& ev) {
    if (!g_bp.on.load(std::memory_order_acquire) || g_bp.broken || !g_bp.screens_read.load(std::memory_order_acquire))
        return;
    KilnUiScreen screen{};
    screen.size = sizeof screen;
    if (game_screen(&screen) != KILN_OK || screen.ui_state != KILN_UI_STATE_PLAY ||
        !backpack_scroll::should_isolate_wheel(g_bp.screens, screen.hud_screen,
                                                g_bp.chest_wrapped_frame || g_bp.storage_capped_frame))
        return;
    void* outer = nullptr;
    if (seh_read_ptr(reinterpret_cast<uintptr_t>(ev.layout), g_bp.frame.node, &outer) &&
        reinterpret_cast<uintptr_t>(outer) >= kMinUserAddr)
        ev.wheelNode = outer;
}

void on_scroll_input_eval(kiln::gate::functions::ui::scrollInputEval::OverrideEvent& ev) {
    if (!g_bp.on.load(std::memory_order_acquire) || g_bp.broken || !g_bp.screens_read.load(std::memory_order_acquire) ||
        reinterpret_cast<uintptr_t>(ev.outerNode) < kMinUserAddr || reinterpret_cast<uintptr_t>(ev.params) < kMinUserAddr) {
        ev.call_original();
        return;
    }
    KilnUiScreen screen{};
    screen.size = sizeof screen;
    if (game_screen(&screen) != KILN_OK || screen.ui_state != KILN_UI_STATE_PLAY ||
        !backpack_scroll::should_isolate_wheel(g_bp.screens, screen.hud_screen,
                                                g_bp.chest_wrapped_frame || g_bp.storage_capped_frame)) {
        ev.call_original();
        return;
    }
    bool gamepad = false;
    alignas(16) uint8_t local_params[kParamsRoom];
    if (!seh_gamepad_active(&gamepad)) {
        ev.call_original();
        return;
    }
    if (gamepad) {
        // kiln#258: the right stick goes to the pane with the selector (the last frame's: the backpack's view evaluates
        // before its cells are drawn); only while Kiln's backpack view is on the window
        const backpack_scroll::StickPane pane = !g_bp.chest_wrapped_frame          ? backpack_scroll::StickPane::other
                                                : ev.outerNode == g_bp.chest_outer   ? backpack_scroll::StickPane::backpack
                                                : ev.outerNode == g_bp.storage_outer ? backpack_scroll::StickPane::storage
                                                                                     : backpack_scroll::StickPane::other;
        if (!g_bp.viewport_on || !backpack_scroll::stick_blocked(pane, g_bp.selector_in_backpack) ||
            !seh_prepare_stick_params(static_cast<const uint8_t*>(ev.params), local_params, sizeof local_params)) {
            ev.call_original();
            return;
        }
    } else if (!seh_prepare_isolated_scroll_params(static_cast<const uint8_t*>(ev.params), local_params, sizeof local_params)) {
        ev.call_original();
        return;
    }
    void* const game_params = ev.params;
    ev.params = local_params;
    ev.call_original();
    ev.params = game_params;  // the frame gets the game's pointer back: no pointer to this stack copy stays behind
}

void on_storage_scroll_size(const kiln::gate::functions::ui::chestRightPane::tap_storageScrollSize::Event& ev) {
    if (!g_bp.on.load(std::memory_order_acquire) || g_bp.broken || !g_bp.screens_read.load(std::memory_order_acquire))
        return;
    KilnUiScreen screen{};
    screen.size = sizeof screen;
    if (game_screen(&screen) != KILN_OK || screen.ui_state != KILN_UI_STATE_PLAY ||
        !backpack_scroll::is_chest_screen(g_bp.screens, screen.hud_screen))
        return;
    GridInputs in{};
    void* node = nullptr;
    if (!seh_read_storage_pane(reinterpret_cast<uintptr_t>(ev.frameBase), &in, &node) || !node) return;
    g_bp.storage_outer = node;  // kiln#258: the storage pane's outer node, as its ScrollLayoutSpeed (next) passes it
    const float canvas_h = scale_now(0.0f, 0.0f, 1.0f).canvas_height;
    const backpack_scroll::Viewport vp =
        backpack_scroll::compute_chest_viewport(g_bp.layout, in.group_kind, in.slots, in.columns, in.cell_size,
                                                canvas_h, false);
    if (!vp.wrap) return;
    if (seh_fixed_height(node, vp.height)) {
        g_bp.storage_capped_frame = true;
        if (!g_bp.storage_size_logged) {
            g_bp.storage_size_logged = true;
            logf(KILN_LOG_INFO, "ui: storage chest viewport capped: %llu slots, viewport %.0f, canvas %.0f",
                 static_cast<unsigned long long>(in.slots), vp.height, canvas_h);
        }
    }
}

void after_backpack_grid_impl() {
    if (menu_scroll::at_close(g_bp.pair) != menu_scroll::At::end) return;
    g_bp.viewport = {};
    if (!unwind()) give_up("faulted while closing its scroll view");
    {
        std::lock_guard lk(g_bp.guard_mu);
        if (menu_scroll::guard_step(g_bp.guard, menu_scroll::Try::wrap)) g_bp.clear_marker = true;
        if (g_bp.clear_marker.load(std::memory_order_relaxed) || g_bp.guard.busy || g_bp.guard.was_busy || g_bp.guard.on_disk)
            g_bp.guard_active.store(true, std::memory_order_release);
    }
    float offset = 0.0f;
    if (g_bp.offset_lines < 10 && g_bp.state && seh_read_float(g_bp.state, &offset) && std::isfinite(offset) &&
        std::fabs(offset - g_bp.last_offset) > 0.5f) {
        ++g_bp.offset_lines;
        logf(KILN_LOG_INFO, "ui: backpack scroll offset %.0f (was %.0f)", offset, g_bp.last_offset);
        g_bp.last_offset = offset;
    }
}

void KILN_CALL on_world(const KilnWorldEvent* e, void*) {
    if (!e || e->size < offsetof(KilnWorldEvent, event) + sizeof(e->event) || e->event != KILN_WORLD_STOPPING) return;
    std::lock_guard lk(g_bp.guard_mu);
    const bool clear = menu_scroll::guard_world_stops(g_bp.guard);
    if (clear || (g_bp.clear_marker && !g_bp.guard.on_disk && !g_bp.guard.busy))
        clear_marker("a world is being destroyed in order");
    if (g_bp.guard.world_stopped || g_bp.clear_marker.load(std::memory_order_relaxed))
        g_bp.guard_active.store(true, std::memory_order_release);
}

bool sym(const char* n, uintptr_t* out) { return g_api->symbol(KilnStr{n, std::strlen(n)}, out) == KILN_OK && *out; }
bool cst(const char* n, int64_t* out) { return g_api->constant(KilnStr{n, std::strlen(n)}, out) == KILN_OK; }

// kiln#258 (based on sdfox945's prototype): the chest backpack pane's viewport and the stick's pane, apart from the
// scrolling itself: without ui.backpack_chest_viewport (or its tap) the pane scrolls as before.
void install_chest_viewport() {
    namespace gf = kiln::gate::functions;
    static const char kViewport[] = "ui.backpack_chest_viewport";
    if (!g_api->feature(KilnStr{kViewport, sizeof(kViewport) - 1}) ||
        !gf::ui::backpackGridDraw::tap_itemSlotCall::is_resolved(bp_gf_api())) {
        logf(KILN_LOG_INFO, "ui: the chest backpack pane past 128 slots draws every cell, and the right stick moves every "
                            "pane (feature %s is off on this game build)", kViewport);
        return;
    }
    if (!backpack_scroll::resolve_viewport_layout(cst, &g_bp.viewport_layout)) {
        logf(KILN_LOG_WARN, "ui: the chest backpack viewport is off: its captured layout is not the one analysed");
        return;
    }
    auto sub = gf::ui::backpackGridDraw::tap_itemSlotCall::observe(bp_gf_api(), g_owner, &on_grid_item_slot, 0,
                                                                   KILN_GF_SUB_CHECKED, "ui/BackpackGridItemSlotCall");
    if (!sub) {
        logf(KILN_LOG_WARN, "ui: the chest backpack viewport is off: its hook could not be installed");
        return;
    }
    bp_subs().item_slot = std::move(sub);
    g_bp.viewport_on = true;
    logf(KILN_LOG_INFO, "ui: chest backpack viewport on: past %zu slots the cells outside the viewport draw as placeholders, "
                        "and the right stick moves the pane with the selector", g_bp.layout.inline_cap);
}

std::string state_dir() {
    char b[1024];
    size_t n = 0;
    if (g_api->path(KILN_PATH_STATE, b, sizeof b, &n) != KILN_OK || n == 0 || n >= sizeof b) return {};
    return std::string(b, n);
}

#ifndef _WIN32
// Host-test helper: resets module state between isolated test cases (never compiled into Windows DLLs).
void backpack_scroll_test_reset() {
    bp_subs().reset();
    g_bp.on.store(false);
    g_bp.broken = false;
    g_bp.pair = {};
    g_bp.nest = {};
    g_bp.chest_root_node = nullptr;
    g_bp.active_chest_layout = 0;
    g_bp.chest_wrapped_frame = false;
    g_bp.storage_capped_frame = false;
    g_bp.tagged_allocator = 0;
    g_bp.viewport_layout = {};
    g_bp.viewport_on = false;
    g_bp.viewport = {};
    g_bp.chest_outer = nullptr;
    g_bp.storage_outer = nullptr;
    g_bp.selector_bp_frame = false;
    g_bp.selector_in_backpack = false;
    g_bp.selected_cell_frame = -1;
    g_bp.selected_cell = -1;
    g_bp.viewport_logged = false;
    for (void*& slot : g_alloc.table) slot = nullptr;
    g_alloc.max_bytes.store(0);
    g_alloc.min_align.store(0);
    g_alloc.stats.reset();
    g_bp.state = nullptr;
    g_bp.last_offset = 0.0f;
    g_bp.offset_lines = 0;
    g_bp.begin_logged = false;
    g_bp.chest_begin_logged = false;
    g_bp.storage_size_logged = false;
    g_bp.inventory_logged = false;
    g_bp.screens = {};
    g_bp.screens_read.store(false);
    std::lock_guard lk(g_bp.guard_mu);
    g_bp.guard = {};
    g_bp.guard_active.store(false, std::memory_order_relaxed);
    g_bp.clear_marker.store(false);
    g_bp.clear_retry = 0;
    g_bp.trying.clear();
    g_bp.off.clear();
    g_bp.gave_up.clear();
    g_bp.trying_u8.clear();
    g_bp.off_u8.clear();
}
#endif

}  // namespace

bool backpack_scroll_install() {
    const int forced = chat_env_switch("KILN_BACKPACK_SCROLL");
    if (!setting_with_env(forced, chat_kiln_json_option("backpackScroll", true))) {
        const char* why = forced == 0 ? "KILN_BACKPACK_SCROLL=0" : "kiln.json ui.backpackScroll";
        logf(KILN_LOG_INFO, "ui: native backpack scrolling is off (%s)", why);
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY, why);
        return false;
    }

    static const char kFeature[] = "ui.backpack_scroll";
    if (!g_api->feature(KilnStr{kFeature, sizeof(kFeature) - 1})) {
        logf(KILN_LOG_INFO, "ui: native backpack scrolling unavailable on this game build (feature ui.backpack_scroll is off)");
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING, "feature ui.backpack_scroll did not resolve");
        return false;
    }

    namespace gf = kiln::gate::functions;
    const KilnGateFunctionsApi* gf_api = bp_gf_api();
    const uintptr_t begin = gf::ui::backpackScreen::tap_gridDrawCall::address(gf_api);
    const uintptr_t end = gf::ui::backpackScreen::tap_gridAfterDraw::address(gf_api);
    const uintptr_t cont_call = gf::ui::chestBackpackPane::tap_containerCall::address(gf_api);
    const uintptr_t cont_ret = gf::ui::chestBackpackPane::tap_containerReturn::address(gf_api);
    const uintptr_t chest_begin = gf::ui::gridContainerDraw::tap_gridDrawCall::address(gf_api);
    const uintptr_t chest_end = gf::ui::gridContainerDraw::tap_gridAfterDraw::address(gf_api);
    const uintptr_t scroll_input = gf::ui::scrollLayoutEnd::tap_inputTarget::address(gf_api);
    const uintptr_t scroll_wheel = gf::ui::scrollLayoutEnd::tap_wheelTarget::address(gf_api);
    const uintptr_t state_nop_addr = gf::ui::stateNop::address(gf_api);
    g_bp.state_nop = reinterpret_cast<void*>(state_nop_addr);
    const bool syms_ok = begin != 0 && end != 0 && end >= begin + 14 && end - begin <= 32 &&
                         gf::ui::playerUiUpdate::tap_backpackLocalModelFill::is_resolved(gf_api) &&
                         gf::ui::backpackScreen::tap_collectSlots::is_resolved(gf_api) &&
                         gf::ui::chestBackpackPane::tap_collectSlots::is_resolved(gf_api) &&
                         gf::ui::chestWindow::tap_factoryCollectSlots::is_resolved(gf_api) &&
                         gf::ui::chestWindow::tap_storageCollectSlots::is_resolved(gf_api) &&
                         cont_call != 0 && cont_ret != 0 &&
                         cont_ret >= cont_call + 14 && cont_ret - cont_call <= 64 &&
                         chest_begin != 0 && chest_end != 0 &&
                         chest_end >= chest_begin + 14 && chest_end - chest_begin <= 32 &&
                         scroll_input != 0 && scroll_wheel != 0 &&
                         scroll_wheel >= scroll_input + 14 && scroll_wheel - scroll_input <= 64 &&
                         gf::ui::chestRightPane::tap_storageScrollSize::is_resolved(gf_api) &&
                         gf::ui::scrollInputEval::is_resolved(gf_api) && gf::ui::scrollGamepadActive::is_resolved(gf_api) &&
                         gf::ui::nodeFixedHeight::is_resolved(gf_api) &&
                         gf::ui::scrollLayoutBegin::is_resolved(gf_api) && gf::ui::scrollLayoutEnd::is_resolved(gf_api) &&
                         gf::ui::scrollLayoutSpeed::is_resolved(gf_api) && gf::ui::scrollLayoutSetSpeed::is_resolved(gf_api) &&
                         gf::ui::scrollParamsInit::is_resolved(gf_api) && gf::ui::scrollbarParamsInit::is_resolved(gf_api) &&
                         sym("ui/UiApp", &g_bp.ui_app) && cst("ui/ui.config", &g_bp.ui_config) &&
                         gf::ui::frameState::is_resolved(gf_api) && state_nop_addr != 0 &&
                         gf::ui::stateIsNew::is_resolved(gf_api) && gf::ui::vstack::is_resolved(gf_api) &&
                         gf::ui::frameEnd::is_resolved(gf_api) && gf::ui::nodeAlign::is_resolved(gf_api) &&
                         gf::ui::nodeSize::is_resolved(gf_api) && gf::ui::nodeRect::is_resolved(gf_api);
    const bool laid = syms_ok &&
                      menu_scroll::resolve_frame_layout(cst, kBuilderRoom, kLayoutRoom, &g_bp.frame) &&
                      menu_scroll::resolve_params_layout(cst, kParamsRoom, kBarRoom, &g_bp.params_layout) &&
                      backpack_scroll::resolve_layout(cst, g_bp.params_layout, g_bp.frame.node, &g_bp.layout);
    if (!laid) {
        logf(KILN_LOG_WARN, "ui: native backpack scrolling unavailable: a symbol or captured layout did not resolve as analysed");
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING, "a symbol or layout capture did not resolve as analysed");
        return false;
    }

    const std::string dir = state_dir();
    if (dir.empty()) {
        logf(KILN_LOG_WARN, "ui: native backpack scrolling is off: no kiln/state folder for its crash guard");
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "no kiln/state folder for the crash guard");
        return false;
    }
    g_bp.trying_u8 = dir + "\\backpack-scroll.trying";
    g_bp.off_u8 = dir + "\\backpack-scroll.off";
    g_bp.trying = widen(g_bp.trying_u8);
    g_bp.off = widen(g_bp.off_u8);
    g_bp.gave_up = widen(dir + "\\backpack-scroll.gave-up");
    {
        std::string why;
        if (read_file(g_bp.gave_up, why) == menu_scroll::File::read && !why.empty()) {
            while (!why.empty() && (why.back() == '\n' || why.back() == '\r')) why.pop_back();
            logf(KILN_LOG_WARN, "ui: at an earlier start: %s (kiln/state/backpack-scroll.gave-up)", why.c_str());
        }
    }

    KilnBuildInfo bi{};
    bi.size = sizeof bi;
    std::string kiln = "?", build = "?";
    if (g_api->build_info(&bi) == KILN_OK) {
        build = bi.exe_sha256;
        if (bi.kiln_version.ptr) kiln.assign(bi.kiln_version.ptr, bi.kiln_version.len);
    }
    std::string trying_text, off_text;
    const menu_scroll::File trying = read_file(g_bp.trying, trying_text);
    const menu_scroll::File off = read_file(g_bp.off, off_text);
    switch (menu_scroll::decide(trying, off, off_text, kiln, build)) {
    case menu_scroll::Start::off_after_crash: {
        const bool moved = MoveFileExW(g_bp.trying.c_str(), g_bp.off.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH);
        const bool written = !moved && trying == menu_scroll::File::read && write_file(g_bp.off, trying_text);
        if (menu_scroll::may_delete_trying(moved, written)) DeleteFileW(g_bp.trying.c_str());
        logf(KILN_LOG_WARN, "ui: native backpack scrolling is off: the game ended while an earlier start tried it, so it "
                            "stays off with this Kiln version and game build (delete %s to try again%s)",
             moved || written ? g_bp.off_u8.c_str() : g_bp.trying_u8.c_str(),
             moved || written ? "" : "; the off record could not be written, the marker stays");
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "the game ended while an earlier start tried it (kiln/state/backpack-scroll.off)");
        g_bp.trying.clear();
        return false;
    }
    case menu_scroll::Start::off_recorded:
        logf(KILN_LOG_INFO, "ui: native backpack scrolling is off: it ended the game before with this Kiln version and game "
                            "build (delete %s to try again)", g_bp.off_u8.c_str());
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "it ended the game before with this Kiln version and game build (kiln/state/backpack-scroll.off)");
        g_bp.trying.clear();
        return false;
    case menu_scroll::Start::try_it:
        if (off != menu_scroll::File::absent) DeleteFileW(g_bp.off.c_str());
        break;
    }

    // Build the bounded allocator vtable before installing any hooks.
    g_alloc.max_bytes.store(g_bp.layout.max_alloc_bytes, std::memory_order_release);
    g_alloc.min_align.store(g_bp.layout.alloc_align, std::memory_order_release);
    for (void*& slot : g_alloc.table) slot = reinterpret_cast<void*>(&none_fn);
    g_alloc.table[g_bp.layout.alloc_slot / sizeof(void*)] = reinterpret_cast<void*>(&alloc_fn);
    g_alloc.table[g_bp.layout.free_slot / sizeof(void*)] = reinterpret_cast<void*>(&free_fn);
    g_bp.tagged_allocator = reinterpret_cast<uintptr_t>(&g_alloc.obj) | g_bp.layout.alloc_tag;

    // Install close/downstream hooks before open/upstream hooks so no mid-hook patch ever overlaps a downstream target.
    BackpackSubs staged{};
    staged.close = gf::ui::backpackScreen::tap_gridAfterDraw::observe(
        gf_api, g_owner, [](const gf::ui::backpackScreen::tap_gridAfterDraw::Event&) { after_backpack_grid_impl(); },
        0, KILN_GF_SUB_CHECKED, "ui/BackpackGridAfterDraw");
    bool hooks_ok = static_cast<bool>(staged.close);
    if (hooks_ok) {
        staged.open = gf::ui::backpackScreen::tap_gridDrawCall::observe(
            gf_api, g_owner, &on_backpack_grid, 0, KILN_GF_SUB_CHECKED, "ui/BackpackGridDrawCall");
        hooks_ok = static_cast<bool>(staged.open);
    }
    if (hooks_ok) {
        staged.chest_close = gf::ui::gridContainerDraw::tap_gridAfterDraw::observe(
            gf_api, g_owner,
            [](const gf::ui::gridContainerDraw::tap_gridAfterDraw::Event&) { after_backpack_grid_impl(); },
            0, KILN_GF_SUB_CHECKED, "ui/BackpackChestGridAfterDraw");
        hooks_ok = static_cast<bool>(staged.chest_close);
    }
    if (hooks_ok) {
        staged.chest_open = gf::ui::gridContainerDraw::tap_gridDrawCall::observe(
            gf_api, g_owner, &on_chest_backpack_grid, 0, KILN_GF_SUB_CHECKED, "ui/BackpackChestGridDrawCall");
        hooks_ok = static_cast<bool>(staged.chest_open);
    }
    if (hooks_ok) {
        staged.chest_container_return = gf::ui::chestBackpackPane::tap_containerReturn::observe(
            gf_api, g_owner, &after_chest_container, 0, KILN_GF_SUB_CHECKED, "ui/BackpackChestContainerReturn");
        hooks_ok = static_cast<bool>(staged.chest_container_return);
    }
    if (hooks_ok) {
        staged.chest_container_call = gf::ui::chestBackpackPane::tap_containerCall::observe(
            gf_api, g_owner, &before_chest_container, 0, KILN_GF_SUB_CHECKED, "ui/BackpackChestContainerCall");
        hooks_ok = static_cast<bool>(staged.chest_container_call);
    }
    if (hooks_ok) {
        staged.scroll_wheel_target = gf::ui::scrollLayoutEnd::tap_wheelTarget::modify(
            gf_api, g_owner, &on_scroll_wheel_target, 0, KILN_GF_SUB_CHECKED, "ui/ScrollLayoutWheelTarget");
        hooks_ok = static_cast<bool>(staged.scroll_wheel_target);
    }
    if (hooks_ok) {
        staged.scroll_input_target = gf::ui::scrollLayoutEnd::tap_inputTarget::modify(
            gf_api, g_owner, &on_scroll_input_target, 0, KILN_GF_SUB_CHECKED, "ui/ScrollLayoutInputTarget");
        hooks_ok = static_cast<bool>(staged.scroll_input_target);
    }
    if (hooks_ok) {
        staged.collect = gf::ui::backpackScreen::tap_collectSlots::observe(
            gf_api, g_owner,
            [](const gf::ui::backpackScreen::tap_collectSlots::Event& ev) {
                before_backpack_collection_impl(ev.model, ev.stackVec);
            },
            0, KILN_GF_SUB_CHECKED, "ui/BackpackCollectSlots");
        hooks_ok = static_cast<bool>(staged.collect);
    }
    if (hooks_ok) {
        staged.chest_collect = gf::ui::chestBackpackPane::tap_collectSlots::observe(
            gf_api, g_owner,
            [](const gf::ui::chestBackpackPane::tap_collectSlots::Event& ev) {
                before_backpack_collection_impl(ev.model, ev.stackVec);
            },
            0, KILN_GF_SUB_CHECKED, "ui/BackpackChestCollectSlots");
        hooks_ok = static_cast<bool>(staged.chest_collect);
    }
    if (hooks_ok) {
        staged.factory_collect = gf::ui::chestWindow::tap_factoryCollectSlots::observe(
            gf_api, g_owner,
            [](const gf::ui::chestWindow::tap_factoryCollectSlots::Event& ev) {
                before_backpack_collection_impl(ev.model, ev.stackVec);
            },
            0, KILN_GF_SUB_CHECKED, "ui/EntityChestFactoryCollectSlots");
        hooks_ok = static_cast<bool>(staged.factory_collect);
    }
    if (hooks_ok) {
        staged.storage_collect = gf::ui::chestWindow::tap_storageCollectSlots::observe(
            gf_api, g_owner,
            [](const gf::ui::chestWindow::tap_storageCollectSlots::Event& ev) {
                before_backpack_collection_impl(ev.model, ev.stackVec);
            },
            0, KILN_GF_SUB_CHECKED, "ui/EntityChestStorageCollectSlots");
        hooks_ok = static_cast<bool>(staged.storage_collect);
    }
    if (hooks_ok) {
        staged.storage_size = gf::ui::chestRightPane::tap_storageScrollSize::observe(
            gf_api, g_owner, &on_storage_scroll_size, 0, KILN_GF_SUB_CHECKED, "ui/ChestStorageScrollSize");
        hooks_ok = static_cast<bool>(staged.storage_size);
    }
    if (hooks_ok) {
        staged.scroll_input_eval = gf::ui::scrollInputEval::override_fn(gf_api, g_owner, &on_scroll_input_eval, 0, 0,
                                                                         "ui/ScrollInputEval");
        hooks_ok = static_cast<bool>(staged.scroll_input_eval);
    }
    if (hooks_ok) {
        staged.model = gf::ui::playerUiUpdate::tap_backpackLocalModelFill::observe(
            gf_api, g_owner, &before_local_inventory_model, 0, KILN_GF_SUB_CHECKED, "ui/BackpackLocalModelFill");
        hooks_ok = static_cast<bool>(staged.model);
    }
    if (!hooks_ok) {
        staged.reset();
        g_bp.trying.clear();
        logf(KILN_LOG_WARN, "ui: native backpack scrolling could not install its hooks");
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "its hooks could not be installed");
        return false;
    }
    auto& subs = bp_subs();
    subs.close = std::move(staged.close);
    subs.open = std::move(staged.open);
    subs.chest_close = std::move(staged.chest_close);
    subs.chest_open = std::move(staged.chest_open);
    subs.chest_container_return = std::move(staged.chest_container_return);
    subs.chest_container_call = std::move(staged.chest_container_call);
    subs.scroll_wheel_target = std::move(staged.scroll_wheel_target);
    subs.scroll_input_target = std::move(staged.scroll_input_target);
    subs.collect = std::move(staged.collect);
    subs.chest_collect = std::move(staged.chest_collect);
    subs.factory_collect = std::move(staged.factory_collect);
    subs.storage_collect = std::move(staged.storage_collect);
    subs.storage_size = std::move(staged.storage_size);
    subs.scroll_input_eval = std::move(staged.scroll_input_eval);
    subs.model = std::move(staged.model);

    install_chest_viewport();

    KilnHandle world_sub = 0;
    if (g_api->subscribe_world(g_owner, &on_world, nullptr, &world_sub) != KILN_OK)
        logf(KILN_LOG_INFO, "ui: backpack scrolling's crash guard gets no world events (it clears its marker as frames go)");

    g_bp.on.store(true, std::memory_order_release);
    report(KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "native backpack scrolling and >128 slot growth ready");
    logf(KILN_LOG_INFO, "ui: native backpack scrolling installed (inline cap %zu, max %zu items; crash guard %s; "
                        "kiln.json \"ui\": {\"backpackScroll\": false} or KILN_BACKPACK_SCROLL=0 turns it off)",
         g_bp.layout.inline_cap, backpack_scroll::kMaxUiItems, g_bp.trying_u8.c_str());
    return true;
}

void backpack_scroll_ready() {
    const KilnTypesApi* types = kiln::game_enum::types(g_api);
    g_bp.screens = backpack_scroll::resolve_screens(
        [types](std::string_view type, std::string_view name) { return kiln::game_enum::value(types, type, name); });
    g_bp.screens_read.store(true, std::memory_order_release);
    if (g_bp.on.load(std::memory_order_acquire) && !backpack_scroll::screens_ready(g_bp.screens))
        logf(KILN_LOG_WARN, "ui: native backpack scrolling could not read keen::HudScreenType (kiln.types %s): "
                            "the backpack grid will not wrap", types ? "loaded" : "unavailable");
}

void backpack_scroll_after_frame() {
    // kiln#258: the frame's selected cell decides the next frame's stick (none without Kiln's backpack view)
    g_bp.selector_in_backpack = g_bp.chest_wrapped_frame && g_bp.selector_bp_frame;
    g_bp.selected_cell = g_bp.chest_wrapped_frame ? g_bp.selected_cell_frame : -1;
    g_bp.selector_bp_frame = false;
    g_bp.selected_cell_frame = -1;
    g_bp.chest_outer = nullptr;
    g_bp.storage_outer = nullptr;
    g_bp.viewport = {};
    g_bp.chest_root_node = nullptr;
    g_bp.active_chest_layout = 0;
    g_bp.chest_wrapped_frame = false;
    g_bp.storage_capped_frame = false;
    if (g_bp.trying.empty() || !g_bp.guard_active.load(std::memory_order_acquire)) return;
    std::lock_guard lk(g_bp.guard_mu);
    if (menu_scroll::guard_frame(g_bp.guard))
        clear_marker("the backpack closed or an orderly world stop finished its UI frame");
    else if (g_bp.clear_marker && (g_bp.clear_retry == 0 || --g_bp.clear_retry == 0))
        clear_marker("the completed trial or orderly backpack frame no longer needs its marker");
    if (!g_bp.guard.busy && !g_bp.guard.was_busy && !g_bp.guard.on_disk && !g_bp.guard.leaving && !g_bp.guard.world_stopped &&
        !g_bp.clear_marker.load(std::memory_order_relaxed))
        g_bp.guard_active.store(false, std::memory_order_release);
}

void backpack_scroll_exit() {
    if (g_bp.trying.empty()) return;
    std::lock_guard lk(g_bp.guard_mu);
    const bool clear = menu_scroll::guard_exit(g_bp.guard);
    if (clear || g_bp.clear_marker) clear_marker("the game exits normally");
    if (!g_bp.clear_marker.load(std::memory_order_relaxed)) g_bp.guard_active.store(false, std::memory_order_release);
}

}  // namespace kui

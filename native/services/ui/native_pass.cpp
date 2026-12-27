// SPDX-License-Identifier: MIT
// gate: binder localRender (kiln.ui.native client-side drawing inside the game's immediate-mode UI frame; nothing reaches another player)
// gate: raw-function resolves non-function global data pointers ui/Root, ui/UiGlobal, preview/UiContext, ui/UiApp via api->symbol; all game function hooks and calls use kiln::gate::functions
//
// kiln.ui.native v1 (native/core/abi/services/kiln_ui_native.h): drawing inside the game's own UI.
// After Greeneye's MIT mods (Copyright (c) 2026 Greeneye0: Air Time 1.0.3, Radiance 1.3.2, Deshrouded 1.0.7,
// Find 1.2.27, Auto Loot 1.3.0, Worst Map 1.4.7).
//
// Zero cost when unused: publishing the table does no lookups, installs no hooks, and runs nothing per frame.
// Hooks go in lazily per part on the first registration for that part, and come out again when the last leaves.
#include <windows.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <deque>
#include <mutex>
#include <string>
#include <string_view>

#include "game_functions/chat.g.h"
#include "game_functions/skills.g.h"
#include "game_functions/ui.g.h"
#include "native_pass.h"
#include "native_pass_core.h"
#include "native_bundle.h"
#include "native_images.h"
#include "ui.h"
#include "theme.h"

namespace kui::native_pass_impl {

namespace gf = kiln::gate::functions;
using kui::g_api;
using kui::g_owner;
using kui::logf;
using kui::native_pass::Backend;
using kui::native_pass::Core;
using kui::native_pass::FrameInfo;

// kiln-game-value: kept: keen::UiText {ptr, len, fnv} ABI (Greeneye native_panel.h / ui.cpp, verified on builds 26430625..27410447)
struct GameText {
    const char* ptr;
    uint64_t len;
    uint64_t fnv;
};
// kiln-game-value: kept: keen::UiText {ptr, len, fnv} ABI (verified on builds 26430625..27410447)
static_assert(sizeof(GameText) == 24);

// Non-reflected stack-allocated UI descriptor sizes and field offsets, verified against Greeneye MIT implementations
// (Air Time native_panel.h / menu.h, Find ui.cpp / minimap_layer.h, Auto Loot game_hints.h) across builds 26320373..27410447.
// kiln-game-value: kept: UI stack descriptor buffer sizes and layer table / widget offsets (Greeneye MIT mods, verified on builds 26430625..27410447)
enum : size_t {
    kSubLayerScratchBytes = 0x20,
    kScrollOuterBytes = 0x80,
    kScrollInnerBytes = 0x80,
    kScrollLayoutBytes = 0x600,
    kScrollParamsBytes = 0x200,
    kScrollBarBytes = 0x100,

    kLayerTableBucketsOff = 0x130,
    kLayerTableMaskOff = 0x150,
    kLayerNodeNextOff = 0x08,
    kLayerNodeDataOff = 0x18,
    kLayerOrderOff = 0x7c,
    kLayerLastPassOff = 0x80,

    kFancyBoxDescBytes = 0xc0,
    kFancyBoxAlphaOff = 0x04,

    kLabelDescBytes = 0x400,
    kNodeAlignOff = 0x6c,
    kNodeAnchorOff = 0x90,
    kLabelCustomColorFlagOff = 0x3d,
    kLabelColorRgbaOff = 0xb0,
    kLabelColorAlphaOff = 0xb4,

    kButtonDescBytes = 0x100,
    kButtonModeOff = 0x04,
    kButtonClickedOff = 0x07,
    kButtonFlagsOff = 0x08,
    kButtonHighlightOff = 0x0b,
    kButtonStyleOff = 0x10,
    kButtonPadXOff = 0x4c,
    kButtonPadYOff = 0x50,
    kButtonAlphaOff = 0x54,
    kButtonInteractiveOff = 0x58,
    kButtonLabelOff = 0x78,

    kSliderDescBytes = 0x100,
    kSliderLabelOff = 0x00,
    kSliderMinOff = 0x30,
    kSliderMaxOff = 0x34,
    kSliderInteractiveOff = 0x38,
    kSliderFlagOff = 0x3d,
    kSliderStepsOff = 0x40,
    kSliderWidthOff = 0x44,

    kOptionDescBytes = 0xd00,
    kOptionChoice0ValOff = 0x00,
    kOptionChoice0LabelOff = 0x08,
    kOptionChoice1ValOff = 0x30,
    kOptionChoice1LabelOff = 0x38,
    kOptionCountOff = 0xc00,
    kOptionLabelOff = 0xc08,
    kOptionArrowsOff = 0xc3a,
    kOptionInteractiveOff = 0xc3c,

    kDialogDescBytes = 0x180,
    kDialogTextPtrOff = 0x18,
    kDialogButtonsDataOff = 0x20,
    kDialogButtonsCountOff = 0x28,
    kDialogButtonsCapOff = 0x30,
    kDialogTitleOff = 0xa0,
    kDialogInitTextOff = 0xb8,
    kDialogMaxLength = 0x158,
    kDialogPassword = 0x160,
    kDialogWidthOff = 0x164,

    kInlineTextWidgetBytes = 0x200,
    kInlineTextCapOff = 0x158,
    kInlineTextModeOff = 0x160,
    kEditSetTextResultBytes = 0x40,

    kEditStateHandleOff = 0x08,

    kHintStyleBytes = 0x78,
    kHintStyleFlag2fOff = 0x2f,
    kHintStyleAlphaOff = 0x3c,
    kHintStyleFlag4cOff = 0x4c,
    kHintStyleKeySizeOff = 0x54,
    kHintStyleLabelOff = 0x58,
    kHintRecordBytes = 0xc4,
    kHintRecordOpBytes = 0x0c,
    kHintRecordHidOff = 0x02,
    kHintRecordMouseBtnOff = 0x04,
};

struct Utf8Slice {
    const char* ptr;
    size_t len;
};

struct Layout {
    uintptr_t root = 0;          // ui/Root
    uintptr_t ui_global = 0;     // ui/UiGlobal
    uintptr_t ui_ctx_global = 0; // preview/UiContext
    uintptr_t ui_app = 0;        // ui/UiApp
    int64_t screen_state = 0;
    int64_t root_owner = 0;      // ui/root.owner (0xd0)
    int64_t owner_ctx = 0;       // ui/owner.ctx (0x18)
    int64_t owner_text_input = 0;// ui/owner.text_input
    int64_t ui_bundle = 0;       // preview/ui.bundle (0xc8)
    int64_t ui_config = 0;       // ui/ui.config
    int64_t label_style = 0;     // ui/xp.labelStyle
    int64_t text_options{}, layout_width{}, layout_height{};
    bool measure_ok{};
    int64_t scope_node = 0;      // ui/scope.node (0x08)
    int64_t node_pos = 0;        // ui/node.pos (0x70)
    int64_t node_rect = 0;       // ui/node.rect (0x114)
    int64_t ctx_kind = 0;        // ui/ctx.kind (0x08)
    int64_t ctx_kind_draw = 0;   // ui/ctx.kind_draw (4)
    int64_t ctx_draw_list = 0;   // ui/ctx.draw_list (0x6ce0)
    int64_t ctx_draw_key = 0;    // ui/ctx.draw_key (0x6ce8)
    int64_t ctx_pass = 0;        // ui/ctx.pass (0x6cec)
    int64_t dl_draw_key = 0;     // ui/dl.draw_key (0x35214)
    int64_t dl_batch_flag = 0;   // ui/dl.xform_flag (0x352d2)
    int64_t hint_list = 0;       // ui/hint.list
    int64_t hint_count = 0;      // ui/hint.count
    int64_t hint_entry = 0;      // ui/hint.entry
    int64_t hint_max = 16;       // ui/hint.max
    int64_t chat_edit = 0x10;    // chatui/state.edit
    int64_t chat_editing = 0x1988; // chatui/state.editing
    int64_t chat_buf = 0;        // chatui/widget.buffer
    uint64_t chat_state_hash = 0;
    bool hint_guard_ok = false;
    bool draw_order_ok = false;
    bool text_field_ok = false;
    bool option_ok = false;
};

struct SavedDrawOrder {
    uint32_t mode = 0;
    bool active = false;
    void* ctx = nullptr;
    void* draw_list = nullptr;
    uint16_t prev_ctx_key = 0;
    uint16_t prev_dl_key = 0;
    alignas(16) uint8_t sub_scratch[kSubLayerScratchBytes]{};
};
static_assert(sizeof(SavedDrawOrder) <= kui::native_pass::kOrderSlotBytes);

struct ScrollSlot {
    alignas(16) uint8_t outer[kScrollOuterBytes]{};
    alignas(16) uint8_t inner[kScrollInnerBytes]{};
    alignas(16) uint8_t layout[kScrollLayoutBytes]{};
    alignas(16) uint8_t params[kScrollParamsBytes]{};
    alignas(16) uint8_t bar[kScrollBarBytes]{};
    void* state = nullptr;
    bool outer_open = false;
    bool scroll_open = false;
    bool inner_open = false;
};
static_assert(sizeof(ScrollSlot) <= kui::native_pass::kScrollSlotBytes);

// Keep gf_api helper matching native/services/ui/tests/gf_api_bound_test.py.
const KilnGateFunctionsApi* native_pass_gf_api() noexcept {
    if (const auto* t = kiln::gate::functions::bound()) return t;
    if (g_api && g_api->size >= offsetof(KilnApi, service) + sizeof(g_api->service) && g_api->service) {
        return kiln::gate::functions::bind_from(g_api);
    }
    return nullptr;
}

template <typename T>
bool peek(uintptr_t addr, T& out) noexcept {
    if (addr < 0x10000) return false;
    __try {
        out = *reinterpret_cast<const T*>(addr);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

template <typename T>
bool poke(uintptr_t addr, T val) noexcept {
    if (addr < 0x10000) return false;
    __try {
        *reinterpret_cast<T*>(addr) = val;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

uint64_t fnv64_signed(std::string_view s) noexcept {
    uint64_t h = 0xcbf29ce484222325ull;
    for (char ch : s) {
        h ^= static_cast<uint64_t>(static_cast<int64_t>(static_cast<int8_t>(ch)));
        h *= 0x100000001b3ull;
    }
    return h;
}

uint64_t fnv64_unsigned(std::string_view s, uint64_t h = 0xcbf29ce484222325ull) noexcept {
    for (char ch : s) {
        h = (h ^ static_cast<uint8_t>(ch)) * 0x100000001b3ull;
    }
    return h;
}

uint64_t pack_f2(float a, float b) noexcept {
    float xy[2] = {a, b};
    uint64_t v = 0;
    std::memcpy(&v, xy, sizeof(v));
    return v;
}

uint64_t pack_colour(uint32_t rgba, float brightness) noexcept {
    struct {
        uint32_t rgba;
        float brightness;
    } c{rgba, brightness};
    uint64_t v = 0;
    std::memcpy(&v, &c, sizeof(v));
    return v;
}

// Double-buffered UI-thread string storage: pointers stay valid for the full game UI frame and the next frame
// without unbounded growth when mods render dynamic per-frame text.
class FrameStrings {
public:
    GameText make(std::string_view text) {
        auto& arena = slots_[slot_ & 1u];
        arena.emplace_back(text);
        const std::string& stored = arena.back();
        return GameText{stored.c_str(), stored.size(), fnv64_signed(stored)};
    }

    void advance(uint64_t frame) {
        if (frame == last_frame_) return;
        last_frame_ = frame;
        slot_ ^= 1u;
        slots_[slot_ & 1u].clear();
    }

private:
    std::deque<std::string> slots_[2];
    uint32_t slot_ = 0;
    uint64_t last_frame_ = 0;
};

struct RuntimeState {
    std::mutex layout_mu;
    std::atomic<bool> layout_resolved{false};
    Layout L{};
    FrameStrings strings;
    // Active text field state captured on the UI thread (for set_text_field_value / release_text_input).
    uint8_t* active_edit_state = nullptr;
    uintptr_t active_edit_owner = 0;
    uintptr_t active_text_input_owner = 0;
    bool drawing_own_dialog = false;
    // Subscriptions per part (index 1..KILN_UI_NATIVE_PART_COUNT).
    struct PartHooks {
        gf::Subscription before;
        gf::Subscription after;
        KilnHandle call_handles[6]{};
        size_t call_count = 0;
        bool active = false;
    };
    PartHooks hooks[KILN_UI_NATIVE_PART_COUNT + 1]{};
    // Shared ui.gameUiFrame subscription used by MAIN_MENU and LOADING parts.
    gf::Subscription frame_before;
    gf::Subscription frame_after;
    std::atomic<uint32_t> frame_part_mask{0};
    uint64_t frame_counter = 0;
};

RuntimeState& rt() {
    static auto* s = new RuntimeState;
    return *s;
}

// Original function pointers for named call wrappers (ui.textInputDialog#*, ui.airborneHints#cancelHint).
using ScopeCloseFn = void (*)(void* scope);
using FieldStateFn = void* (*)(void* field, uint64_t id, uint32_t create);
using HintRowFn = void (*)(uint8_t action, void* style);

// wrap_call publishes to this slot before installing the link, not on return.
void* g_orig_dialog_row_end = nullptr;
void* g_orig_field_state[5]{};
void* g_orig_airborne_cancel = nullptr;

class GameBackend;
Core& core();
GameBackend& game_backend();

void resolve_layout_once() {
    RuntimeState& s = rt();
    if (s.layout_resolved.load(std::memory_order_acquire)) return;
    std::lock_guard lk(s.layout_mu);
    if (s.layout_resolved.load(std::memory_order_relaxed)) return;
    Layout& L = s.L;
    if (!g_api) {
        s.layout_resolved.store(true, std::memory_order_release);
        return;
    }
    const auto sym = [](const char* n, uintptr_t* out) {
        return g_api->symbol && g_api->symbol(KilnStr{n, std::strlen(n)}, out) == KILN_OK;
    };
    const auto cst = [](const char* n, int64_t* out) {
        return g_api->constant && g_api->constant(KilnStr{n, std::strlen(n)}, out) == KILN_OK;
    };

    sym("ui/Root", &L.root);
    sym("ui/UiGlobal", &L.ui_global);
    sym("preview/UiContext", &L.ui_ctx_global);
    sym("ui/UiApp", &L.ui_app);
    cst("ui/root.owner", &L.root_owner);
    cst("ui/state.ui_state", &L.screen_state);
    cst("ui/owner.ctx", &L.owner_ctx);
    cst("ui/owner.text_input", &L.owner_text_input);
    cst("preview/ui.bundle", &L.ui_bundle);
    cst("ui/ui.config", &L.ui_config);
    cst("ui/xp.labelStyle", &L.label_style);
    constexpr char measure[] = "ui.native_pass.measure";
    int64_t last{};
    L.measure_ok = g_api->feature && g_api->feature({measure, sizeof measure - 1}) &&
        cst("ui/text.options", &L.text_options) && cst("ui/text.lastDword", &last) &&
        cst("ui/layout.width", &L.layout_width) && cst("ui/layout.height", &L.layout_height) &&
        L.text_options > 0 && L.text_options + 16 <= last && last <= int64_t(kLabelDescBytes) - 4 &&
        L.layout_width > 0 && L.layout_height == L.layout_width + 4;
    cst("ui/scope.node", &L.scope_node);
    cst("ui/node.pos", &L.node_pos);
    cst("ui/node.rect", &L.node_rect);
    cst("ui/ctx.kind", &L.ctx_kind);
    cst("ui/ctx.kind_draw", &L.ctx_kind_draw);
    cst("ui/ctx.draw_list", &L.ctx_draw_list);
    cst("ui/ctx.draw_key", &L.ctx_draw_key);
    cst("ui/ctx.pass", &L.ctx_pass);
    cst("ui/dl.draw_key", &L.dl_draw_key);
    cst("ui/dl.xform_flag", &L.dl_batch_flag);
    cst("ui/hint.list", &L.hint_list);
    cst("ui/hint.count", &L.hint_count);
    cst("ui/hint.entry", &L.hint_entry);
    cst("ui/hint.max", &L.hint_max);
    cst("chatui/state.edit", &L.chat_edit);
    cst("chatui/state.editing", &L.chat_editing);
    cst("chatui/widget.buffer", &L.chat_buf);
    int64_t hlo = 0, hhi = 0;
    if (cst("chatui/state.hash.lo", &hlo) && cst("chatui/state.hash.hi", &hhi)) {
        L.chat_state_hash = (static_cast<uint64_t>(static_cast<uint32_t>(hhi)) << 32) |
                            static_cast<uint64_t>(static_cast<uint32_t>(hlo));
    }

    // Verify hint-count invariant: ui/hint.count == ui/hint.list + ui/hint.max * ui/hint.entry.
    L.hint_guard_ok = L.root && L.root_owner > 0 && L.hint_list > 0 && L.hint_entry > 0 && L.hint_max == kui::native_pass::kHintCapacity &&
                      L.hint_count == L.hint_list + L.hint_max * L.hint_entry;
    L.draw_order_ok = L.ui_global && L.owner_ctx > 0 && L.ctx_kind > 0 && L.ctx_draw_list > 0 &&
                      L.ctx_draw_key > 0 && L.dl_draw_key > 0 && L.dl_batch_flag > 0;
    L.text_field_ok = gf::ui::dialogInit::is_resolved(native_pass_gf_api()) &&
                      gf::ui::textInputDialog::is_resolved(native_pass_gf_api());
    L.option_ok = gf::ui::settingOptionBool::is_resolved(native_pass_gf_api());
    s.layout_resolved.store(true, std::memory_order_release);
}

uintptr_t read_ui_owner() noexcept {
    const Layout& L = rt().L;
    if (!L.root || !L.root_owner) return 0;
    uintptr_t root_obj = 0, owner = 0, vt = 0;
    if (!peek(L.root, root_obj) || !root_obj) return 0;
    if (!peek(root_obj + static_cast<uintptr_t>(L.root_owner), owner) || !owner) return 0;
    if (!peek(owner, vt) || !vt) return 0;
    return owner;
}

void* read_ui_context() noexcept {
    const Layout& L = rt().L;
    if (!L.ui_global || !L.owner_ctx) return nullptr;
    uintptr_t global_obj = 0, ctx = 0;
    if (!peek(L.ui_global, global_obj) || !global_obj) return nullptr;
    if (!peek(global_obj + static_cast<uintptr_t>(L.owner_ctx), ctx) || !ctx) return nullptr;
    return reinterpret_cast<void*>(ctx);
}

uint8_t* read_ui_bundle() noexcept {
    const Layout& L = rt().L;
    if (!L.ui_ctx_global || !L.ui_bundle) return nullptr;
    uintptr_t ui = 0, bundle = 0;
    if (!peek(L.ui_ctx_global, ui) || !ui) return nullptr;
    if (!peek(ui + static_cast<uintptr_t>(L.ui_bundle), bundle) || !bundle) return nullptr;
    return reinterpret_cast<uint8_t*>(bundle);
}

bool is_drawing_pass() noexcept {
    const Layout& L = rt().L;
    void* ctx = read_ui_context();
    if (!ctx || !L.ctx_kind) return false;
    uint32_t kind = 0;
    return peek(reinterpret_cast<uintptr_t>(ctx) + static_cast<uintptr_t>(L.ctx_kind), kind) &&
           kind == static_cast<uint32_t>(L.ctx_kind_draw);
}

FrameInfo capture_frame_info(bool in_dialog = false) noexcept {
    FrameInfo fi{};
    KilnUiScreen scr{};
    scr.size = sizeof(scr);
    if (kui::game_screen(&scr) == KILN_OK && scr.available) {
        fi.frame = scr.frame;
    } else {
        fi.frame = ++rt().frame_counter;
    }
    if (is_drawing_pass()) fi.flags |= KILN_UI_NATIVE_PASS_DRAWING;
    const auto scale = kui::scale_now(0, 0, 1);
    fi.canvas_width = scale.canvas_width;
    fi.canvas_height = scale.canvas_height;
    fi.pixels_per_unit = scale.pixels_per_unit;
    if (in_dialog || rt().drawing_own_dialog) fi.flags |= KILN_UI_NATIVE_PASS_TEXT_DIALOG;
    rt().strings.advance(fi.frame);
    return fi;
}

uint64_t named_layer_id(std::string_view name, uint32_t window) noexcept {
    const uint64_t h = fnv64_unsigned(name);
    if (!window) return h;
    const uint32_t n = window & 0xfu;
    char digits[3]{};
    if (n >= 10) {
        digits[0] = '1';
        digits[1] = static_cast<char>('0' + (n - 10));
    } else {
        digits[0] = static_cast<char>('0' + n);
    }
    return fnv64_unsigned("]", fnv64_unsigned(digits, fnv64_unsigned(" [", h)));
}

// Look up a live named layer's draw key (Greeneye Find minimap_layer.h method, fault-safe reads).
uint16_t find_layer_draw_key(void* ctx, std::string_view name, uint32_t window) noexcept {
    const Layout& L = rt().L;
    if (!ctx || !L.ctx_pass) return 0;
    const uintptr_t ctx_a = reinterpret_cast<uintptr_t>(ctx);
    uintptr_t table = 0, buckets = 0;
    uint32_t mask = 0, ctx_pass = 0;
    if (!peek(ctx_a, table) || !table) return 0;
    if (!peek(table + kLayerTableMaskOff, mask) || !mask) return 0;
    if (!peek(table + kLayerTableBucketsOff, buckets) || !buckets) return 0;
    if (!peek(ctx_a + static_cast<uintptr_t>(L.ctx_pass), ctx_pass)) return 0;
    const uint64_t id = named_layer_id(name, window);
    uintptr_t node = 0;
    if (!peek(buckets + static_cast<size_t>(static_cast<uint32_t>(id) & mask) * 8u, node)) return 0;
    for (int i = 0; node && i < 64; ++i) {
        uint64_t key = 0;
        if (!peek(node, key)) return 0;
        if (key == id) {
            const uintptr_t layer = node + kLayerNodeDataOff;
            uint32_t last_pass = 0, order = 0;
            if (!peek(layer + kLayerLastPassOff, last_pass) || !peek(layer + kLayerOrderOff, order)) return 0;
            const uint32_t since = ctx_pass - last_pass;
            if (since <= 8u && order > 0 && order < 0x100u) return static_cast<uint16_t>((order << 8) | 0x80u);
            return 0;
        }
        uintptr_t next = 0;
        if (!peek(node + kLayerNodeNextOff, next)) return 0;
        node = next;
    }
    return 0;
}

// Named call wrappers installed via kiln.gate.functions::wrap_call.
void KILN_CALL wrap_dialog_button_row_end(void* scope) {
    auto orig = reinterpret_cast<ScopeCloseFn>(std::atomic_ref(g_orig_dialog_row_end).load(std::memory_order_acquire));
    if (orig) orig(scope);
    core().dispatch(KILN_UI_NATIVE_PART_TEXT_DIALOG, KILN_UI_NATIVE_AFTER, capture_frame_info(true));
}

template <size_t Index>
void* KILN_CALL wrap_dialog_field_state(void* field, uint64_t id, uint32_t create) {
    auto orig = reinterpret_cast<FieldStateFn>(std::atomic_ref(g_orig_field_state[Index]).load(std::memory_order_acquire));
    void* st = orig ? orig(field, id, create) : nullptr;
    if (rt().drawing_own_dialog && st && rt().L.chat_state_hash && id == rt().L.chat_state_hash) {
        rt().active_edit_state = static_cast<uint8_t*>(st);
        rt().active_edit_owner = read_ui_owner();
    }
    return st;
}

void KILN_CALL wrap_airborne_cancel_hint(uint8_t action, void* style) {
    auto orig = reinterpret_cast<HintRowFn>(std::atomic_ref(g_orig_airborne_cancel).load(std::memory_order_acquire));
    core().dispatch(KILN_UI_NATIVE_PART_AIRBORNE_HINTS, KILN_UI_NATIVE_BEFORE, capture_frame_info());
    if (orig) orig(action, style);
    core().dispatch(KILN_UI_NATIVE_PART_AIRBORNE_HINTS, KILN_UI_NATIVE_AFTER, capture_frame_info());
}

bool call_seh_draw(KilnUiNativeDrawFn fn, const KilnUiNativePass* pass, void* user) noexcept {
    __try {
        fn(pass, user);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// GameUiFrame publishes the context after entry and clears it before return. Use
// its screen switch and final open-scope site. Read this frame's state, not the
// previous frame's screen snapshot (especially on the first load frame).
void dispatch_screen(uint32_t phase) {
    const auto& s = rt();
    uintptr_t state = 0;
    uint8_t screen = 0;
    if (!s.L.screen_state || !peek(read_ui_owner(), state) || !state ||
        !peek(state + s.L.screen_state, screen)) return;
    const auto part = screen == KILN_UI_STATE_LOAD ? KILN_UI_NATIVE_PART_LOADING :
                      screen == KILN_UI_STATE_PREGAME ? KILN_UI_NATIVE_PART_MAIN_MENU : 0u;
    if (part && (s.frame_part_mask.load() & (1u << part)))
        core().dispatch(part, phase, capture_frame_info());
}

class GameBackend final : public Backend {
    kui::native_pass::BundleFields bundle_fields_;

public:
    KilnResult read_bundle(uint32_t kind, std::string_view path, KilnUiNativeBundleValue& out) override {
        auto* bundle = read_ui_bundle();
        if (!bundle || !g_api || !g_api->service) return KILN_ERR_UNAVAILABLE;
        const auto* tp = static_cast<const KilnTypesApi*>(
            g_api->service({KILN_TYPES_SERVICE, sizeof(KILN_TYPES_SERVICE) - 1}, KILN_TYPES_VERSION));
        if (!tp || tp->header.size < offsetof(KilnTypesApi, type_field) + sizeof(tp->type_field))
            return KILN_ERR_UNAVAILABLE;
        return bundle_fields_.read(*tp, reinterpret_cast<uintptr_t>(bundle), kind, path, out,
                                   [](uintptr_t at, auto& v) { return peek(at, v); })
                   ? KILN_OK : KILN_ERR_UNAVAILABLE;
    }

    bool available(std::string& reason_out) const override {
        if (!g_api || !g_api->side || g_api->side() != KILN_SIDE_CLIENT) {
            reason_out = "kiln.ui.native is client-only";
            return false;
        }
        resolve_layout_once();
        const auto* gf_api = native_pass_gf_api();
        if (!gf_api) {
            reason_out = "kiln.gate.functions is unavailable";
            return false;
        }
        if (!gf::ui::childFrame::is_resolved(gf_api) || !gf::ui::frameEnd::is_resolved(gf_api)) {
            reason_out = "native UI widget symbols did not resolve on this game build";
            return false;
        }
        reason_out.clear();
        return true;
    }

    uint32_t status_flags() const override {
        resolve_layout_once();
        const Layout& L = rt().L;
        uint32_t f = KILN_UI_NATIVE_STATUS_AVAILABLE;
        if (L.hint_guard_ok) f |= KILN_UI_NATIVE_STATUS_HINT_GUARD;
        if (L.draw_order_ok) f |= KILN_UI_NATIVE_STATUS_DRAW_ORDER;
        if (L.text_field_ok) f |= KILN_UI_NATIVE_STATUS_TEXT_FIELD;
        if (L.option_ok) f |= KILN_UI_NATIVE_STATUS_OPTION;
        return f;
    }

    int on_ui_thread() const override {
        KilnUiScreen scr{};
        scr.size = sizeof(scr);
        if (kui::game_screen(&scr) == KILN_OK && scr.available && scr.ui_thread != 0) {
            return GetCurrentThreadId() == scr.ui_thread ? 1 : 0;
        }
        return -1;
    }

    bool is_owner_gone(KilnOwner owner) const override { return kui::owner_gone(owner); }

    void log(int level, const char* msg) override { logf(level, "%s", msg ? msg : ""); }

    bool invoke_guarded(KilnUiNativeDrawFn fn, const KilnUiNativePass* pass, void* user) override {
        try {
            return call_seh_draw(fn, pass, user);
        } catch (...) {
            return false;
        }
    }

    bool hook_part(uint32_t part) override {
        resolve_layout_once();
        const auto* gf_api = native_pass_gf_api();
        if (!gf_api) return false;
        RuntimeState& s = rt();
        auto& h = s.hooks[part];
        if (h.active) return true;

        switch (part) {
            case KILN_UI_NATIVE_PART_PLAY:
                h.before = gf::ui::playStateUi::before(
                    gf_api, g_owner,
                    [](gf::ui::playStateUi::BeforeEvent&) {
                        core().dispatch(KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_BEFORE, capture_frame_info());
                    });
                h.after = gf::ui::playStateUi::after(
                    gf_api, g_owner,
                    [](gf::ui::playStateUi::AfterEvent& ev) {
                        if (ev.unwinding()) return;
                        core().dispatch(KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, capture_frame_info());
                    });
                h.active = static_cast<bool>(h.before) && static_cast<bool>(h.after);
                if (!h.active) {
                    h.before.reset();
                    h.after.reset();
                }
                return h.active;

            case KILN_UI_NATIVE_PART_SPATIAL_HUD:
                h.before = gf::ui::spatialHud::before(
                    gf_api, g_owner,
                    [](gf::ui::spatialHud::BeforeEvent&) {
                        core().dispatch(KILN_UI_NATIVE_PART_SPATIAL_HUD, KILN_UI_NATIVE_BEFORE, capture_frame_info());
                    });
                h.after = gf::ui::spatialHud::after(
                    gf_api, g_owner,
                    [](gf::ui::spatialHud::AfterEvent& ev) {
                        if (ev.unwinding()) return;
                        core().dispatch(KILN_UI_NATIVE_PART_SPATIAL_HUD, KILN_UI_NATIVE_AFTER, capture_frame_info());
                    });
                h.active = static_cast<bool>(h.before) && static_cast<bool>(h.after);
                if (!h.active) {
                    h.before.reset();
                    h.after.reset();
                }
                return h.active;

            case KILN_UI_NATIVE_PART_MAP:
                h.before = gf::ui::mapCanvasDraw::before(
                    gf_api, g_owner,
                    [](gf::ui::mapCanvasDraw::BeforeEvent&) {
                        core().dispatch(KILN_UI_NATIVE_PART_MAP, KILN_UI_NATIVE_BEFORE, capture_frame_info());
                    });
                h.after = gf::ui::mapCanvasDraw::after(
                    gf_api, g_owner,
                    [](gf::ui::mapCanvasDraw::AfterEvent& ev) {
                        if (ev.unwinding()) return;
                        core().dispatch(KILN_UI_NATIVE_PART_MAP, KILN_UI_NATIVE_AFTER, capture_frame_info());
                    });
                h.active = static_cast<bool>(h.before) && static_cast<bool>(h.after);
                if (!h.active) {
                    h.before.reset();
                    h.after.reset();
                }
                return h.active;

            case KILN_UI_NATIVE_PART_MAP_FILTER:
                h.before = gf::ui::mapFilterMenu::before(
                    gf_api, g_owner,
                    [](gf::ui::mapFilterMenu::BeforeEvent&) {
                        core().dispatch(KILN_UI_NATIVE_PART_MAP_FILTER, KILN_UI_NATIVE_BEFORE, capture_frame_info());
                    });
                h.after = gf::ui::mapFilterMenu::after(
                    gf_api, g_owner,
                    [](gf::ui::mapFilterMenu::AfterEvent& ev) {
                        if (ev.unwinding()) return;
                        core().dispatch(KILN_UI_NATIVE_PART_MAP_FILTER, KILN_UI_NATIVE_AFTER, capture_frame_info());
                    });
                h.active = static_cast<bool>(h.before) && static_cast<bool>(h.after);
                if (!h.active) {
                    h.before.reset();
                    h.after.reset();
                }
                return h.active;

            case KILN_UI_NATIVE_PART_SKILLS:
                h.before = gf::skills::treePage::before(
                    gf_api, g_owner,
                    [](gf::skills::treePage::BeforeEvent&) {
                        core().dispatch(KILN_UI_NATIVE_PART_SKILLS, KILN_UI_NATIVE_BEFORE, capture_frame_info());
                    });
                h.after = gf::skills::treePage::after(
                    gf_api, g_owner,
                    [](gf::skills::treePage::AfterEvent& ev) {
                        if (ev.unwinding()) return;
                        core().dispatch(KILN_UI_NATIVE_PART_SKILLS, KILN_UI_NATIVE_AFTER, capture_frame_info());
                    });
                h.active = static_cast<bool>(h.before) && static_cast<bool>(h.after);
                if (!h.active) {
                    h.before.reset();
                    h.after.reset();
                }
                return h.active;

            case KILN_UI_NATIVE_PART_TEXT_DIALOG: {
                h.before = gf::ui::textInputDialog::before(
                    gf_api, g_owner,
                    [](gf::ui::textInputDialog::BeforeEvent&) {
                        core().dispatch(KILN_UI_NATIVE_PART_TEXT_DIALOG, KILN_UI_NATIVE_BEFORE,
                                        capture_frame_info(true));
                    });
                if (!h.before) {
                    h.before.reset();
                    h.after.reset();
                    return false;
                }
                // Named call wrapper for below-buttons content (find/017) and field state capture (find/016, 019).
                if (gf_api->header.size >= offsetof(KilnGateFunctionsApi, wrap_call) + sizeof(gf_api->wrap_call) &&
                    gf_api->wrap_call) {
                    static constexpr const char* kRowEnd = "ui.textInputDialog#buttonRowEnd";
                    KilnHandle ch = 0;
                    if (gf_api->wrap_call(g_owner, KilnStr{kRowEnd, std::strlen(kRowEnd)}, nullptr,
                                          reinterpret_cast<void*>(&wrap_dialog_button_row_end), &g_orig_dialog_row_end, &ch) ==
                        KILN_OK) {
                        h.call_handles[h.call_count++] = ch;
                    }
                    static constexpr const char* kFields[5] = {
                        "ui.textInputDialog#firstFieldState", "ui.textInputDialog#secondFieldState",
                        "ui.textInputDialog#thirdFieldState", "ui.textInputDialog#fourthFieldState",
                        "ui.textInputDialog#fifthFieldState",
                    };
                    void* fns[5] = {
                        reinterpret_cast<void*>(&wrap_dialog_field_state<0>),
                        reinterpret_cast<void*>(&wrap_dialog_field_state<1>),
                        reinterpret_cast<void*>(&wrap_dialog_field_state<2>),
                        reinterpret_cast<void*>(&wrap_dialog_field_state<3>),
                        reinterpret_cast<void*>(&wrap_dialog_field_state<4>),
                    };
                    for (size_t i = 0; i < 5; ++i) {
                        KilnHandle fh = 0;
                        if (gf_api->wrap_call(g_owner, KilnStr{kFields[i], std::strlen(kFields[i])}, nullptr, fns[i],
                                              &g_orig_field_state[i], &fh) == KILN_OK) {
                            h.call_handles[h.call_count++] = fh;
                        }
                    }
                }
                h.active = true;
                if (h.call_count != std::size(h.call_handles)) {
                    unhook_part(part);
                    return false;
                }
                return true;
            }

            case KILN_UI_NATIVE_PART_MAIN_MENU:
            case KILN_UI_NATIVE_PART_LOADING: {
                if (s.frame_part_mask == 0) {
                    s.frame_before = gf::ui::gameUiFrame::tap_screenBegin::observe(
                        gf_api, g_owner, [](const auto&) { dispatch_screen(KILN_UI_NATIVE_BEFORE); });
                    s.frame_after = gf::ui::gameUiFrame::tap_confirmInsert::observe(
                        gf_api, g_owner, [](const auto&) { dispatch_screen(KILN_UI_NATIVE_AFTER); });
                    if (!s.frame_before || !s.frame_after) {
                        s.frame_before.reset();
                        s.frame_after.reset();
                        return false;
                    }
                }
                s.frame_part_mask |= (1u << part);
                h.active = true;
                return true;
            }

            case KILN_UI_NATIVE_PART_AIRBORNE_HINTS: {
                if (gf_api->header.size < offsetof(KilnGateFunctionsApi, wrap_call) + sizeof(gf_api->wrap_call) ||
                    !gf_api->wrap_call)
                    return false;
                static constexpr const char* kCancel = "ui.airborneHints#cancelHint";
                KilnHandle ch = 0;
                if (gf_api->wrap_call(g_owner, KilnStr{kCancel, std::strlen(kCancel)}, nullptr,
                                      reinterpret_cast<void*>(&wrap_airborne_cancel_hint), &g_orig_airborne_cancel, &ch) != KILN_OK)
                    return false;
                h.call_handles[h.call_count++] = ch;
                h.active = true;
                return true;
            }

            default:
                return false;
        }
    }

    void unhook_part(uint32_t part) override {
        if (!kui::native_pass::valid_part(part)) return;
        RuntimeState& s = rt();
        auto& h = s.hooks[part];
        if (!h.active) return;
        const auto* gf_api = native_pass_gf_api();
        if (gf_api && gf_api->unsubscribe) {
            for (size_t i = 0; i < h.call_count; ++i) {
                if (h.call_handles[i]) gf_api->unsubscribe(h.call_handles[i]);
                h.call_handles[i] = 0;
            }
        }
        h.call_count = 0;
        h.before.reset();
        h.after.reset();
        h.active = false;
        if (part == KILN_UI_NATIVE_PART_MAIN_MENU || part == KILN_UI_NATIVE_PART_LOADING) {
            s.frame_part_mask &= ~(1u << part);
            if (s.frame_part_mask == 0) {
                s.frame_before.reset();
                s.frame_after.reset();
            }
        }
    }

    bool hint_count_read(uint8_t& out) override {
        const Layout& L = rt().L;
        if (!L.hint_guard_ok) return false;
        const uintptr_t owner = read_ui_owner();
        if (!owner) return false;
        return peek(owner + static_cast<uintptr_t>(L.hint_count), out);
    }

    bool hint_count_write(uint8_t value) override {
        const Layout& L = rt().L;
        if (!L.hint_guard_ok) return false;
        const uintptr_t owner = read_ui_owner();
        if (!owner) return false;
        return poke(owner + static_cast<uintptr_t>(L.hint_count), value);
    }

    bool begin_layer(void* layer_buf, void* root_buf, std::string_view name, uint8_t full_screen,
                     uint32_t layer_order) override {
        const auto* gf_api = native_pass_gf_api();
        if (!gf_api || !gf::skills::uiLayerBegin::is_resolved(gf_api) || !gf::skills::uiLayerEnd::is_resolved(gf_api) ||
            !gf::ui::frameEnd::is_resolved(gf_api) || !gf::ui::uiScopeOpen::is_resolved(gf_api))
            return false;
        std::memset(layer_buf, 0, kui::native_pass::kLayerSlotBytes);
        std::memset(root_buf, 0, kui::native_pass::kRootSlotBytes);
        GameText gt = rt().strings.make(name);
        if (!gf::skills::uiLayerBegin::call(gf_api, g_owner, layer_buf, &gt, full_screen ? 1u : 0u, layer_order, -1, 0)
                 .ok())
            return false;
        if (!gf::ui::uiScopeOpen::call(gf_api, g_owner, root_buf, &gt).ok()) {
            (void)gf::skills::uiLayerEnd::call(gf_api, g_owner, layer_buf);
            return false;
        }
        if (full_screen && gf::ui::fillWidget::is_resolved(gf_api)) {
            (void)gf::ui::fillWidget::call(gf_api, g_owner, root_buf);
        }
        return true;
    }

    void end_layer(void* layer_buf, void* root_buf) override {
        const auto* gf_api = native_pass_gf_api();
        if (!gf_api) return;
        (void)gf::ui::frameEnd::call(gf_api, g_owner, root_buf);
        (void)gf::skills::uiLayerEnd::call(gf_api, g_owner, layer_buf);
    }

    bool begin_box(void* box_buf, float x, float y, float w, float h, uint64_t key, float out_rect[4]) override {
        const auto* gf_api = native_pass_gf_api();
        const Layout& L = rt().L;
        if (!gf_api || !gf::ui::childFrame::is_resolved(gf_api) || !gf::ui::frameEnd::is_resolved(gf_api) ||
            !gf::ui::frameSetSize::is_resolved(gf_api) || L.scope_node <= 0 ||
            static_cast<size_t>(L.scope_node) > kui::native_pass::kBoxSlotBytes - sizeof(uintptr_t) ||
            L.node_pos <= 0 || L.node_rect <= 0)
            return false;
        std::memset(box_buf, 0, kui::native_pass::kBoxSlotBytes);
        if (!gf::ui::childFrame::call(gf_api, g_owner, box_buf, key).ok()) return false;
        uintptr_t node = 0;
        if (!peek(reinterpret_cast<uintptr_t>(box_buf) + static_cast<uintptr_t>(L.scope_node), node) || !node ||
            !gf::ui::frameSetSize::call(gf_api, g_owner, reinterpret_cast<void*>(node), pack_f2(w, h)).ok() ||
            !poke(node + static_cast<uintptr_t>(L.node_pos), pack_f2(x, y))) {
            end_box(box_buf);
            return false;
        }
        {
            if (out_rect && L.node_rect) {
                std::array<float, 4> r{x, y, w, h};
                if (peek(node + static_cast<uintptr_t>(L.node_rect), r)) std::memcpy(out_rect, r.data(), sizeof(r));
            }
        }
        return true;
    }

    void end_box(void* box_buf) override {
        const auto* gf_api = native_pass_gf_api();
        if (!gf_api) return;
        (void)gf::ui::frameEnd::call(gf_api, g_owner, box_buf);
    }

    bool begin_scroll(void* scroll_buf, uint64_t state_key, float x, float y, float w, float h, float speed,
                      float* in_out_offset) override {
        const auto* gf_api = native_pass_gf_api();
        const Layout& L = rt().L;
        if (!gf_api || !gf::ui::scrollParamsInit::is_resolved(gf_api) ||
            !gf::ui::scrollLayoutBegin::is_resolved(gf_api) || !gf::ui::scrollLayoutEnd::is_resolved(gf_api) ||
            !gf::ui::frameState::is_resolved(gf_api) || !gf::ui::vstack::is_resolved(gf_api))
            return false;
        auto* slot = new (scroll_buf) ScrollSlot{};
        if (!gf::ui::stateIsNew::is_resolved(gf_api) || !gf::ui::stateNop::address(gf_api)) return false;
        float rect[4]{};
        if (!begin_box(slot->outer, x, y, w, h, state_key, rect)) return false;
        slot->outer_open = true;

        uintptr_t node = 0;
        if (!peek(reinterpret_cast<uintptr_t>(slot->outer) + static_cast<uintptr_t>(L.scope_node), node) || !node) {
            end_scroll(scroll_buf);
            return false;
        }
        void* nop_fn = reinterpret_cast<void*>(gf::ui::stateNop::address(gf_api));
        auto st = gf::ui::frameState::call(gf_api, g_owner, reinterpret_cast<void*>(node), state_key,
                                           static_cast<uint32_t>(sizeof(float)), nop_fn, 1u);
        if (!st.ok() || !st.value) {
            end_scroll(scroll_buf);
            return false;
        }
        slot->state = st.value;
        const auto fresh = gf::ui::stateIsNew::call(gf_api, g_owner, slot->state);
        if (!fresh.ok() || (fresh.value && !poke(reinterpret_cast<uintptr_t>(slot->state), *in_out_offset))) {
            end_scroll(scroll_buf);
            return false;
        }

        if (!gf::ui::scrollParamsInit::call(gf_api, g_owner, slot->params).ok()) {
            end_scroll(scroll_buf);
            return false;
        }
        if (gf::ui::scrollbarParamsInit::is_resolved(gf_api))
            (void)gf::ui::scrollbarParamsInit::call(gf_api, g_owner, slot->bar);
        if (!gf::ui::scrollLayoutBegin::call(gf_api, g_owner, slot->layout, 1u, slot->state, nullptr, slot->params)
                 .ok()) {
            end_scroll(scroll_buf);
            return false;
        }
        slot->scroll_open = true;
        if (speed > 0.0f && gf::ui::scrollLayoutSetSpeed::is_resolved(gf_api)) {
            (void)gf::ui::scrollLayoutSetSpeed::call(gf_api, g_owner, slot->layout, speed);
        }
        if (!gf::ui::vstack::call(gf_api, g_owner, slot->inner, 0.0f).ok()) {
            end_scroll(scroll_buf);
            return false;
        }
        slot->inner_open = true;
        peek(reinterpret_cast<uintptr_t>(slot->state), *in_out_offset);
        return true;
    }

    void end_scroll(void* scroll_buf) override {
        const auto* gf_api = native_pass_gf_api();
        auto* slot = reinterpret_cast<ScrollSlot*>(scroll_buf);
        if (gf_api) {
            if (slot->inner_open) {
                (void)gf::ui::frameEnd::call(gf_api, g_owner, slot->inner);
                slot->inner_open = false;
            }
            if (slot->scroll_open) {
                (void)gf::ui::scrollLayoutEnd::call(gf_api, g_owner, slot->layout);
                slot->scroll_open = false;
            }
            if (slot->outer_open) {
                end_box(slot->outer);
                slot->outer_open = false;
            }
        }
    }

    bool push_draw_order(void* order_buf, const KilnUiNativeDrawOrder& order) override {
        auto* saved = new (order_buf) SavedDrawOrder{};
        saved->mode = order.mode;
        const auto* gf_api = native_pass_gf_api();
        const Layout& L = rt().L;

        if (order.mode == KILN_UI_NATIVE_ORDER_SUB_LAYER) {
            if (!gf_api || !gf::ui::subLayerPush::is_resolved(gf_api) || !gf::ui::subLayerPop::is_resolved(gf_api))
                return false;
            if (!gf::ui::subLayerPush::call(gf_api, g_owner, saved->sub_scratch, order.sub_layer).ok()) return false;
            saved->active = true;
            return true;
        }

        if (!L.draw_order_ok) return false;
        void* ctx = read_ui_context();
        if (!ctx) return false;
        const uintptr_t ctx_a = reinterpret_cast<uintptr_t>(ctx);
        uint32_t kind = 0;
        uintptr_t dl = 0;
        if (!peek(ctx_a + static_cast<uintptr_t>(L.ctx_kind), kind) ||
            kind != static_cast<uint32_t>(L.ctx_kind_draw))
            return true;  // layout pass: no draw list to mutate; pop is a clean no-op
        if (!peek(ctx_a + static_cast<uintptr_t>(L.ctx_draw_list), dl) || !dl) return true;

        uint16_t cur_ctx_key = 0, cur_dl_key = 0;
        if (!peek(ctx_a + static_cast<uintptr_t>(L.ctx_draw_key), cur_ctx_key)) return false;
        if (!peek(dl + static_cast<uintptr_t>(L.dl_draw_key), cur_dl_key)) return false;

        uint16_t target_key = order.draw_key;
        if (order.mode == KILN_UI_NATIVE_ORDER_UNDER_LAYER) {
            if ((cur_ctx_key & 0xffu) != 0x80u || cur_dl_key != cur_ctx_key) return true;
            const uint16_t layer_key = find_layer_draw_key(ctx, kui::native_pass::sv(order.target_layer),
                                                           order.window_id);
            if (!layer_key || cur_ctx_key < layer_key) return true;  // target layer absent or already above
            target_key = static_cast<uint16_t>(layer_key - 1u);
        }

        saved->ctx = ctx;
        saved->draw_list = reinterpret_cast<void*>(dl);
        saved->prev_ctx_key = cur_ctx_key;
        saved->prev_dl_key = cur_dl_key;
        poke(ctx_a + static_cast<uintptr_t>(L.ctx_draw_key), target_key);
        poke(dl + static_cast<uintptr_t>(L.dl_draw_key), target_key);
        poke(dl + static_cast<uintptr_t>(L.dl_batch_flag), uint8_t{0});
        saved->active = true;
        return true;
    }

    void pop_draw_order(void* order_buf) override {
        auto* saved = reinterpret_cast<SavedDrawOrder*>(order_buf);
        if (!saved->active) return;
        saved->active = false;
        if (saved->mode == KILN_UI_NATIVE_ORDER_SUB_LAYER) {
            if (const auto* gf_api = native_pass_gf_api())
                (void)gf::ui::subLayerPop::call(gf_api, g_owner, saved->sub_scratch);
            return;
        }
        const Layout& L = rt().L;
        if (saved->ctx && L.ctx_draw_key)
            poke(reinterpret_cast<uintptr_t>(saved->ctx) + static_cast<uintptr_t>(L.ctx_draw_key),
                 saved->prev_ctx_key);
        if (saved->draw_list && L.dl_draw_key) {
            const uintptr_t dl = reinterpret_cast<uintptr_t>(saved->draw_list);
            poke(dl + static_cast<uintptr_t>(L.dl_draw_key), saved->prev_dl_key);
            if (L.dl_batch_flag) poke(dl + static_cast<uintptr_t>(L.dl_batch_flag), uint8_t{0});
        }
    }

    KilnResult draw_rect(float x, float y, float w, float h, uint32_t rgba, float brightness) override {
        return draw_image(x, y, w, h, 0u, rgba, brightness);
    }

    KilnResult draw_fancy_box(float x, float y, float w, float h, uint32_t style, float alpha) override {
        const auto* gf_api = native_pass_gf_api();
        if (!gf_api || !gf::ui::fancyBox::is_resolved(gf_api)) return KILN_ERR_UNAVAILABLE;
        alignas(16) uint8_t box[kui::native_pass::kBoxSlotBytes]{};
        float rect[4]{};
        if (!begin_box(box, x, y, w, h, 0, rect)) return KILN_ERR_UNAVAILABLE;
        alignas(16) uint8_t params[kFancyBoxDescBytes]{};
        const uint32_t st = style ? style : 8u;
        std::memcpy(params, &st, sizeof(st));
        std::memcpy(params + kFancyBoxAlphaOff, &alpha, sizeof(alpha));
        const auto r = gf::ui::fancyBox::call(gf_api, g_owner, box, params);
        end_box(box);
        return r.ok() ? KILN_OK : KILN_ERR_INTERNAL;
    }

    KilnResult draw_nine_slice(float x, float y, float w, float h, const KilnUiNativeImageRef& ref,
                               const float borders[4], uint32_t rgba, float brightness) override {
        const auto* gf_api = native_pass_gf_api();
        if (!gf_api || !gf::ui::nineSlice::is_resolved(gf_api)) return KILN_ERR_UNAVAILABLE;
        alignas(16) uint8_t box[kui::native_pass::kBoxSlotBytes]{};
        float rect[4]{x, y, w, h};
        if (!begin_box(box, x, y, w, h, 0, rect)) return KILN_ERR_UNAVAILABLE;
        const auto r = gf::ui::nineSlice::call(gf_api, g_owner, box, rect, ref.bytes, borders,
                                               pack_colour(rgba, brightness));
        end_box(box);
        return r.ok() ? KILN_OK : KILN_ERR_INTERNAL;
    }

    const uint8_t* text_style(const KilnUiNativeTextStyle& style) {
        const Layout& L = rt().L;
        uint8_t* bundle = read_ui_bundle();
        if (!bundle || (!style.flags && !L.label_style)) return nullptr;
        uint32_t label_style = static_cast<uint32_t>(L.label_style);
        if (style.flags && !bundle_fields_.style_offset(style.flags, label_style)) return nullptr;
        return bundle + label_style;
    }

    static void apply_text_style(uint8_t* label, const KilnUiNativeTextStyle& style) {
        // The flag also selects the player's text scale when resolving the layout.
        label[kLabelCustomColorFlagOff] = 1;
        std::memcpy(label + kLabelColorRgbaOff, &style.rgba, sizeof(style.rgba));
        std::memcpy(label + kLabelColorAlphaOff, &style.alpha, sizeof(style.alpha));
    }

    KilnResult measure_text(std::string_view text, float width, const KilnUiNativeTextStyle& style,
                            float out[2]) override {
        const auto* api = native_pass_gf_api();
        const Layout& L = rt().L;
        void* app{};
        if (!api || !L.measure_ok || !gf::ui::nativeTextLine::is_resolved(api) ||
            !gf::ui::nativeTextLayout::is_resolved(api) || !peek(L.ui_app, app) || !app) return KILN_ERR_UNAVAILABLE;
        const auto* font = text_style(style);
        if (!font) return KILN_ERR_UNAVAILABLE;

        // The line constructor closes its own child scope. Use its actual style and font overrides, then
        // ask the same layout cache as NativeTextDraw, without emitting a label or retaining the text.
        const GameText gt{text.data(), text.size(), fnv64_signed(text)};
        alignas(16) uint8_t label[kLabelDescBytes]{};
        if (!gf::ui::nativeTextLine::call(api, g_owner, label, &gt, font, style.variant).ok()) return KILN_ERR_INTERNAL;
        apply_text_style(label, style);
        auto* options = label + L.text_options;
        const float bounds[]{width, 0.f, width, 0.f};
        std::memcpy(options, bounds, sizeof bounds);
        const auto result = gf::ui::nativeTextLayout::call(api, g_owner, app, &gt, options);
        std::array<float, 2> size{};
        if (!result.ok() || !result.value ||
            !peek(reinterpret_cast<uintptr_t>(result.value) + L.layout_width, size) ||
            !std::isfinite(size[0]) || !std::isfinite(size[1]) || size[0] < 0 || size[1] < 0) return KILN_ERR_UNAVAILABLE;
        out[0] = size[0];
        out[1] = size[1];
        return KILN_OK;
    }

    KilnResult draw_text(float x, float y, float w, float h, std::string_view text,
                         const KilnUiNativeTextStyle& style) override {
        const auto* gf_api = native_pass_gf_api();
        const Layout& L = rt().L;
        if (!gf_api || !gf::ui::nativeTextLine::is_resolved(gf_api) || !gf::ui::nativeTextDraw::is_resolved(gf_api))
            return KILN_ERR_UNAVAILABLE;
        const auto* font = text_style(style);
        if (!font) return KILN_ERR_UNAVAILABLE;

        alignas(16) uint8_t box[kui::native_pass::kBoxSlotBytes]{};
        float rect[4]{};
        if (!begin_box(box, x, y, w, h, 0, rect)) return KILN_ERR_UNAVAILABLE;

        const GameText gt = rt().strings.make(text);
        alignas(16) uint8_t label[kLabelDescBytes]{};
        const auto lr = gf::ui::nativeTextLine::call(gf_api, g_owner, label, &gt, font,
                                                     style.variant);
        if (lr.ok()) {
            const uint16_t align_word = style.align == KILN_UI_NATIVE_ALIGN_CENTER ? 0x0202u
                                        : style.align == KILN_UI_NATIVE_ALIGN_RIGHT ? 0x0203u
                                                                                    : 0x0201u;
            uintptr_t handle = 0;
            if (peek(reinterpret_cast<uintptr_t>(label) + static_cast<uintptr_t>(L.scope_node), handle) && handle &&
                style.align != KILN_UI_NATIVE_ALIGN_LEFT) {
                poke(handle + kNodeAlignOff, align_word);
                poke(handle + kNodeAnchorOff, pack_f2(1.0f, 0.0f));
            }
            apply_text_style(label, style);
            (void)gf::ui::nativeTextDraw::call(gf_api, g_owner, label);
        }
        end_box(box);
        return lr.ok() ? KILN_OK : KILN_ERR_INTERNAL;
    }

    KilnResult draw_image(float x, float y, float w, float h, uint32_t image_id, uint32_t rgba,
                          float brightness) override {
        const auto* gf_api = native_pass_gf_api();
        if (!gf_api || !gf::ui::drawImageColour::is_resolved(gf_api)) return KILN_ERR_UNAVAILABLE;
        alignas(16) uint8_t box[kui::native_pass::kBoxSlotBytes]{};
        float rect[4]{x, y, w, h};
        if (!begin_box(box, x, y, w, h, 0, rect)) return KILN_ERR_UNAVAILABLE;
        const auto r = gf::ui::drawImageColour::call(gf_api, g_owner, box, rect, image_id,
                                                     pack_colour(rgba, brightness));
        end_box(box);
        return r.ok() ? KILN_OK : KILN_ERR_INTERNAL;
    }

    KilnResult draw_picture(KilnOwner owner, KilnHandle picture, float x, float y, float w, float h,
                            uint32_t rgba, float brightness) override {
        const auto* api = native_pass_gf_api();
        if (!api || !gf::ui::drawImageColour::is_resolved(api)) return KILN_ERR_UNAVAILABLE;
        alignas(16) uint8_t box[kui::native_pass::kBoxSlotBytes]{};
        float rect[4]{x, y, w, h};
        if (!begin_box(box, x, y, w, h, 0, rect)) return KILN_ERR_UNAVAILABLE;
        KilnResult result = KILN_OK;
        try {
            const auto id = native_images::picture_resolve(owner, picture, box);
            if (id && !gf::ui::drawImageColour::call(api, g_owner, box, rect, id, pack_colour(rgba, brightness)).ok())
                result = KILN_ERR_INTERNAL;
        } catch (...) { result = KILN_ERR_INTERNAL; }
        end_box(box);
        return result;
    }

    KilnResult resolve_image(const KilnUiNativeImageRef& ref, uint32_t& out_image_id) override {
        out_image_id = 0;
        const auto* gf_api = native_pass_gf_api();
        if (!gf_api) return KILN_ERR_UNAVAILABLE;
        if (gf::ui::image::is_resolved(gf_api)) {
            void* ctx = read_ui_context();
            if (!ctx) return KILN_ERR_UNAVAILABLE;
            alignas(16) uint8_t tmp[16]{};
            const auto r = gf::ui::image::call(gf_api, g_owner, ctx, tmp, ref.bytes);
            if (r.ok() && r.value) {
                uint32_t id = 0;
                if (peek(reinterpret_cast<uintptr_t>(r.value), id)) {
                    out_image_id = id;
                    return KILN_OK;
                }
            }
        }
        if (gf::ui::resolveAssetSpec::is_resolved(gf_api)) {
            const auto r = gf::ui::resolveAssetSpec::call(gf_api, g_owner, read_ui_context(), ref.bytes, 1u);
            if (r.ok()) {
                out_image_id = r.value;
                return KILN_OK;
            }
        }
        return KILN_ERR_UNAVAILABLE;
    }

    KilnResult draw_image_ref(float x, float y, float w, float h, const KilnUiNativeImageRef& ref,
                              const float* uv_rect, uint32_t rgba, float brightness) override {
        uint32_t image_id = 0;
        const KilnResult rr = resolve_image(ref, image_id);
        if (rr != KILN_OK) return rr;
        if (!uv_rect) return draw_image(x, y, w, h, image_id, rgba, brightness);
        const auto* gf_api = native_pass_gf_api();
        if (!gf_api || !gf::ui::drawImageSubUv::is_resolved(gf_api)) return KILN_ERR_UNAVAILABLE;
        alignas(16) uint8_t box[kui::native_pass::kBoxSlotBytes]{};
        float rect[4]{x, y, w, h};
        if (!begin_box(box, x, y, w, h, 0, rect)) return KILN_ERR_UNAVAILABLE;
        const auto r = gf::ui::drawImageSubUv::call(gf_api, g_owner, box, rect, image_id,
                                                    pack_f2(uv_rect[0], uv_rect[1]), pack_f2(uv_rect[2], uv_rect[3]),
                                                    pack_colour(rgba, brightness));
        end_box(box);
        return r.ok() ? KILN_OK : KILN_ERR_INTERNAL;
    }

    KilnResult draw_button(float x, float y, float w, float h, std::string_view label, uint32_t flags,
                           uint8_t& out_clicked) override {
        out_clicked = 0;
        const auto* gf_api = native_pass_gf_api();
        if (!gf_api || !gf::ui::button::is_resolved(gf_api)) return KILN_ERR_UNAVAILABLE;
        alignas(16) uint8_t box[kui::native_pass::kBoxSlotBytes]{};
        float rect[4]{};
        if (!begin_box(box, x, y, w, h, 0, rect)) return KILN_ERR_UNAVAILABLE;
        alignas(16) uint8_t btn[kButtonDescBytes]{};
        const GameText gt = rt().strings.make(label);
        const uint32_t mode = 0x10202u;
        const uint16_t flags_w = 0x100u;
        const uint32_t style = 3u;
        const float px = 10.0f, py = 5.0f, alpha = 1.0f;
        std::memcpy(btn + kButtonModeOff, &mode, sizeof(mode));
        std::memcpy(btn + kButtonFlagsOff, &flags_w, sizeof(flags_w));
        btn[kButtonHighlightOff] = (flags & KILN_UI_NATIVE_WIDGET_HIGHLIGHTED) ? 1u : 0u;
        std::memcpy(btn + kButtonStyleOff, &style, sizeof(style));
        std::memcpy(btn + kButtonPadXOff, &px, sizeof(px));
        std::memcpy(btn + kButtonPadYOff, &py, sizeof(py));
        std::memcpy(btn + kButtonAlphaOff, &alpha, sizeof(alpha));
        btn[kButtonInteractiveOff] = (flags & KILN_UI_NATIVE_WIDGET_DISABLED) ? 0u : 1u;
        std::memcpy(btn + kButtonLabelOff, &gt, sizeof(gt));
        const auto r = gf::ui::button::call(gf_api, g_owner, btn, btn + kButtonLabelOff);
        end_box(box);
        if (!r.ok()) return KILN_ERR_INTERNAL;
        out_clicked = r.value ? 1u : 0u;
        return KILN_OK;
    }

    KilnResult draw_slider(float x, float y, float w, float h, std::string_view label, float min_v, float max_v,
                           float& in_out_value, int32_t& in_out_state, uint32_t flags,
                           uint8_t& out_changed) override {
        out_changed = 0;
        const auto* gf_api = native_pass_gf_api();
        if (!gf_api || !gf::ui::slider::is_resolved(gf_api)) return KILN_ERR_UNAVAILABLE;
        alignas(16) uint8_t box[kui::native_pass::kBoxSlotBytes]{};
        float rect[4]{};
        if (!begin_box(box, x, y, w, h, 0, rect)) return KILN_ERR_UNAVAILABLE;
        alignas(16) uint8_t cfg[kSliderDescBytes]{};
        const GameText gt = rt().strings.make(label);
        std::memcpy(cfg + kSliderLabelOff, &gt, sizeof(gt));
        std::memcpy(cfg + kSliderMinOff, &min_v, sizeof(min_v));
        std::memcpy(cfg + kSliderMaxOff, &max_v, sizeof(max_v));
        cfg[kSliderInteractiveOff] = (flags & KILN_UI_NATIVE_WIDGET_DISABLED) ? 0u : 1u;
        cfg[kSliderFlagOff] = 1u;
        const uint32_t steps = 1u;  // smooth steps; > 16 marks asserts SmallDynamicArray in game
        const float factor = 0.45f;
        std::memcpy(cfg + kSliderStepsOff, &steps, sizeof(steps));
        std::memcpy(cfg + kSliderWidthOff, &factor, sizeof(factor));
        const auto r = gf::ui::slider::call(gf_api, g_owner, cfg, &in_out_value, &in_out_state);
        end_box(box);
        if (!r.ok()) return KILN_ERR_INTERNAL;
        out_changed = r.value ? 1u : 0u;
        return KILN_OK;
    }

    KilnResult draw_toggle(float x, float y, float w, float h, std::string_view label, std::string_view off_label,
                           std::string_view on_label, uint8_t& in_out_value, uint32_t flags,
                           uint8_t& out_changed) override {
        out_changed = 0;
        const auto* gf_api = native_pass_gf_api();
        if (!gf_api || !gf::ui::settingOptionBool::is_resolved(gf_api)) return KILN_ERR_UNAVAILABLE;
        alignas(16) uint8_t box[kui::native_pass::kBoxSlotBytes]{};
        float rect[4]{};
        if (!begin_box(box, x, y, w, h, 0, rect)) return KILN_ERR_UNAVAILABLE;
        alignas(16) uint8_t desc[kOptionDescBytes]{};
        const uint32_t c0 = 0u, c1 = 1u;
        const GameText gt0 = rt().strings.make(off_label.empty() ? "Off" : off_label);
        const GameText gt1 = rt().strings.make(on_label.empty() ? "On" : on_label);
        const GameText gtl = rt().strings.make(label);
        std::memcpy(desc + kOptionChoice0ValOff, &c0, sizeof(c0));
        std::memcpy(desc + kOptionChoice0LabelOff, &gt0, sizeof(gt0));
        std::memcpy(desc + kOptionChoice1ValOff, &c1, sizeof(c1));
        std::memcpy(desc + kOptionChoice1LabelOff, &gt1, sizeof(gt1));
        desc[kOptionCountOff] = 2u;
        std::memcpy(desc + kOptionLabelOff, &gtl, sizeof(gtl));
        desc[kOptionArrowsOff] = 1u;
        desc[kOptionInteractiveOff] = (flags & KILN_UI_NATIVE_WIDGET_DISABLED) ? 0u : 1u;
        uint8_t v = in_out_value ? 1u : 0u;
        const auto r = gf::ui::settingOptionBool::call(gf_api, g_owner, desc, &v);
        end_box(box);
        if (!r.ok()) return KILN_ERR_INTERNAL;
        in_out_value = v;
        out_changed = r.value ? 1u : 0u;
        return KILN_OK;
    }

    KilnResult draw_text_field(const KilnUiNativeTextField& field, char* buf, size_t buf_cap, size_t& in_out_len,
                               uint32_t& out_event) override {
        out_event = KILN_UI_NATIVE_TEXT_NONE;
        const auto* gf_api = native_pass_gf_api();
        const Layout& L = rt().L;
        if (!gf_api) return KILN_ERR_UNAVAILABLE;

        forget_edit();
        const uintptr_t owner_before = read_ui_owner();
        if (!owner_before || !L.owner_text_input || !L.chat_state_hash || !L.chat_editing) return KILN_ERR_UNAVAILABLE;
        uint8_t was_editing = 0;
        if (owner_before && L.owner_text_input)
            peek(owner_before + static_cast<uintptr_t>(L.owner_text_input), was_editing);
        const uint64_t effective_cap =
            field.max_chars > 0 ? std::min<uint64_t>(static_cast<uint64_t>(field.max_chars) + 1u, buf_cap) : buf_cap;

        if ((field.flags & KILN_UI_NATIVE_TEXT_INLINE) != 0) {
            if (!gf::chat::textInputProcess::is_resolved(gf_api) || L.chat_buf <= 0 ||
                static_cast<size_t>(L.chat_buf) > kInlineTextWidgetBytes - sizeof(void*)) return KILN_ERR_UNAVAILABLE;
            alignas(16) uint8_t box[kInlineTextWidgetBytes]{};
            float rect[4]{};
            if (!begin_box(box, field.x, field.y, field.width, field.height, 0, rect)) return KILN_ERR_UNAVAILABLE;
            struct {
                char* data;
                uint64_t len;
                uint64_t cap;
            } str_buf{buf, in_out_len, effective_cap > 0 ? effective_cap - 1 : 0};
            auto* str_ptr = &str_buf;
            const uint64_t cap_field = str_buf.cap;
            if (static_cast<size_t>(L.chat_buf) + sizeof(void*) <= sizeof(box))
                std::memcpy(box + L.chat_buf, &str_ptr, sizeof(str_ptr));
            std::memcpy(box + kInlineTextCapOff, &cap_field, sizeof(cap_field));
            box[kInlineTextModeOff] = (field.flags & KILN_UI_NATIVE_TEXT_PASSWORD) ? 1u : 0u;
            uint32_t result[2]{};
            const GameText lbl = rt().strings.make(kui::native_pass::sv(field.title));
            const auto r = gf::chat::textInputProcess::call(gf_api, g_owner, box, result, &lbl, 0u);
            if (gf::chat::textInputState::is_resolved(gf_api) && L.chat_state_hash) {
                const auto sr = gf::chat::textInputState::call(gf_api, g_owner, box, L.chat_state_hash, 1u);
                if (sr.ok() && sr.value) {
                    rt().active_edit_state = static_cast<uint8_t*>(sr.value);
                    rt().active_edit_owner = owner_before;
                }
            }
            end_box(box);
            if (owner_before && L.owner_text_input && !was_editing) {
                uint8_t now_editing = 0;
                if (peek(owner_before + static_cast<uintptr_t>(L.owner_text_input), now_editing) && now_editing)
                    rt().active_text_input_owner = owner_before;
            }
            if (!r.ok()) return KILN_ERR_INTERNAL;
            in_out_len = std::min(static_cast<size_t>(str_buf.len), buf_cap - 1);
            buf[in_out_len] = '\0';
            if (result[0] == 1u) out_event = KILN_UI_NATIVE_TEXT_CONFIRMED;
            else if (result[0] == 2u) out_event = KILN_UI_NATIVE_TEXT_CANCELLED;
            return KILN_OK;
        }

        // Modal text input dialog (ui.dialogInit + ui.textInputDialog, after Greeneye Find / Auto Loot ui.cpp).
        if (!gf::ui::dialogInit::is_resolved(gf_api) || !gf::ui::textInputDialog::is_resolved(gf_api))
            return KILN_ERR_UNAVAILABLE;
        alignas(16) uint8_t desc[kDialogDescBytes]{};
        if (!gf::ui::dialogInit::call(gf_api, g_owner, desc).ok()) return KILN_ERR_INTERNAL;

        struct {
            char* data;
            uint64_t len;
            uint64_t cap;
            void* extra0;
            void* extra1;
        } text_buf{buf, in_out_len, effective_cap, nullptr, nullptr};
        auto* tb_ptr = &text_buf;
        std::memcpy(desc + kDialogTextPtrOff, &tb_ptr, sizeof(tb_ptr));

        const GameText title = rt().strings.make(kui::native_pass::sv(field.title));
        const GameText init_text = rt().strings.make(std::string_view(buf, in_out_len));
        std::memcpy(desc + kDialogTitleOff, &title, sizeof(title));
        std::memcpy(desc + kDialogInitTextOff, &init_text, sizeof(init_text));
        const float dlg_w = field.width > 0.0f ? field.width : 800.0f;
        std::memcpy(desc + kDialogWidthOff, &dlg_w, sizeof(dlg_w));

        auto init_btn = [](uint8_t* b, const GameText& lbl) {
            std::memset(b, 0, kButtonDescBytes);
            const uint32_t mode = 0x10202u;
            const uint16_t fl = 0x100u;
            const uint32_t st = 3u;
            const float px = 10.0f, py = 5.0f, a = 1.0f;
            std::memcpy(b + kButtonModeOff, &mode, sizeof(mode));
            std::memcpy(b + kButtonFlagsOff, &fl, sizeof(fl));
            std::memcpy(b + kButtonStyleOff, &st, sizeof(st));
            std::memcpy(b + kButtonPadXOff, &px, sizeof(px));
            std::memcpy(b + kButtonPadYOff, &py, sizeof(py));
            std::memcpy(b + kButtonAlphaOff, &a, sizeof(a));
            b[kButtonInteractiveOff] = 1u;
            std::memcpy(b + kButtonLabelOff, &lbl, sizeof(lbl));
        };
        auto add_btn = [](uint8_t* d, uint8_t* b) {
            uint8_t** data = nullptr;
            uint64_t count = 0, cap = 0;
            std::memcpy(&data, d + kDialogButtonsDataOff, sizeof(data));
            std::memcpy(&count, d + kDialogButtonsCountOff, sizeof(count));
            std::memcpy(&cap, d + kDialogButtonsCapOff, sizeof(cap));
            if (!data || count >= cap) return;
            data[count++] = b;
            std::memcpy(d + kDialogButtonsCountOff, &count, sizeof(count));
        };
        alignas(16) uint8_t confirm_btn[kButtonDescBytes]{};
        alignas(16) uint8_t cancel_btn[kButtonDescBytes]{};
        const std::string_view ok_sv = kui::native_pass::sv(field.confirm_label);
        const std::string_view cancel_sv = kui::native_pass::sv(field.cancel_label);
        init_btn(confirm_btn, rt().strings.make(ok_sv.empty() ? "Confirm" : ok_sv));
        init_btn(cancel_btn, rt().strings.make(cancel_sv.empty() ? "Cancel" : cancel_sv));
        add_btn(desc, confirm_btn);
        add_btn(desc, cancel_btn);

        const uint64_t max_length = effective_cap - 1;
        std::memcpy(desc + kDialogMaxLength, &max_length, sizeof(max_length));
        desc[kDialogPassword] = (field.flags & KILN_UI_NATIVE_TEXT_PASSWORD) != 0;
        rt().drawing_own_dialog = true;
        const auto dr = gf::ui::textInputDialog::call(gf_api, g_owner, desc);
        rt().drawing_own_dialog = false;
        if (owner_before && L.owner_text_input && !was_editing) {
            uint8_t now_editing = 0;
            if (peek(owner_before + static_cast<uintptr_t>(L.owner_text_input), now_editing) && now_editing)
                rt().active_text_input_owner = owner_before;
        }
        if (!dr.ok()) return KILN_ERR_INTERNAL;
        in_out_len = std::min(static_cast<size_t>(text_buf.len), buf_cap - 1);
        buf[in_out_len] = '\0';
        int32_t code = dr.value;
        if (code == 0 && confirm_btn[kButtonClickedOff]) code = 2;
        if (code == 0 && cancel_btn[kButtonClickedOff]) code = 1;
        if (code == 1) out_event = KILN_UI_NATIVE_TEXT_CANCELLED;
        else if (code == 2) out_event = KILN_UI_NATIVE_TEXT_CONFIRMED;
        else out_event = KILN_UI_NATIVE_TEXT_NONE;
        return KILN_OK;
    }

    KilnResult set_text_field_value(std::string_view text) override {
        const auto* gf_api = native_pass_gf_api();
        const Layout& L = rt().L;
        if (!gf_api || !gf::ui::editTextSet::is_resolved(gf_api)) return KILN_ERR_UNAVAILABLE;
        uint8_t* state = rt().active_edit_state;
        const uintptr_t owner = read_ui_owner();
        if (!state || !owner || owner != rt().active_edit_owner) return KILN_ERR_NOT_FOUND;
        Utf8Slice slice{text.data(), text.size()};
        alignas(16) uint8_t result[kEditSetTextResultBytes]{};
        const auto r = gf::ui::editTextSet::call(gf_api, g_owner, result, state + L.chat_edit, &slice);
        return (r.ok() && result[0] == 0u) ? KILN_OK : KILN_ERR_INTERNAL;
    }

    KilnResult release_text_input() override {
        if (!rt().active_edit_state && !rt().active_edit_owner && !rt().active_text_input_owner) return KILN_OK;
        const auto* gf_api = native_pass_gf_api();
        const Layout& L = rt().L;
        const uintptr_t owner = read_ui_owner();
        uint8_t* state = rt().active_edit_state;
        if (state && owner && owner == rt().active_edit_owner) {
            uint8_t editing = 0;
            const uintptr_t st_addr = reinterpret_cast<uintptr_t>(state);
            if (peek(st_addr + static_cast<uintptr_t>(L.chat_editing), editing) && editing) {
                uint8_t osk = 0;
                if (peek(st_addr + static_cast<uintptr_t>(L.chat_editing) + 1, osk) && osk && gf_api &&
                    gf::ui::closeKeyboard::is_resolved(gf_api)) {
                    void* app = nullptr;
                    uint32_t handle = 0;
                    if (peek(st_addr, app) && peek(st_addr + kEditStateHandleOff, handle))
                        (void)gf::ui::closeKeyboard::call(gf_api, g_owner, app, handle);
                    poke(st_addr + static_cast<uintptr_t>(L.chat_editing) + 1, uint8_t{0});
                }
                poke(st_addr + static_cast<uintptr_t>(L.chat_editing), uint8_t{0});
            }
        }
        // Only clear the UI owner's shared text-input flag when our dialog/field activated it (or captured its state).
        const bool owns_input = owner && owner == rt().active_text_input_owner;
        if (owns_input && L.owner_text_input) {
            uint8_t flag = 0;
            if (peek(owner + static_cast<uintptr_t>(L.owner_text_input), flag) && flag == 1u)
                poke(owner + static_cast<uintptr_t>(L.owner_text_input), uint8_t{0});
        }
        forget_edit();
        return KILN_OK;
    }

    void forget_edit() override {
        rt().drawing_own_dialog = false;
        rt().active_edit_state = nullptr;
        rt().active_edit_owner = 0;
        rt().active_text_input_owner = 0;
    }

    static uint16_t vk_to_hid(uint32_t vk) noexcept {
        if (vk >= 'A' && vk <= 'Z') return static_cast<uint16_t>(0x04 + vk - 'A');
        if (vk >= '1' && vk <= '9') return static_cast<uint16_t>(0x1e + vk - '1');
        if (vk == '0') return 0x27;
        if (vk >= VK_F1 && vk <= VK_F12) return static_cast<uint16_t>(0x3a + vk - VK_F1);
        if (vk >= VK_F13 && vk <= VK_F24) return static_cast<uint16_t>(0x68 + vk - VK_F13);
        if (vk >= VK_NUMPAD1 && vk <= VK_NUMPAD9) return static_cast<uint16_t>(0x59 + vk - VK_NUMPAD1);
        static constexpr struct { uint32_t vk; uint16_t hid; } kMap[] = {
            {VK_RETURN, 0x28}, {VK_ESCAPE, 0x29}, {VK_BACK, 0x2a}, {VK_TAB, 0x2b}, {VK_SPACE, 0x2c},
            {VK_OEM_MINUS, 0x2d}, {VK_OEM_PLUS, 0x2e}, {VK_OEM_4, 0x2f}, {VK_OEM_6, 0x30}, {VK_OEM_5, 0x31},
            {VK_OEM_1, 0x33}, {VK_OEM_7, 0x34}, {VK_OEM_3, 0x35}, {VK_OEM_COMMA, 0x36}, {VK_OEM_PERIOD, 0x37},
            {VK_OEM_2, 0x38}, {VK_CAPITAL, 0x39}, {VK_INSERT, 0x49}, {VK_HOME, 0x4a}, {VK_PRIOR, 0x4b},
            {VK_DELETE, 0x4c}, {VK_END, 0x4d}, {VK_NEXT, 0x4e}, {VK_RIGHT, 0x4f}, {VK_LEFT, 0x50},
            {VK_DOWN, 0x51}, {VK_UP, 0x52}, {VK_DIVIDE, 0x54}, {VK_MULTIPLY, 0x55}, {VK_SUBTRACT, 0x56},
            {VK_ADD, 0x57}, {VK_NUMPAD0, 0x62}, {VK_DECIMAL, 0x63},
        };
        for (const auto& m : kMap)
            if (m.vk == vk) return m.hid;
        return 0;
    }

    static void write_hint_record(uint8_t record[kHintRecordBytes], uint32_t vk, uint32_t mods) noexcept {
        std::memset(record, 0, kHintRecordBytes);
        auto put_key = [](uint8_t* op, uint16_t hid) {
            op[0] = 1u;
            std::memcpy(op + kHintRecordHidOff, &hid, sizeof(hid));
        };
        // KeyMods bits in Kiln.Api: 1 = Ctrl, 2 = Shift, 4 = Alt.
        const bool ctrl = (mods & 1u) != 0;
        const bool shift = (mods & 2u) != 0;
        const bool alt = (mods & 4u) != 0;
        int left = static_cast<int>(ctrl) + static_cast<int>(shift) + static_cast<int>(alt);
        uint8_t* mod_slot = record + kHintRecordOpBytes;
        auto emit_mod = [&](bool on, uint16_t hid) {
            if (!on) return;
            --left;
            if (!vk && left == 0) {
                put_key(record, hid);
                return;
            }
            put_key(mod_slot, hid);
            mod_slot += kHintRecordOpBytes;
        };
        emit_mod(ctrl, 0xe0);
        emit_mod(shift, 0xe1);
        emit_mod(alt, 0xe2);
        if (!vk) return;
        if (vk >= VK_LBUTTON && vk <= VK_XBUTTON2 && vk != VK_CANCEL) {
            const uint32_t btn = vk == VK_LBUTTON ? 1u : vk == VK_RBUTTON ? 2u : vk == VK_MBUTTON ? 3u
                                 : vk == VK_XBUTTON1 ? 4u : 5u;
            record[0] = 2u;
            std::memcpy(record + kHintRecordMouseBtnOff, &btn, sizeof(btn));
        } else {
            put_key(record, vk_to_hid(vk));
        }
    }

    KilnResult draw_key_hint(uint32_t vk, uint32_t mods, std::string_view label, uint8_t divider_before) override {
        const auto* gf_api = native_pass_gf_api();
        if (!gf_api || !gf::ui::hintStyleInit::is_resolved(gf_api)) return KILN_ERR_UNAVAILABLE;
        if (divider_before && gf::ui::hintDivider::is_resolved(gf_api)) {
            (void)gf::ui::hintDivider::call(gf_api, g_owner, 0.0f, 0.0f, 0.5f);
        }
        // Style layout and 0xc4 HID binding record after Greeneye game_hints.h / Air Time menu.h.
        alignas(16) uint8_t style[kHintStyleBytes]{};
        if (!gf::ui::hintStyleInit::call(gf_api, g_owner, style, true).ok()) return KILN_ERR_INTERNAL;
        style[kHintStyleFlag2fOff] = 0u;
        style[kHintStyleFlag4cOff] = 1u;
        const float alpha = 1.0f;
        const float key_size = 24.0f;
        const GameText gt = rt().strings.make(label);
        std::memcpy(style + kHintStyleAlphaOff, &alpha, sizeof(alpha));
        std::memcpy(style + kHintStyleKeySizeOff, &key_size, sizeof(key_size));
        std::memcpy(style + kHintStyleLabelOff, &gt, sizeof(gt));
        if (gf::ui::bindingRow::is_resolved(gf_api)) {
            alignas(16) uint8_t record[kHintRecordBytes]{};
            write_hint_record(record, vk, mods);
            const auto r = gf::ui::bindingRow::call(gf_api, g_owner, record, style);
            return r.ok() ? KILN_OK : KILN_ERR_INTERNAL;
        }
        if (gf::ui::hintRow::is_resolved(gf_api)) {
            const auto r = gf::ui::hintRow::call(gf_api, g_owner, static_cast<uint8_t>(vk & 0xffu), style);
            return r.ok() ? KILN_OK : KILN_ERR_INTERNAL;
        }
        return KILN_ERR_UNAVAILABLE;
    }
};

GameBackend& game_backend() {
    static auto* b = new GameBackend;
    return *b;
}

Core& core() {
    static auto* c = new Core(game_backend());
    return *c;
}

// ---- C ABI trampolines ----
KilnResult KILN_CALL t_status(KilnUiNativeStatus* out) { return core().status(out); }
KilnResult KILN_CALL t_subscribe(KilnOwner owner, uint32_t part, uint32_t phase, int32_t order, KilnUiNativeDrawFn fn,
                                 void* user, KilnUiNativeReleaseFn release, KilnHandle* out_handle) {
    return core().subscribe(owner, part, phase, order, fn, user, release, out_handle);
}
KilnResult KILN_CALL t_unsubscribe(KilnHandle handle) { return core().unsubscribe(handle); }
KilnResult KILN_CALL t_list_passes(KilnOwner filter_owner, KilnUiNativePassInfo* out, uint32_t cap,
                                   uint32_t* out_count) {
    return core().list_passes(filter_owner, out, cap, out_count);
}
KilnResult KILN_CALL t_list_set(KilnOwner owner, uint32_t part, uint32_t phase, int32_t order,
                                const KilnUiNativeCmd* cmds, uint32_t cmd_count, KilnHandle* out_handle) {
    return core().list_set(owner, part, phase, order, cmds, cmd_count, out_handle);
}
KilnResult KILN_CALL t_list_update(KilnHandle handle, const KilnUiNativeCmd* cmds, uint32_t cmd_count) {
    return core().list_update(handle, cmds, cmd_count);
}
KilnResult KILN_CALL t_list_remove(KilnHandle handle) { return core().list_remove(handle); }
KilnResult KILN_CALL t_list_count(KilnHandle handle, uint32_t* out_count) {
    return core().list_count(handle, out_count);
}
KilnResult KILN_CALL t_begin_layer(KilnStr name, uint8_t full_screen, uint32_t layer_order) {
    return core().begin_layer(name, full_screen, layer_order);
}
KilnResult KILN_CALL t_end_layer() { return core().end_layer(); }
KilnResult KILN_CALL t_begin_box(float x, float y, float w, float h, uint64_t key, float out_rect[4]) {
    return core().begin_box(x, y, w, h, key, out_rect);
}
KilnResult KILN_CALL t_end_box() { return core().end_box(); }
KilnResult KILN_CALL t_draw_rect(float x, float y, float w, float h, uint32_t rgba, float brightness) {
    return core().draw_rect(x, y, w, h, rgba, brightness);
}
KilnResult KILN_CALL t_draw_fancy_box(float x, float y, float w, float h, uint32_t style, float alpha) {
    return core().draw_fancy_box(x, y, w, h, style, alpha);
}
KilnResult KILN_CALL t_draw_nine_slice(float x, float y, float w, float h, const KilnUiNativeImageRef* ref,
                                       const float borders[4], uint32_t rgba, float brightness) {
    return core().draw_nine_slice(x, y, w, h, ref, borders, rgba, brightness);
}
KilnResult KILN_CALL t_draw_text(float x, float y, float w, float h, KilnStr text,
                                 const KilnUiNativeTextStyle* style) {
    return core().draw_text(x, y, w, h, text, style);
}
KilnResult KILN_CALL t_draw_image(float x, float y, float w, float h, uint32_t image_id, uint32_t rgba,
                                  float brightness) {
    return core().draw_image(x, y, w, h, image_id, rgba, brightness);
}
KilnResult KILN_CALL t_draw_image_ref(float x, float y, float w, float h, const KilnUiNativeImageRef* ref,
                                      const float uv_rect[4], uint32_t rgba, float brightness) {
    return core().draw_image_ref(x, y, w, h, ref, uv_rect, rgba, brightness);
}
KilnResult KILN_CALL t_resolve_image(const KilnUiNativeImageRef* ref, uint32_t* out_image_id) {
    return core().resolve_image(ref, out_image_id);
}
KilnResult KILN_CALL t_draw_button(float x, float y, float w, float h, KilnStr label, uint32_t flags,
                                   uint8_t* out_clicked) {
    return core().draw_button(x, y, w, h, label, flags, out_clicked);
}
KilnResult KILN_CALL t_draw_slider(float x, float y, float w, float h, KilnStr label, float min_v, float max_v,
                                   float* in_out_value, int32_t* in_out_state, uint32_t flags, uint8_t* out_changed) {
    return core().draw_slider(x, y, w, h, label, min_v, max_v, in_out_value, in_out_state, flags, out_changed);
}
KilnResult KILN_CALL t_draw_toggle(float x, float y, float w, float h, KilnStr label, KilnStr off_label,
                                   KilnStr on_label, uint8_t* in_out_value, uint32_t flags, uint8_t* out_changed) {
    return core().draw_toggle(x, y, w, h, label, off_label, on_label, in_out_value, flags, out_changed);
}
KilnResult KILN_CALL t_draw_text_field(const KilnUiNativeTextField* field, char* buf, size_t buf_cap,
                                       size_t* in_out_len, uint32_t* out_event) {
    return core().draw_text_field(field, buf, buf_cap, in_out_len, out_event);
}
KilnResult KILN_CALL t_set_text_field_value(KilnStr text) { return core().set_text_field_value(text); }
KilnResult KILN_CALL t_release_text_input() { return core().release_text_input(); }
KilnResult KILN_CALL t_begin_scroll(uint64_t state_key, float x, float y, float w, float h, float scroll_speed,
                                    float* in_out_offset) {
    return core().begin_scroll(state_key, x, y, w, h, scroll_speed, in_out_offset);
}
KilnResult KILN_CALL t_end_scroll() { return core().end_scroll(); }
KilnResult KILN_CALL t_push_draw_order(const KilnUiNativeDrawOrder* order) { return core().push_draw_order(order); }
KilnResult KILN_CALL t_pop_draw_order() { return core().pop_draw_order(); }
KilnResult KILN_CALL t_draw_key_hint(uint32_t vk, uint32_t mods, KilnStr label, uint8_t divider_before) {
    return core().draw_key_hint(vk, mods, label, divider_before);
}

KilnResult KILN_CALL t_draw_picture(float x, float y, float w, float h, KilnHandle picture, uint32_t rgba, float brightness) {
    return core().draw_picture(x, y, w, h, picture, rgba, brightness);
}

KilnResult KILN_CALL t_read_bundle(uint32_t kind, KilnStr path, KilnUiNativeBundleValue* out) {
    try { return core().read_bundle(kind, path, out); }
    catch (...) { return KILN_ERR_INTERNAL; }
}

KilnResult KILN_CALL t_measure_text(KilnStr text, float width, const KilnUiNativeTextStyle* style, float out[2]) {
    try { return core().measure_text(text, width, style, out); }
    catch (...) { return KILN_ERR_INTERNAL; }
}

const KilnUiNativeApi kTable = {
    {sizeof(KilnUiNativeApi), KILN_UI_NATIVE_VERSION},
    &t_status,
    &t_subscribe,
    &t_unsubscribe,
    &t_list_passes,
    &t_list_set,
    &t_list_update,
    &t_list_remove,
    &t_list_count,
    &t_begin_layer,
    &t_end_layer,
    &t_begin_box,
    &t_end_box,
    &t_draw_rect,
    &t_draw_fancy_box,
    &t_draw_nine_slice,
    &t_draw_text,
    &t_draw_image,
    &t_draw_image_ref,
    &t_resolve_image,
    &t_draw_button,
    &t_draw_slider,
    &t_draw_toggle,
    &t_draw_text_field,
    &t_set_text_field_value,
    &t_release_text_input,
    &t_begin_scroll,
    &t_end_scroll,
    &t_push_draw_order,
    &t_pop_draw_order,
    &t_draw_key_hint,
    &native_images::picture_create,
    &native_images::picture_update,
    &native_images::picture_release,
    &native_images::picture_overlay,
    &t_draw_picture,
    &t_read_bundle,
    &t_measure_text,
};

}  // namespace kui::native_pass_impl

namespace kui {

const KilnUiNativeApi* native_pass_table() { return &native_pass_impl::kTable; }

void native_pass_owner_retired(KilnOwner owner) { native_pass_impl::core().owner_retired(owner); }

void native_pass_unload() {
    if (!native_pass_impl::rt().layout_resolved.load(std::memory_order_acquire)) return;
    for (uint32_t p = KILN_UI_NATIVE_PART_PLAY; p <= KILN_UI_NATIVE_PART_COUNT; ++p)
        native_pass_impl::game_backend().unhook_part(p);
    // Only the UI thread inside the owning callback can touch the editor.
}

}  // namespace kui

// SPDX-License-Identifier: MIT
// gate: binder localUi (the game's own UI memory kiln.ui.values and its siblings read and draw into on this client:
// the client-owned kind localUi, schema/registry/localUi.json (mods' providers recorded with their owner, nothing of
// it reaches another player); DESIGN 8.1 G15)
// kiln.ui.values in kiln-core: the production environment of ui_values*.cpp (owners, kiln.caps rows, sigdb, kiln.hooks
// links, kiln.client's local player and session, kiln.ui's last screen, guarded game-memory access, the log), the SEH
// guard around providers, and the service's registration.
//
// The Gate (lane G15): kiln.ui.values is the binder of the client-owned kinds localUi and localMap (ui_gate.cpp); a
// provider's registration and a Gem Forge change are recorded with the Gate under the calling mod (Env::gate_noted).
//
// Client only: on a dedicated server init() says no (there is no game UI to hook). On the client nothing is hooked at
// boot: each kind installs its links when the first provider of that kind registers and kiln.caps shows the kind's row
// available. Slot snapshot reads also install the inspection links on first use.
#include <atomic>
#include <cstddef>
#include <cstring>
#include <string>

#include "../api.h"
#include "../common.h"
#include "../config.h"
#include "../gates.h"
#include "../crash.h"
#include "../guard.h"
#include "../image.h"
#include "../log.h"
#include "../registry.h"
#include "../sigdb.h"
#include "../tick.h"
#include "game_functions/rules.g.h"
#include "game_functions/ui.g.h"
#include "game_functions/world.g.h"
#include "game_functions_host.h"
#include "hooks_internal.h"
#include "kiln_game_enum.hpp"
#include "service.h"
#include "services/kiln_caps.h"
#include "services/kiln_client.h"
#include "services/kiln_items.h"
#include "services/kiln_ui.h"
#include "services/kiln_ui_confirm.h"
#include "services/kiln_ui_entity_screens.h"
#include "ui_values_internal.h"

namespace kiln::hooks::seh {
bool copy(void* dst, const void* src, size_t n);  // hooks_seh.cpp: a write that may fault returns false
}  // namespace kiln::hooks::seh

namespace kiln::uivalues {
namespace {

KilnOwner g_owner = 0;  // the service's own owner: its kiln.caps reports
std::atomic<const KilnUiApi*> g_ui{nullptr};

const KilnCapsApi* caps() { return static_cast<const KilnCapsApi*>(svc::find(KILN_CAPS_SERVICE, 1)); }

// A kind installs only when its capability row is available; retain policy-hold support for future gates.
bool row_available(const char* name) {
    const KilnCapsApi* c = caps();
    const KilnStr n{name, std::strlen(name)};
    if (!c || kiln_caps_held(c, n)) return false;
    KilnCapRow row{};
    row.size = sizeof row;
    return c->find(n, &row) == KILN_OK && row.state == KILN_CAP_AVAILABLE;
}

void row_off(const char* name, const char* text) {
    const KilnCapsApi* c = caps();
    if (c && g_owner)
        c->report(g_owner, KilnStr{name, std::strlen(name)}, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
                  KilnStr{text, std::strlen(text)});
}

bool client_now(ClientNow* out) {
    static const auto* client = static_cast<const KilnClientApi*>(svc::find(KILN_CLIENT_SERVICE, 1));
    if (!client) return false;
    KilnClientState s{};
    s.size = sizeof s;
    if (client->state(&s) != KILN_OK) return false;
    out->local_player = s.local_player;
    out->session = s.client_session;
    out->step = s.client_steps;
    return true;
}

bool screen(KilnUiScreen* out) {
    const KilnUiApi* ui = g_ui.load(std::memory_order_acquire);
    if (!ui) {  // kiln-ui.dll publishes its table after the core started
        ui = static_cast<const KilnUiApi*>(api()->service(KilnStr{KILN_UI_SERVICE, sizeof(KILN_UI_SERVICE) - 1}, 1));
        if (!ui || ui->header.size < offsetof(KilnUiApi, screen) + sizeof(void*)) return false;
        g_ui.store(ui, std::memory_order_release);
    }
    out->size = sizeof(KilnUiScreen);
    return ui->screen(out) == KILN_OK;
}

KilnResult hook_raw(uintptr_t target, const char* label, int32_t priority, void* fn, void** original) {
    if (!target || !hooks::ensure_ready()) return KILN_ERR_UNAVAILABLE;
    hooks::chain::Order o;
    o.priority = priority;
    o.label = label;
    KilnHandle h = 0;
    return hooks::chain::install_raw(0, target, o, fn, original, &h);
}

KilnResult hook_mid(uintptr_t target, const char* label, KilnMidFn fn) {
    if (!target || !hooks::ensure_ready()) return KILN_ERR_UNAVAILABLE;
    hooks::chain::Order o;
    o.label = label;
    KilnHandle h = 0;
    return hooks::chain::install_mid(0, target, o, fn, nullptr, &h);
}
KilnResult hook_mid_user(uintptr_t target, const char* label, KilnMidFn fn, void* user) {
    if (!target || !hooks::ensure_ready()) return KILN_ERR_UNAVAILABLE;
    hooks::chain::Order o;
    o.label = label;
    KilnHandle h = 0;
    return hooks::chain::install_mid(0, target, o, fn, user, &h);
}

// Holds no C++ object with a destructor, as __try requires (guard.cpp's pattern).
bool call_value(KilnUiValueFn fn, const KilnUiProviderContext* c, const KilnUiItemView* v, const KilnUiBarValue* in,
                KilnUiBarEdit* e, void* user, KilnResult* rc) {
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        *rc = fn(c, v, in, e, user);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "kiln.ui.values provider", reinterpret_cast<const void*>(fn));
        return false;
    }
}

bool call_changed(KilnUiValueChangedFn fn, const KilnUiValueChange* c, void* user) {
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        fn(c, user);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "kiln.ui.values change subscriber", reinterpret_cast<const void*>(fn));
        return false;
    }
}

bool call_lines(KilnUiLinesFn fn, const KilnUiProviderContext* c, const KilnUiItemView* v, KilnUiLineWriter* w,
                void* user, KilnResult* rc) {
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        *rc = fn(c, v, w, user);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "kiln.ui.values lines provider", reinterpret_cast<const void*>(fn));
        return false;
    }
}

bool call_scale(KilnUiScaleFn fn, const KilnUiProviderContext* c, const KilnUiItemView* v, float* scale, void* user,
                KilnResult* rc) {
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        *rc = fn(c, v, scale, user);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "kiln.ui.values tooltip value provider", reinterpret_cast<const void*>(fn));
        return false;
    }
}

bool call_stats(KilnUiStatsFn fn, const KilnUiItemView* view, KilnUiStatRows* rows, void* user, KilnResult* rc) {
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        *rc = fn(view, rows, user);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "kiln.ui.values tooltip stats provider", reinterpret_cast<const void*>(fn));
        return false;
    }
}

bool call_perks(KilnUiPerksFn fn, const KilnUiProviderContext* c, const KilnUiItemView* v, KilnUiPerkSlots* s, void* user,
                KilnResult* rc) {
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        *rc = fn(c, v, s, user);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "kiln.ui.values tooltip perks provider", reinterpret_cast<const void*>(fn));
        return false;
    }
}

bool call_slots(KilnUiSlotsFn fn, const KilnUiSlotsFrame* f, const KilnUiVisibleSlot* s, uint32_t n, void* user) {
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        fn(f, s, n, user);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "kiln.ui.values slots subscriber", reinterpret_cast<const void*>(fn));
        return false;
    }
}
bool draw_chest(uintptr_t, const text::GameText* caption, bool* pressed) {
    const KilnGateFunctionsApi* api = gate::game_functions::table();
    if (!api) return false;
    const auto r = gf::ui::systemMenuEntry::call(api, 0, caption, 1, 0);
    if (!r) return false;
    *pressed = r.value;
    return true;
}
bool call_chest(KilnUiChestFn fn, const KilnUiChestPress* press, void* user, KilnResult* rc) {
    crash::Capture cap{}; unsigned long code = 0;
    __try { *rc = fn(press, user); return true; }
    __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "native chest button callback", reinterpret_cast<const void*>(fn)); return false;
    }
}

bool call_tint(KilnUiTintFn fn, const KilnUiItemView* v, uint32_t* rgba, void* user, KilnResult* rc) {
    crash::Capture cap{};
    unsigned long code = 0;
    __try { *rc = fn(v, rgba, user); return true; }
    __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "kiln.ui.tints rule", reinterpret_cast<const void*>(fn));
        return false;
    }
}

bool call_slots_v2(KilnUiSlotsFnV2 fn, const KilnUiSlotsFrame* f, const KilnUiVisibleSlotV2* s, uint32_t n, void* user) {
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        fn(f, s, n, user);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "kiln.ui.values slots subscriber", reinterpret_cast<const void*>(fn));
        return false;
    }
}

bool call_gemforge(KilnUiGemForgeFn fn, const KilnUiGemForgeFrame* f, const KilnUiGemForgeCandidate* rows,
                  uint32_t n, void* user) {
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        fn(f, rows, n, user);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "kiln.ui.values Gem Forge subscriber", reinterpret_cast<const void*>(fn));
        return false;
    }
}

bool call_damage_handler(KilnUiDamageNumberFn fn, const KilnUiDamageNumberEvent* ev, KilnUiDamageNumberEdit* edit,
                         void* user) {
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        fn(ev, edit, user);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "kiln.ui.damagenumbers handler", reinterpret_cast<const void*>(fn));
        return false;
    }
}

using EnemyBarComputeAlphaFn = float(__fastcall*)(const void* entry);

bool call_enemy_bar_alpha(uintptr_t fn, uintptr_t entry, float* out_alpha) {
    if (!fn || !entry || !out_alpha) return false;
    if (const KilnGateFunctionsApi* api = gate::game_functions::table();
        api && fn == gf::ui::computeWidgetAlpha::address(api)) {
        const auto r = gf::ui::computeWidgetAlpha::call(api, 0, reinterpret_cast<const void*>(entry));
        if (!r) return false;
        const float a = r.value;
        *out_alpha = (a == a && (a - a) == 0.0f) ? a : 0.0f;
        return true;
    }
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        const float a = reinterpret_cast<EnemyBarComputeAlphaFn>(fn)(reinterpret_cast<const void*>(entry));
        *out_alpha = (a == a && (a - a) == 0.0f) ? a : 0.0f;
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "kiln.ui.enemybars ComputeWidgetAlpha", reinterpret_cast<const void*>(fn));
        return false;
    }
}

// One native tooltip line, built as the game builds the detail's description (TextDraw, ui_values_internal.h), inside
// the item detail view on the UI thread.
struct Float2 {
    float x, y;
};
bool draw_text(const TextDraw* d, uintptr_t* node_out) {
    const KilnGateFunctionsApi* api = gate::game_functions::table();
    if (!api || !d->layout.fits()) return false;
    alignas(16) uint8_t obj[kTextCopyBytes];  // capacity checked against the build's constructor extent
    std::memset(obj, 0, sizeof obj);
    const text::GameText t{d->text, d->text_len, d->text_fnv};
    if (!gf::ui::nativeTextLine::call(api, 0, obj, &t, reinterpret_cast<const void*>(d->style), 1u)) return false;
    void* node = nullptr;
    std::memcpy(&node, obj + d->node, sizeof node);
    *node_out = reinterpret_cast<uintptr_t>(node);
    obj[d->shown] = 1;
    const uint16_t align = d->align;
    if (!gf::ui::nodeAlign::call(api, 0, node, &align)) return false;
    std::memcpy(obj + d->align_field, &align, 2);
    obj[d->wrap] = 1;
    const Float2 sz{1.0f, 0.0f};  // fill the width, fit the height
    uint64_t sz_packed = 0;
    std::memcpy(&sz_packed, &sz, sizeof sz_packed);
    if (!gf::ui::nodeSize::call(api, 0, node, sz_packed)) return false;
    uint16_t flags = 0;
    std::memcpy(&flags, obj + d->flags, 2);
    if (d->colored) {
        obj[d->bits] |= 1;
        flags |= 0x40;
        std::memcpy(obj + d->color, &d->color_value, 8);
        const uint16_t zero = 0;
        std::memcpy(obj + d->flags2, &zero, 2);
    }
    if (d->small) {
        flags |= 8;
        std::memcpy(obj + d->size_field, &d->small_size, 4);
    }
    std::memcpy(obj + d->flags, &flags, 2);
    return static_cast<bool>(gf::ui::nativeTextDraw::call(api, 0, obj));
}

// kiln.ui.hudline: a call of the game's code from a mid hook on the UI thread (XpLineUpdate, XpLineDraw,
// CenterMessagePush, or a redirected foreign call target), and one of Kiln's rows drawn as XpLineDraw draws its label.
using Game2Fn = uint64_t(__fastcall*)(uintptr_t a, uintptr_t b);
bool call_game_raw(uintptr_t fn, uintptr_t a, uintptr_t b, uint64_t* rax) {
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        *rax = reinterpret_cast<Game2Fn>(fn)(a, b);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "kiln.ui.hudline call of the game's HUD", reinterpret_cast<const void*>(fn));
        return false;
    }
}
bool call_game(uintptr_t fn, uintptr_t a, uintptr_t b, uint64_t* rax) {
    if (const KilnGateFunctionsApi* api = gate::game_functions::table(); api && fn != 0) {
        if (b == 0 && fn == gf::ui::xpLineUpdate::address(api)) {
            const auto r = gf::ui::xpLineUpdate::call(api, 0, reinterpret_cast<void*>(a));
            if (!r) return false;
            *rax = r.value ? 1u : 0u;
            return true;
        }
        if (b == 0 && fn == gf::ui::xpLineDraw::address(api)) {
            if (!gf::ui::xpLineDraw::call(api, 0, reinterpret_cast<void*>(a))) return false;
            *rax = 0;
            return true;
        }
        if (b == 0 && fn == gf::ui::centerMessagePush::address(api)) {
            if (!gf::ui::centerMessagePush::call(api, 0, reinterpret_cast<const void*>(a))) return false;
            *rax = 0;
            return true;
        }
    }
    return call_game_raw(fn, a, b, rax);
}

using TextLineFn = void*(__fastcall*)(void* out, const void* text, const void* style, uint32_t mode);
using ChildFrameFn = void*(__fastcall*)(void* frame, uint64_t id);
using FrameFn = void(__fastcall*)(void* frame);
using WidthFn = void(__fastcall*)(void* node, float width);
using StatRowFn = void(__fastcall*)(const text::GameText* label, const text::GameText* value, const text::GameText* next);
// A row's child frame ended after a fault inside the row (best effort): a child frame left open would be the game's
// fatal layout assert at the column's end.
bool end_hud_frame(uintptr_t fn, void* frame) {
    if (const KilnGateFunctionsApi* api = gate::game_functions::table();
        api && fn != 0 && fn == gf::ui::frameEnd::address(api)) {
        return static_cast<bool>(gf::ui::frameEnd::call(api, 0, frame));
    }
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        reinterpret_cast<FrameFn>(fn)(frame);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "kiln.ui.hudline ending a line's frame after a fault", reinterpret_cast<const void*>(fn));
        return false;
    }
}
// Keeps __try around NativeTextLine so a fault captures the faulting stack for end_faulted_hud_row's inner-frame check.
bool call_hud_textline(const HudLineDraw* d, uint8_t* frame, uint8_t* obj) {
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        reinterpret_cast<TextLineFn>(d->line_fn)(obj, &d->text, reinterpret_cast<const void*>(d->style), 0);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "kiln.ui.hudline line in the +XP column", reinterpret_cast<const void*>(d->line_fn));
        end_faulted_hud_row(*d, frame, obj, cap.stack, cap.frames, &end_hud_frame);
        return false;
    }
}
bool draw_hud_line(const HudLineDraw* d) {
    const KilnGateFunctionsApi* api = gate::game_functions::table();
    if (!api || !d->layout.fits()) return false;
    alignas(16) uint8_t frame[kFrameCopyBytes];  // capacities, not assumed game object sizes
    alignas(16) uint8_t obj[kTextCopyBytes];
    std::memset(frame, 0, sizeof frame);
    std::memset(obj, 0, sizeof obj);
    if (!gf::ui::childFrame::call(api, 0, frame, 0ull)) return false;
    if (!call_hud_textline(d, frame, obj)) return false;
    obj[d->shown] = 1;
    uint16_t flags = 0;
    std::memcpy(&flags, obj + d->flags, 2);
    flags |= 8;
    std::memcpy(obj + d->flags, &flags, 2);
    std::memcpy(obj + d->size_field, &d->small_size, 4);
    void* node = nullptr;
    std::memcpy(&node, obj + d->node, sizeof node);
    if (!gf::ui::nodeMargins::call(api, 0, node, d->margins) || !gf::ui::plate::call(api, 0, frame) ||
        !gf::ui::nativeTextDraw::call(api, 0, obj)) {
        end_faulted_hud_row(*d, frame, obj, nullptr, 0, &end_hud_frame);
        return false;
    }
    return static_cast<bool>(gf::ui::frameEnd::call(api, 0, frame));
}

// kiln.ui.screenrows (ui_native_screenrows.cpp): one of Kiln's rows on a game screen, drawn with the screen's own widgets
// (ScreenValueDraw, ui_values_internal.h; the game's menu entry).
bool draw_screen_value_raw(const ScreenValueDraw* d) {
    crash::Capture cap{};
    unsigned long code = 0;
    alignas(16) uint8_t frame[kFrameCopyBytes];  // a capacity, not an assumed game object size
    volatile int stage = 0;                      // 1: the frame is begun and Kiln's code runs; 2: the game's row runs
    __try {
        std::memset(frame, 0, sizeof frame);
        reinterpret_cast<ChildFrameFn>(d->frame_fn)(frame, 0);
        stage = 1;
        void* node = nullptr;
        std::memcpy(&node, frame + d->node, sizeof node);
        reinterpret_cast<WidthFn>(d->width_fn)(node, d->width);
        stage = 2;
        reinterpret_cast<StatRowFn>(d->row_fn)(&d->label, &d->value, &d->next);
        stage = 0;  // a fault inside the end itself is not ended twice
        reinterpret_cast<FrameFn>(d->end_fn)(frame);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "kiln.ui.screenrows value row on a game screen", reinterpret_cast<const void*>(d->row_fn));
        // Only a frame no inner frame of the game's row may still sit on is Kiln's to end (as end_faulted_hud_row).
        if (stage == 1) end_hud_frame(d->end_fn, frame);
        return false;
    }
}
bool draw_screen_value(const ScreenValueDraw* d) {
    const KilnGateFunctionsApi* api = gate::game_functions::table();
    if (api && d->frame_fn && d->width_fn && d->row_fn && d->end_fn &&
        d->frame_fn == gf::ui::childFrame::address(api) &&
        d->width_fn == gf::ui::nodeFixedWidth::address(api) &&
        d->row_fn == gf::ui::screenValueRow::address(api) &&
        d->end_fn == gf::ui::frameEnd::address(api)) {
        alignas(16) uint8_t frame[kFrameCopyBytes];
        std::memset(frame, 0, sizeof frame);
        if (!gf::ui::childFrame::call(api, 0, frame, 0ull)) return false;
        void* node = nullptr;
        std::memcpy(&node, frame + d->node, sizeof node);
        if (!gf::ui::nodeFixedWidth::call(api, 0, node, d->width)) {
            gf::ui::frameEnd::call(api, 0, frame);
            return false;
        }
        if (!gf::ui::screenValueRow::call(api, 0, &d->label, &d->value, &d->next)) return false;
        return static_cast<bool>(gf::ui::frameEnd::call(api, 0, frame));
    }
    return draw_screen_value_raw(d);
}
bool draw_screen_action(uintptr_t entry, const text::GameText* label, bool* pressed) {
    const KilnGateFunctionsApi* api = gate::game_functions::table();
    if (api && entry != 0 && entry == gf::ui::systemMenuEntry::address(api)) {
        const auto r = gf::ui::systemMenuEntry::call(api, 0, label, 1, 0);
        if (!r) return false;
        *pressed = r.value;
        return true;
    }
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        using Fn = bool (*)(const text::GameText*, uint8_t, uint8_t);
        *pressed = reinterpret_cast<Fn>(entry)(label, 1, 0);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "kiln.ui.screenrows action row on a game screen", reinterpret_cast<const void*>(entry));
        return false;
    }
}

bool node_rect(uintptr_t, uintptr_t node, float out[4]) {
    const KilnGateFunctionsApi* api = gate::game_functions::table();
    if (!api || !node) return false;
    const auto r = gf::ui::nodeRect::call(api, 0, reinterpret_cast<void*>(node));
    if (!r || !r.value) return false;
    return guard::copy(out, reinterpret_cast<uintptr_t>(r.value), 4 * sizeof(float));
}

// The tooltip probe's switch: KILN_TOOLTIP_PROBE (1/true or a key name) or kiln.json "tooltipProbe". nullptr = off.
bool probe_switch(std::string* key) {
    wchar_t buf[32] = {};
    const DWORD n = GetEnvironmentVariableW(L"KILN_TOOLTIP_PROBE", buf, 32);
    std::string v;
    if (n > 0 && n < 32)
        for (DWORD i = 0; i < n; ++i) v += buf[i] < 128 ? static_cast<char>(buf[i]) : '?';
    else
        v = config().tooltip_probe;
    if (v.empty() || v == "0" || v == "false") return false;
    *key = v == "1" || v == "true" || v == "default" ? "" : v;
    return true;
}

// kiln.map's map-layer draw-pass trace switch: KILN_MAP_LAYERS_TRACE (1 or true) or kiln.json "mapLayersTrace": true.
bool map_trace_switch() {
    wchar_t buf[8] = {};
    const DWORD n = GetEnvironmentVariableW(L"KILN_MAP_LAYERS_TRACE", buf, 8);
    if (n > 0 && n < 8) return !(buf[0] == L'0' || (buf[0] == L'f' || buf[0] == L'F'));
    return config().map_layers_trace;
}

// kiln.ui's UI tick (after every game UI frame, on the UI thread) drives change publication.
void (*g_frame_fn)(uint64_t, void*) = nullptr;
void* g_frame_user = nullptr;
void KILN_CALL on_ui_tick(const KilnUiScreen* now, void*) {
    if (g_frame_fn && now) g_frame_fn(now->frame, g_frame_user);
}
bool subscribe_frames(void (*fn)(uint64_t, void*), void* user) {
    KilnUiScreen probe{};
    if (!screen(&probe)) return false;  // also finds kiln.ui's table
    const KilnUiApi* ui = g_ui.load(std::memory_order_acquire);
    if (!ui || ui->header.size < offsetof(KilnUiApi, subscribe_ui_tick) + sizeof(void*) || !g_owner) return false;
    g_frame_fn = fn;
    g_frame_user = user;
    KilnHandle h = 0;
    return ui->subscribe_ui_tick(g_owner, &on_ui_tick, nullptr, &h) == KILN_OK;
}

// kiln.ui.confirm (0.2.0-dev.32.2): a UI tick subscription of its own on kiln.ui (subscribe_frames above has one slot),
// never removed; its record lives for the process.
struct UiTickSub {
    void (*fn)(uint64_t, void*);
    void* user;
};
void KILN_CALL on_ui_tick_sub(const KilnUiScreen* now, void* user) {
    const auto* sub = static_cast<const UiTickSub*>(user);
    if (sub && sub->fn && now) sub->fn(now->frame, sub->user);
}
bool subscribe_ui_tick(void (*fn)(uint64_t, void*), void* user) {
    KilnUiScreen probe{};
    if (!fn || !screen(&probe)) return false;  // also finds kiln.ui's table; unavailable = no game-UI integration
    const KilnUiApi* ui = g_ui.load(std::memory_order_acquire);
    if (!ui || ui->header.size < offsetof(KilnUiApi, subscribe_ui_tick) + sizeof(void*) || !ui->subscribe_ui_tick ||
        !g_owner)
        return false;
    auto* sub = new UiTickSub{fn, user};
    KilnHandle h = 0;
    if (ui->subscribe_ui_tick(g_owner, &on_ui_tick_sub, sub, &h) == KILN_OK) return true;
    delete sub;
    return false;
}

// kiln.ui.confirm: the game's confirmation renderer bool(answer*, title, body, yes, no), called from the mid hook inside
// the game's UI frame; and a mod's done callback after the frame.
bool call_confirm(uintptr_t, uint8_t* answer, const text::GameText* title, const text::GameText* body,
                  const text::GameText* yes, const text::GameText* no, bool* keep) {
    const KilnGateFunctionsApi* api = gate::game_functions::table();
    if (!api) return false;
    const auto r = gf::ui::confirmRenderer::call(api, 0, answer, title, body, yes, no);
    if (!r) return false;
    *keep = r.value;
    return true;
}
bool call_confirm_done(KilnUiConfirmDoneFn fn, const KilnUiConfirmResult* r, void* user) {
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        fn(r, user);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "kiln.ui.confirm done callback", reinterpret_cast<const void*>(fn));
        return false;
    }
}

// kiln.ui.entityscreens (0.2.0-dev.32.2): the game's HUD screen setter void(play, HudScreenType), called from the mid hook
// at the player-UI update's merge point; and a request's done callback after the UI frame.
bool call_screen_setter(uintptr_t, uintptr_t play, uint8_t screen) {
    const KilnGateFunctionsApi* api = gate::game_functions::table();
    return api && static_cast<bool>(gf::ui::entityScreenSetter::call(api, 0, reinterpret_cast<void*>(play), screen));
}
// kiln.map v2 (ui_map.cpp, GitHub issue 178): the game's toggleHudScreen(UiApp, type) from GameUiFrame's insertion point.
bool call_map_toggle(uintptr_t, uintptr_t ctx, uint8_t type) {
    const KilnGateFunctionsApi* api = gate::game_functions::table();
    return api && static_cast<bool>(gf::ui::entityScreenToggle::call(api, 0, reinterpret_cast<void*>(ctx), type));
}
// map-178-center: the map's own focus (ui/MapViewFocus) from kiln.map's MapCanvasDraw link, inside the map's frame.
bool call_map_focus(uintptr_t, uintptr_t view, const float* point, bool cursor) {
    const KilnGateFunctionsApi* api = gate::game_functions::table();
    return api && static_cast<bool>(gf::ui::mapViewFocus::call(api, 0, reinterpret_cast<void*>(view), point, cursor));
}
// kiln.map v3: the game's discover for a queued reveal.
bool call_fog(uintptr_t, uintptr_t fow, const float* xz, float range) {
    const KilnGateFunctionsApi* api = gate::game_functions::table();
    return api && static_cast<bool>(gf::rules::fogDiscover::call_unhooked(api, 0, reinterpret_cast<void*>(fow), xz, range));
}
// kiln.map v4 (ui_map_layers.cpp, kiln#184): from kiln.map's MapCanvasDraw link, after the game drew the map, inside
// MapCanvas: the game's sub-layer push SubLayerScope(scratch, sub) and its pop, and DrawImageSubUv.
bool call_map_sublayer(uintptr_t, void* scratch, uint8_t sub, bool push) {
    const KilnGateFunctionsApi* api = gate::game_functions::table();
    if (!api) return false;
    return push ? static_cast<bool>(gf::ui::subLayerPush::call(api, 0, scratch, sub))
                : static_cast<bool>(gf::ui::subLayerPop::call(api, 0, scratch));
}
bool call_map_image(uintptr_t, const void* widget, const float* rect, uint32_t id, uint64_t uv0, uint64_t uv1,
                    uint64_t colour) {
    const KilnGateFunctionsApi* api = gate::game_functions::table();
    return api && static_cast<bool>(gf::ui::drawImageSubUv::call(api, 0, widget, rect, id, uv0, uv1, colour));
}
// kiln.map v5 canvases (ui_map_canvas.cpp): the game's UI calls one canvas makes (UiScopeOpen, ClipPush, ClipPop,
// MapCanvasDraw, UiFrameEnd), each on its own under a structured-exception guard so the caller still pops its clip and
// closes its scope after a fault in between.
using Game3Fn = uint64_t(__fastcall*)(uintptr_t a, uintptr_t b, uintptr_t c);
bool call_map_canvas(uintptr_t fn, uintptr_t a, uintptr_t b, uintptr_t c) {
    if (!fn) return false;
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        (void)reinterpret_cast<Game3Fn>(fn)(a, b, c);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "kiln.map: the game's UI drawing a map canvas", reinterpret_cast<const void*>(fn));
        return false;
    }
}
bool call_map_layer(KilnMapLayerDrawFn fn, const KilnMapLayerFrame* f, void* user) {
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        fn(f, user);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "kiln.map: a map layer's draw callback", reinterpret_cast<const void*>(fn));
        return false;
    }
}
bool call_map_layer_release(KilnMapLayerReleaseFn fn, void* user) {
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        fn(user);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "kiln.map: a map layer's release callback", reinterpret_cast<const void*>(fn));
        return false;
    }
}
const KilnNativeImageApi* native_image() {
    const auto* s = static_cast<const KilnNativeImageApi*>(api()->service(
        KilnStr{KILN_NATIVE_IMAGE_SERVICE, sizeof(KILN_NATIVE_IMAGE_SERVICE) - 1}, KILN_NATIVE_IMAGE_VERSION));
    return s && s->header.size >= sizeof(KilnNativeImageApi) ? s : nullptr;
}
bool call_map_done(KilnMapDoneFn fn, const KilnMapResult* r, void* user) {
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        fn(r, user);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "kiln.map: a map request's done callback", reinterpret_cast<const void*>(fn));
        return false;
    }
}
bool call_entity_screen_done(KilnUiEntityScreenDoneFn fn, const KilnUiEntityScreenResult* r, void* user) {
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        fn(r, user);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "kiln.ui.entityscreens done callback", reinterpret_cast<const void*>(fn));
        return false;
    }
}

// kiln.ui.entityscreens v2 (0.2.0-dev.32.3): the link's question to the server (Kiln.Ui's managed code).
bool call_entity_screen_ask(KilnUiEntityScreenAskFn fn, uint64_t id, uint32_t target, uint32_t screen, void* user,
                            uint32_t* sent) {
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        *sent = fn(id, target, screen, user);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "kiln.ui.entityscreens link to the server", reinterpret_cast<const void*>(fn));
        return false;
    }
}

// kiln.ui.entityscreens v3 (ui_native_entity_nav.cpp, 0.2.0-dev.32.16, kiln#181): the game's navigation list push
// entry* push(list, entry) from Kiln's link on the bar's provider, inside the game's UI frame; and a session's event
// callback after the UI frame.
bool call_entity_nav_push(uintptr_t, uintptr_t list, const void* entry, uint64_t* rax) {
    const KilnGateFunctionsApi* api = gate::game_functions::table();
    if (!api) return false;
    const auto r = gf::ui::entityNavPush::call(api, 0, reinterpret_cast<void*>(list), entry);
    if (!r) return false;
    *rax = r.value;
    return true;
}
bool call_entity_nav_event(KilnUiEntityNavEventFn fn, const KilnUiEntityNavEvent* event, void* user) {
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        fn(event, user);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "kiln.ui.entityscreens navigation event callback", reinterpret_cast<const void*>(fn));
        return false;
    }
}

// kiln.ui.entityscreens v2's client view (review-es2): the client world's components and singletons, and the game's
// PlayerPermissions, read inside the player-UI update for the local player.
uintptr_t client_component(uintptr_t world, uint32_t hash, uint32_t entity) {
    const KilnGateFunctionsApi* api = gate::game_functions::table();
    if (!api || !world || !entity) return 0;
    struct Slice {
        void* ptr;
        uint64_t size;
    } s = {nullptr, 0};
    if (!gf::world::getComponent::call(api, 0, &s, reinterpret_cast<void*>(world), hash, entity)) return 0;
    return reinterpret_cast<uintptr_t>(s.ptr);
}
uintptr_t client_template(uintptr_t world, uint32_t hash, uint32_t entity) {
    const KilnGateFunctionsApi* api = gate::game_functions::table();
    if (!api || !world || !entity) return 0;
    const auto r = gf::world::getTemplateComponent::call(api, 0, reinterpret_cast<void*>(world), hash, entity);
    return r ? reinterpret_cast<uintptr_t>(r.value) : 0;
}
bool call_permissions(uintptr_t, uint32_t id, uintptr_t infos, uint8_t* out) {
    const KilnGateFunctionsApi* api = gate::game_functions::table();
    return api && static_cast<bool>(
                      gf::ui::entityCheckPermissions::call(api, 0, out, id, reinterpret_cast<const void*>(infos)));
}

// kiln.ui.inventory: kiln.ui's presses (subscribe_pointer_press, 0.2.0-dev.30), with the service's owner.
bool subscribe_pointer(KilnUiPointerFn fn, void* user) {
    KilnUiScreen probe{};
    if (!screen(&probe)) return false;  // also finds kiln.ui's table
    const KilnUiApi* ui = g_ui.load(std::memory_order_acquire);
    if (!ui || ui->header.size < offsetof(KilnUiApi, subscribe_pointer_press) + sizeof(void*) || !ui->subscribe_pointer_press ||
        !g_owner)
        return false;
    KilnHandle h = 0;
    return ui->subscribe_pointer_press(g_owner, fn, user, &h) == KILN_OK;
}

// kiln.ui.inventory v2: kiln.ui's screen_target (0.2.0-dev.29.15 tail; since dev.30 also a chest's), 0 without it.
uint32_t screen_target() {
    KilnUiScreen probe{};
    if (!screen(&probe)) return 0;  // also finds kiln.ui's table
    const KilnUiApi* ui = g_ui.load(std::memory_order_acquire);
    if (!ui || ui->header.size < offsetof(KilnUiApi, screen_target) + sizeof(void*) || !ui->screen_target) return 0;
    return ui->screen_target();
}

bool call_click(KilnUiSlotClickFn fn, const KilnUiSlotClick* c, void* user) {
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        fn(c, user);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::report(cap, "kiln.ui.inventory click subscriber", reinterpret_cast<const void*>(fn));
        return false;
    }
}

// The cursor in the client pixels of this process's window in front (the game's), with the client area's size.
bool cursor_client(float* x, float* y, float* w, float* h) {
    HWND wnd = GetForegroundWindow();
    DWORD pid = 0;
    if (!wnd || !GetWindowThreadProcessId(wnd, &pid) || pid != GetCurrentProcessId()) return false;
    POINT p{};
    RECT rc{};
    if (!GetCursorPos(&p) || !ScreenToClient(wnd, &p) || !GetClientRect(wnd, &rc)) return false;
    *x = static_cast<float>(p.x);
    *y = static_cast<float>(p.y);
    *w = static_cast<float>(rc.right - rc.left);
    *h = static_cast<float>(rc.bottom - rc.top);
    return *x >= 0 && *y >= 0 && *x < *w && *y < *h;
}

bool gemforge_contract() {
    uintptr_t grid = 0, lower = 0, end = 0;
    hooks::fp::Fingerprint fp;
    // The standard pass stops at 300 instructions here. Its exact measured prefix is a guard, not a full type proof.
    // The scoped LowerBoundary signature separately proves the fifth (float) stack argument beyond that prefix.
    if (!sigdb::symbol("ui/GemForgeGrid", &grid) || !sigdb::symbol("ui/GemForgeLowerBoundary", &lower) ||
        !sigdb::symbol("ui/GemForgeEnd", &end) ||
        !sigdb::fingerprint(grid, &fp) || !fp.ok || fp.thunk || fp.reads != 0x0f || fp.passes != 0xd0 ||
        fp.indirect || fp.stack != 2 || fp.stack_blind || fp.tail || fp.rets != hooks::fp::kRetRax ||
        fp.insns != 300 || !fp.truncated) return false;
    uint8_t file_entry[64]{}, live_entry[64]{};
    // Start with an untouched grid entry. A pre-existing foreign detour is refused for this first implementation.
    if (!sigdb::file_bytes(grid, file_entry, sizeof file_entry) ||
        !guard::copy(live_entry, grid, sizeof live_entry) || std::memcmp(file_entry, live_entry, sizeof file_entry))
        return false;
    if (!sigdb::file_bytes(end, file_entry, sizeof file_entry) ||
        !guard::copy(live_entry, end, sizeof live_entry) || std::memcmp(file_entry, live_entry, sizeof file_entry))
        return false;
    // Read the original file code, never a live detour. Captured table offsets must dispatch screen 45 to the menu.
    int64_t map = 0, targets = 0;
    uintptr_t screen_call = 0;
    uint8_t index = 0;
    uint32_t target = 0;
    if (!sigdb::constant("ui/gemforge.switchMap", &map) || map < 0 ||
        !sigdb::constant("ui/gemforge.switchTargets", &targets) || targets < 0 ||
        static_cast<uint64_t>(map) + 24 > image().size || static_cast<uint64_t>(targets) + 20 > image().size ||
        !sigdb::symbol("ui/GemForgeScreenCall", &screen_call) ||
        !sigdb::file_bytes(image().base + map + (45 - 22), &index, 1) || index != 4 ||
        !sigdb::file_bytes(image().base + targets + index * 4, reinterpret_cast<uint8_t*>(&target), 4) ||
        image().base + target != screen_call) return false;
    struct Edge { const char* site; const char* callee; uint32_t back; };
    const Edge edges[] = {
        {"ui/GemForgeScreenCall", "ui/GemForgeMenu", 0},
        {"ui/GemForgeListsCall", "ui/GemForgeLists", 0},
        {"ui/GemForgeGemsCall", "ui/GemForgeGrid", 0},
        {"ui/GemForgeWeaponsCall", "ui/GemForgeGrid", 0},
        {"ui/GemForgeSourceRet", "ui/GemForgeCandidates", 5},
        {"ui/GemForgeSlotRet", "ui/ItemSlot", 5}};
    for (const auto& e : edges) {
        uintptr_t site = 0, callee = 0;
        uint8_t bytes[5]{};
        int32_t relative = 0;
        if (!sigdb::symbol(e.site, &site) || site < e.back || !sigdb::symbol(e.callee, &callee) ||
            !sigdb::file_bytes(site - e.back, bytes, sizeof bytes) || bytes[0] != 0xe8) return false;
        std::memcpy(&relative, bytes + 1, 4);
        if (static_cast<int64_t>(site - e.back + 5) + relative != static_cast<int64_t>(callee)) return false;
    }
    return true;
}

void wire() {
    Env& e = env();
    e.owner_name = [](KilnOwner o) { return reg::owner_name(o); };
    e.owner_alive = [](KilnOwner o) { return reg::owner_alive(o); };
    e.registry_version = [] { return reg::version(); };
    e.now_ms = [] { return kiln::now_ms(); };
    e.tick_ms = []() -> uint64_t { return GetTickCount64(); };
    e.client_side = [] { return image().side == KILN_SIDE_CLIENT; };
    // The family's private UI layouts are the build's own: every offset, size and stride it reads is a sigdb capture in
    // the game's code or a value a pattern of the feature pins (tools/sigport/tests/test_client_checked_values.py), and
    // each kind's installer checks the shape of what it got. The mid-hook register contracts are the sites' patterns.
    // What qualifies a build is its verified record (sigdb/builds, KilnBuildInfo.verified: those definitions were
    // checked on that exe), whose holds keep off whatever was not (docs/kiln/sigport.md "Holds": a held feature's row
    // is unavailable, so its kind never installs). A matching pattern alone, as under policy any on a build without a
    // verified record, never qualifies a build. Until 0.2.0-dev.32.7 this was client 26430625's sha256 alone.
    e.layout_supported = [] {
        KilnBuildInfo b{};
        b.size = sizeof b;
        return api()->build_info(&b) == KILN_OK && b.verified != 0;
    };
    e.row_available = &row_available;
    e.row_off = &row_off;
    e.client = &client_now;
    e.screen = &screen;
    e.read = [](void* dst, uintptr_t src, size_t n) { return src != 0 && guard::copy(dst, src, n); };
    e.write = [](uintptr_t dst, const void* src, size_t n) {
        return dst != 0 && hooks::seh::copy(reinterpret_cast<void*>(dst), src, n);
    };
    e.symbol = [](const char* n, uintptr_t* out) { return sigdb::symbol(n, out) && *out != 0; };
    e.constant = [](const char* n, int64_t* out) { return sigdb::constant(n, out); };
    e.hook_raw = &hook_raw;
    e.hook_mid = &hook_mid;
    e.call_value = &call_value;
    e.call_changed = &call_changed;
    e.call_slots = &call_slots;
    e.call_slots_v2 = &call_slots_v2;
    e.call_tint = &call_tint;
    e.draw_chest = &draw_chest;
    e.call_chest = &call_chest;
    e.call_lines = &call_lines;
    e.call_gemforge = &call_gemforge;
    e.gemforge_abi = &gemforge_contract;
    e.file_bytes = [](uintptr_t at, uint8_t* out, size_t n) { return sigdb::file_bytes(at, out, n); };
    e.item_category = [](uint32_t id, uint8_t* category) {
        // kiln.items is published by kiln-items.dll, not an in-core service: svc::find never sees it (the real client
        // refused every Gem Forge frame that needed the catalog until this asked the published list).
        const auto* items = static_cast<const KilnItemsApi*>(
            api()->service(KilnStr{KILN_ITEMS_SERVICE, sizeof(KILN_ITEMS_SERVICE) - 1}, 1));
        if (!items || items->header.size < offsetof(KilnItemsApi, item_info) + sizeof(void*) || !items->item_info)
            return -1;
        KilnItemInfo info{};
        info.size = sizeof info;
        const KilnResult rc = items->item_info(id, &info);
        if (rc == KILN_ERR_NOT_FOUND) return 0;
        if (rc != KILN_OK) return -1;
        *category = info.category;
        return 1;
    };
    e.subscribe_frames = &subscribe_frames;
    e.draw_text = &draw_text;
    e.call_scale = &call_scale;
    e.call_perks = &call_perks;
    e.call_stats = &call_stats;
    e.node_rect = &node_rect;
    e.key_down = [](uint32_t vk) { return (GetAsyncKeyState(static_cast<int>(vk)) & 0x8000) != 0; };
    e.thread_id = []() -> uint32_t { return GetCurrentThreadId(); };
    e.feature_open = [](const char* n) { return sigdb::feature(n) && !gates::is_held(n); };
    e.subscribe_pointer = &subscribe_pointer;
    e.call_click = &call_click;
    e.cursor_client = &cursor_client;
    e.screen_target = &screen_target;
    e.call_game = &call_game;
    e.draw_hud_line = &draw_hud_line;
    e.call_confirm = &call_confirm;
    e.call_confirm_done = &call_confirm_done;
    e.call_screen_setter = &call_screen_setter;
    e.call_entity_screen_done = &call_entity_screen_done;
    e.call_entity_screen_ask = &call_entity_screen_ask;
    e.call_entity_nav_push = &call_entity_nav_push;
    e.call_entity_nav_event = &call_entity_nav_event;
    uintptr_t gc = 0, gt = 0;
    if (sigdb::symbol("GetComponent", &gc) && gc &&
        sigdb::symbol("GetTemplateComponent", &gt) && gt) {
        // else the v2 kinds stay off (ui_native_entity_screens.cpp: no client view)
        e.client_world = []() -> uintptr_t { return api()->world(KILN_WORLD_CLIENT); };
        e.component = &client_component;
        e.template_component = &client_template;
        e.singleton = [](uintptr_t world, const char* name) -> uintptr_t {
            return world ? api()->singleton(world, KilnStr{name, std::strlen(name)}) : 0;
        };
        e.call_permissions = &call_permissions;
    }
    e.subscribe_ui_tick = &subscribe_ui_tick;
    // kiln.map v2: keen::HudScreenType by name (kiln.types; -1 while it is not loaded: asked again later)
    e.hud_value = [](const char* name) -> int64_t {
        return kiln::game_enum::value(kiln::game_enum::types(api()), "keen::HudScreenType", name);
    };
    e.type_field = [](const char* type, const char* field, uint64_t* offset, uint32_t* size) {
        return kiln::game_enum::field(kiln::game_enum::types(api()), type, field, offset, size);
    };
    e.call_map_toggle = &call_map_toggle;
    e.call_map_done = &call_map_done;
    e.call_map_focus = &call_map_focus;
    e.call_fog = &call_fog;
    e.call_map_sublayer = &call_map_sublayer;  // kiln.map v4: map layers
    e.call_map_image = &call_map_image;
    e.call_map_layer = &call_map_layer;
    e.call_map_layer_release = &call_map_layer_release;
    e.call_map_canvas = &call_map_canvas;  // kiln.map v5: map canvases
    e.map_readable_span = [](uintptr_t start, size_t bytes) {
        // Require one committed readable region. A pair of readable addresses can span a hole.
        MEMORY_BASIC_INFORMATION m{};
        constexpr DWORD readable = PAGE_READONLY | PAGE_READWRITE | PAGE_WRITECOPY |
                                   PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;
        if (!VirtualQuery(reinterpret_cast<const void*>(start), &m, sizeof m) || m.State != MEM_COMMIT ||
            (m.Protect & PAGE_GUARD) || !(m.Protect & readable)) return false;
        const uintptr_t base = reinterpret_cast<uintptr_t>(m.BaseAddress);
        return start >= base && start - base < m.RegionSize && bytes <= m.RegionSize - (start - base);
    };
    // Subscribe at boot, before mods can register a menu limit. Failure disables only the v5 slots.
    KilnHandle world_events = 0;
    if (tick::subscribe_world(0, &map_world_event, nullptr, &world_events) == KILN_OK) {
        e.map_world = [](uint64_t* session, bool* live) {
            // Only the lifecycle guard and the client's published epoch are needed here.
            // Avoid querying all three world pointers and clocks at every HUD scope.
            return map_world_sample(tick::lifecycle(), session, live);
        };
    }
    e.native_image = &native_image;
    e.map_trace = &map_trace_switch;
    e.features = [] { return sigdb::features(); };
    e.hook_mid_user = &hook_mid_user;
    e.draw_screen_value = &draw_screen_value;
    e.draw_screen_action = &draw_screen_action;
    // kiln.ui.confirm's and kiln.ui.entityscreens' own measured-build gates (ui_native_confirm.cpp and
    // ui_native_entity_screens.cpp hold the SHA each was measured on)
    e.image_is = [](const char* sha256) { return sha256 && image().sha256 == sha256; };
    e.build_verified = [] {
        KilnBuildInfo b{};
        b.size = sizeof b;
        return api()->build_info(&b) == KILN_OK && b.verified != 0;
    };
    e.qualified = [](const char* f, std::string* why) { return sigdb::qualified(f, why); };
    e.log = [](int level, const char* text) { kiln::log::write(level, "kiln", text); };
    e.call_damage_handler = &call_damage_handler;
    e.call_enemy_bar_alpha = &call_enemy_bar_alpha;
    e.gate_noted = &gate_noted;  // the Gate (G15, ui_gate.cpp): each provider and Gem Forge change recorded under its mod
}

bool init() {
    if (image().side != KILN_SIDE_CLIENT) {
        KLOG_I("ui.values: client only, not started on a server");
        return false;
    }
    wire();
    g_owner = reg::owner_create("kiln.ui.values");
    if (reg::add_owner_retiring(g_owner, [](KilnOwner owner, void*) { owner_retired(owner); }, nullptr, nullptr) != KILN_OK)
        return false;
    gate_start(g_owner);  // the client-owned kinds localUi and localMap (ui_gate.cpp)
    // Each feature resolves on its own; the rows (and the client gate) decide at registration time.
    static const char* const kFeatures[] = {"ui.values.detail", "ui.values.slot",          "ui.values.held",
                                            "ui.values.hud",    "ui.values.tooltip_lines", "ui.slots.inspect",
                                            "ui.gemforge.inspect", "gems.sockets", "ui.gemforge.sources",
                                            "ui.tooltip.lines", "ui.tooltip.values", "ui.tooltip.perks", "ui.tooltip.stats",
                                            "ui.slots.click",
                                            "ui.inventory.panels", "ui.slots.tint", "ui.chest.buttons", "map.view",
                                            "map.view.clip", "ui.hud.lines", "ui.hud.banner", "ui.confirm",
                                            "ui.entity_screens", "ui.entity_screens.nav", "ui.game_hints",
                                            "ui.game_compass", "ui.damage_numbers"};
    if (!env().layout_supported())
        for (uint32_t k = 0; k < kLists; ++k)
            if (row_of(k)) disable_kind(k, "private UI layout is not measured for this client image");
    confirm_boot();  // kiln.ui.confirm: its row off on a client build the dialog was not measured on
    entity_screens_boot();  // kiln.ui.entityscreens: the same for the game's screens about an entity
    entity_nav_boot();      // v3: the same for an entity screen's navigation bar
    std::string on, off;
    for (const char* f : kFeatures) {
        std::string& to = sigdb::feature(f) ? on : off;
        to += ' ';
        to += f;
    }
    KLOG_I(
        "ui.values: features resolved:%s; not resolved:%s. A kind hooks the game when its first provider "
        "registers and its row is available; slot inspection also hooks on first copy_slots",
        on.empty() ? " none" : on.c_str(), off.empty() ? " none" : off.c_str());
    std::string key;
    if (probe_switch(&key)) probe_start(g_owner, key.c_str());
    return true;
}

}  // namespace
}  // namespace kiln::uivalues

KILN_SERVICE_ON(ui_values, KILN_UI_VALUES_SERVICE, KILN_UI_VALUES_VERSION, kiln::uivalues::table(),
                &kiln::uivalues::init, ::kiln::svc::kClientSide);

namespace {
// kiln.ui.inventory shares kiln.ui.values' registry, environment and slot frames: available where that one is.
bool inventory_init() { return kiln::image().side == KILN_SIDE_CLIENT; }

bool hudline_init() {
    if (!inventory_init()) return false;
    KilnHandle h = 0;
    return kiln::tick::subscribe_world(0, &kiln::uivalues::hudline_world_event, nullptr, &h) == KILN_OK;
}
bool damagenumbers_init() {
    if (!inventory_init()) return false;
    KilnHandle h = 0;
    return kiln::tick::subscribe_world(0, &kiln::uivalues::damagenumbers_world_event, nullptr, &h) == KILN_OK;
}
bool enemybars_init() {
    if (!inventory_init()) return false;
    KilnHandle h = 0;
    return kiln::tick::subscribe_world(0, &kiln::uivalues::enemybars_world_event, nullptr, &h) == KILN_OK;
}
bool playerbars_init() {
    if (!inventory_init()) return false;
    KilnHandle h = 0;
    return kiln::tick::subscribe_world(0, &kiln::uivalues::playerbars_world_event, nullptr, &h) == KILN_OK;
}
}  // namespace
KILN_SERVICE_ON(ui_inventory, KILN_UI_INVENTORY_SERVICE, KILN_UI_INVENTORY_VERSION, kiln::uivalues::inventory_table(),
                &inventory_init, ::kiln::svc::kClientSide);

// Independent v1 table; no append to any shared service ABI.
KILN_SERVICE_ON(ui_item_detail, KILN_UI_ITEM_DETAIL_SERVICE, KILN_UI_ITEM_DETAIL_VERSION,
                kiln::uivalues::item_detail_table(), &inventory_init, ::kiln::svc::kClientSide);

KILN_SERVICE_ON(ui_slots, KILN_UI_SLOTS_SERVICE, KILN_UI_SLOTS_VERSION, kiln::uivalues::slots_table(), &inventory_init,
                ::kiln::svc::kClientSide);

KILN_SERVICE_ON(ui_tints, KILN_UI_TINTS_SERVICE, KILN_UI_TINTS_VERSION, kiln::uivalues::tints_table(), &inventory_init,
                ::kiln::svc::kClientSide);

KILN_SERVICE_ON(ui_chest, KILN_UI_CHEST_SERVICE, KILN_UI_CHEST_VERSION, kiln::uivalues::chest_table(), &inventory_init,
                ::kiln::svc::kClientSide);

// kiln.map v1 (GitHub issue 154): the world map's view; shares kiln.ui.values' environment and installers.
KILN_SERVICE_ON(map, KILN_MAP_SERVICE, KILN_MAP_VERSION, kiln::uivalues::map_table(), &inventory_init,
                ::kiln::svc::kClientSide);

// kiln.ui.confirm v1 (0.2.0-dev.32.2, EMBER #14c): a mod's question in the game's confirmation dialog; first status or
// request schedules its hooks for the next post-frame UI tick (never patches on a calling worker).
KILN_SERVICE_ON(ui_confirm, KILN_UI_CONFIRM_SERVICE, KILN_UI_CONFIRM_VERSION, kiln::uivalues::confirm_table(),
                &inventory_init, ::kiln::svc::kClientSide);

// kiln.ui.entityscreens v1 (0.2.0-dev.32.2, EMBER #14d): an NPC's or a station's crafting screen for the local player;
// first status or request schedules its hook for the next post-frame UI tick (never patches on a calling worker).
KILN_SERVICE_ON(ui_entity_screens, KILN_UI_ENTITY_SCREENS_SERVICE, KILN_UI_ENTITY_SCREENS_VERSION,
                kiln::uivalues::entity_screens_table(), &inventory_init, ::kiln::svc::kClientSide);

// Kiln.Blocks' notices in the game's HUD (0.2.0-dev.31.35): draw hooks go in at its first prepare.
KILN_SERVICE_ON(ui_hudline, KILN_UI_HUDLINE_SERVICE, KILN_UI_HUDLINE_VERSION, kiln::uivalues::hudline_table(),
                &hudline_init, ::kiln::svc::kClientSide);

// Kiln.Ui's GameHints in the game's key-hint bar and the game compass's layout (0.2.0-dev.32.13): hooks go in at its first
// prepare (Kiln.Ui calls it on the UI tick).
KILN_SERVICE_ON(ui_gamehud, KILN_UI_GAMEHUD_SERVICE, KILN_UI_GAMEHUD_VERSION, kiln::uivalues::gamehud_table(),
                &inventory_init, ::kiln::svc::kClientSide);

// Mods' rows on the game's own screens (0.2.0-dev.32.15, EMBER #14b): hooks go in at the first prepare (Kiln.Ui calls it
// on the UI tick); each screen is sigdb data (ui.screen_rows.<keen::HudScreenType name>).
KILN_SERVICE_ON(ui_screenrows, KILN_UI_SCREENROWS_SERVICE, KILN_UI_SCREENROWS_VERSION,
                kiln::uivalues::screenrows_table(), &inventory_init, ::kiln::svc::kClientSide);

// Client floating damage numbers (kiln#217): per-number edit/hide, global hide, live snapshot reads.
KILN_SERVICE_ON(ui_damagenumbers, KILN_UI_DAMAGENUMBERS_SERVICE, KILN_UI_DAMAGENUMBERS_VERSION,
                kiln::uivalues::damagenumbers_table(), &damagenumbers_init, ::kiln::svc::kClientSide);

// Client enemy overhead health bars & level badges (kiln#243): global/per-enemy hide and live anchor reads.
KILN_SERVICE_ON(ui_enemybars, KILN_UI_ENEMYBARS_SERVICE, KILN_UI_ENEMYBARS_VERSION,
                kiln::uivalues::enemybars_table(), &enemybars_init, ::kiln::svc::kClientSide);

// The local player's HUD bars (kiln#259): anchors, per-bar tick spacing and the HUD's focus-full cue.
KILN_SERVICE_ON(ui_playerbars, KILN_UI_PLAYERBARS_SERVICE, KILN_UI_PLAYERBARS_VERSION,
                kiln::uivalues::playerbars_table(), &playerbars_init, ::kiln::svc::kClientSide);

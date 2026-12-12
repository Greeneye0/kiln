// SPDX-License-Identifier: MIT
// gate: binder localUi
// The local player's HUD bars (kiln.ui.playerbars v1, kiln#259).
//
// Hooks (installed at the first prepare, client only):
// - ui/GameUiFrame (before/after, priority 79): the frame's viewport and pixels-per-unit for canvas -> screen, and the
//   end of the frame (the staged bars are committed, the cue's frame count goes down).
// - ui/ResourceBar (before/after): the game's resource bar widget. Before: which of the four bars the style is (style -
//   UI bundle, sigdb ui/pb.style_*; any other bar is left alone), a mod's tick spacing written as the widget's fraction
//   (the game's is kept), the HUD focus-full cue posted when one is queued. After: the game's fraction put back, the
//   root rectangle the widget returned and the bar's value/max staged for the frame.
// Nothing of the game's state is changed: the tick fraction is the game's again before the widget returns, and the cue is
// the HUD event the game itself posts when focus reaches its max (ui/HudEventPost, sigdb ui/hud.special_full).
//
// Shields (absorbs, sigdb ui-shield-bars.json, docs/re/game-ui.md "Shields on health bars"):
// - The local player's HUD health bar (feature ui.shield_bars): the widget draws a "rising" segment after the fill, from
//   the fill's end to the bar's trail end (+ui/pb.bar_trail), in the style's rising colour (+ui/pb.style_rising), when the
//   bar is not falling (+ui/pb.bar_falling 0) and its rising byte (+ui/pb.bar_rising) is set. Before the health bar draws,
//   the hook supplies a private style with the shield's colour and strength. It sets the trail, flags and (on overflow)
//   fill +ui/pb.bar_fill for the draw and restores the bar on return or unwind.
// - Over-head bars (feature ui.shield_overhead): raw hooks on ui/DrawCachedHealthWidget (the widget drawn, per thread) and
//   ui/OverheadBarFill(size, colours, fill, trail, flag), the helper that draws the health fill and its damage trail in the
//   colour block's trail colour (+ui/ohb.trail_colour). Its first call per widget with flag 0 is the health bar: Kiln calls
//   it with its own fill and trail width and a copy of the colour block holding the shield colour. No game memory written.
#include "ui_playerbars_core.h"

#include <atomic>
#include <cmath>
#include <cstring>
#include <exception>
#include <mutex>
#include <string>

#include "../../abi/kiln_api.h"
#include "game_functions/ui.g.h"
#include "ui_values_internal.h"

namespace kiln::uivalues {

namespace pb = kiln::ui::playerbars;

namespace {
namespace pb_impl {

#ifdef _WIN32
#define KILN_PB_FASTCALL __fastcall
#else
#define KILN_PB_FASTCALL
#endif

using GameUiFrameFn = void(KILN_PB_FASTCALL*)(void* sys10, void* p2);
using ResourceBarFn = void*(KILN_PB_FASTCALL*)(void* out, void* bar, const void* style);
// DrawCachedHealthWidget(widget): one argument; the others pass through untouched.
using DrawWidgetFn = void*(KILN_PB_FASTCALL*)(void* widget, void* a2, void* a3, void* a4);
// OverheadBarFill(Vec2 size, const Colour* colours, float fill, float trail, bool flag): the fifth is a stack slot.
using OverheadFillFn = void(KILN_PB_FASTCALL*)(uint64_t size, const void* colours, float fill, float trail, uint64_t flag);

struct Sites {
    uintptr_t game_ui_frame = 0;
    uintptr_t resource_bar = 0;
    uintptr_t ui_app = 0;
    uintptr_t hud_event_post = 0;
    uintptr_t draw_widget = 0;   // ui/DrawCachedHealthWidget (ui.shield_overhead)
    uintptr_t overhead_fill = 0; // ui/OverheadBarFill (ui.shield_overhead)
};

constexpr const char* kReadyMsg = "ready";
constexpr uint32_t kDepthMax = 8;  // nested ResourceBar calls tracked per thread (the game does not nest them)

std::mutex g_init_mu;
std::atomic<int> g_ready{0};  // 0 = not tried, 1 = ready, -1 = unavailable
std::atomic<bool> g_cue_ready{false};
std::string g_why;
Sites g_sites{};
pb::Layout g_l{};
int64_t g_cue_type = -1;
GameUiFrameFn g_orig_frame = nullptr;
ResourceBarFn g_orig_bar = nullptr;
DrawWidgetFn g_orig_draw_widget = nullptr;
OverheadFillFn g_orig_overhead_fill = nullptr;
std::atomic<bool> g_shield_own_ready{false};
std::atomic<bool> g_shield_overhead_ready{false};
pb::ShieldLayout g_sl{};
pb::OverheadLayout g_ol{};
pb::ShieldTable g_shields;

struct PbGfSubs {
    gf::Subscription frame_after, frame_before, bar_after, bar_before;
    void reset() noexcept {
        bar_before.reset();
        bar_after.reset();
        frame_before.reset();
        frame_after.reset();
    }
};
PbGfSubs* g_gf = new PbGfSubs;

pb::TickOverrides g_ticks;
pb::Live g_live;
pb::CueQueue g_cue;

struct Pending {
    int bar = -1;
    uintptr_t bar_ptr = 0;
    uintptr_t out = 0;
    bool restore = false;
    float game_fraction = 0.0f;
    int32_t value = 0;
    int32_t max = 0;
    bool overridden = false;
    float spacing = 0.0f;  // the mod's spacing drawn (0 when it was too fine for the bar: no ticks)
    // a shield drawn on the health bar: the game's values to put back
    bool shield = false;
    bool shield_fill = false;  // the fill was moved (the shield overflows the bar)
    int32_t shield_amount = 0;
    alignas(16) uint8_t shield_style[pb::kHudStyleBytes]{};
    float game_fill = 0.0f, game_trail = 0.0f;
    uint8_t game_falling = 0, game_rising = 0;
};

thread_local int t_frame_depth = 0;
thread_local pb::FrameMetrics t_metrics{};
thread_local pb::Staged t_staged{};
thread_local Pending t_pending[kDepthMax]{};
thread_local uint32_t t_bar_depth = 0;
thread_local uintptr_t t_widget = 0;      // the over-head widget DrawCachedHealthWidget draws (0 = none)
thread_local uint32_t t_widget_fills = 0; // its OverheadBarFill calls so far

template <typename T>
bool rd(uintptr_t addr, T* out) {
    return addr != 0 && env().read && env().read(out, addr, sizeof(T));
}

bool read_sigdb_and_layout(std::string* why) {
    if (env().client_side && !env().client_side()) {
        *why = "kiln.ui.playerbars is client-only";
        return false;
    }
    if (!env().symbol || !env().constant || !env().feature_open || !env().feature_open("ui.player_bars")) {
        *why = "sigdb feature ui.player_bars is not active on this game build";
        return false;
    }
    Sites s{};
    pb::Layout l{};
    auto sym = [&](const char* name, uintptr_t* out) {
        if (env().symbol(name, out) && *out != 0) return true;
        *why = std::string("missing sigdb symbol: ") + name;
        return false;
    };
    auto cst = [&](const char* name, int64_t* out) {
        int64_t v = 0;
        if (env().constant(name, &v)) {
            *out = v;
            return true;
        }
        *why = std::string("missing sigdb constant: ") + name;
        return false;
    };
    if (!sym("ui/GameUiFrame", &s.game_ui_frame) || !sym("ui/ResourceBar", &s.resource_bar) ||
        !sym("ui/UiApp", &s.ui_app)) {
        return false;
    }
    if (!cst("ui/pb.bundle", &l.bundle) || !cst("ui/pb.style_health", &l.style[KILN_UI_PLAYERBAR_HEALTH]) ||
        !cst("ui/pb.style_mana", &l.style[KILN_UI_PLAYERBAR_MANA]) ||
        !cst("ui/pb.style_stamina", &l.style[KILN_UI_PLAYERBAR_STAMINA]) ||
        !cst("ui/pb.style_focus", &l.style[KILN_UI_PLAYERBAR_FOCUS]) || !cst("ui/pb.bar_tick", &l.bar_tick) ||
        !cst("ui/pb.bar_values", &l.bar_values) || !cst("ui/sys.frame_arg", &l.sys_frame_arg) ||
        !cst("ui/sys.viewport", &l.sys_viewport) || !cst("ui/sys.px_per_unit", &l.sys_ppu)) {
        return false;
    }
    if (!pb::layout_fits(l)) {
        *why = "sigdb layout values out of bounds for ui.player_bars";
        return false;
    }
    // The HUD cue is optional: its own feature.
    int64_t cue = -1;
    uintptr_t post = 0;
    const bool cue_ok = env().feature_open("ui.focus_full_cue") && env().symbol("ui/HudEventPost", &post) && post != 0 &&
                        env().constant("ui/hud.special_full", &cue) && cue > 0 && cue <= UINT8_MAX;
    s.hud_event_post = cue_ok ? post : 0;
    g_cue_type = cue_ok ? cue : -1;
    g_cue_ready.store(cue_ok, std::memory_order_release);
    // Shields: each part is optional, its own feature.
    pb::ShieldLayout sl{};
    const bool measured = env().layout_supported && env().layout_supported();
    const bool own_ok = env().feature_open("ui.shield_bars") && measured && env().constant("ui/pb.bar_scale", &sl.bar_scale) &&
                        env().constant("ui/pb.bar_fill", &sl.bar_fill) && env().constant("ui/pb.bar_trail", &sl.bar_trail) &&
                        env().constant("ui/pb.bar_falling", &sl.bar_falling) &&
                        env().constant("ui/pb.bar_rising", &sl.bar_rising) &&
                        env().constant("ui/pb.style_rising", &sl.style_rising) && pb::shield_layout_fits(sl);
    g_sl = own_ok ? sl : pb::ShieldLayout{};
    g_shield_own_ready.store(own_ok, std::memory_order_release);
    pb::OverheadLayout ol{};
    uintptr_t draw_widget = 0, overhead_fill = 0;
    const bool overhead_ok = env().feature_open("ui.shield_overhead") && measured &&
                             env().symbol("ui/DrawCachedHealthWidget", &draw_widget) && draw_widget != 0 &&
                             env().symbol("ui/OverheadBarFill", &overhead_fill) && overhead_fill != 0 &&
                             env().constant("ui/eb.w_entity", &ol.w_entity) &&
                             env().constant("ui/eb.w_max_health", &ol.w_max_health) &&
                             env().constant("ui/ohb.trail_colour", &ol.trail_colour) && pb::overhead_layout_fits(ol);
    s.draw_widget = overhead_ok ? draw_widget : 0;
    s.overhead_fill = overhead_ok ? overhead_fill : 0;
    g_ol = overhead_ok ? ol : pb::OverheadLayout{};
    g_shield_overhead_ready.store(false, std::memory_order_release);  // set once its hooks are in
    g_sites = s;
    g_l = l;
    return true;
}

void read_frame_metrics(uintptr_t sys10) {
    t_metrics = pb::FrameMetrics{};
    if (!sys10 || sys10 <= static_cast<uintptr_t>(g_l.sys_frame_arg)) return;
    const uintptr_t sys = sys10 - static_cast<uintptr_t>(g_l.sys_frame_arg);
    float vp[4]{};
    float ppu = 0.0f;
    if (env().read && env().read(vp, sys + static_cast<uintptr_t>(g_l.sys_viewport), sizeof vp) &&
        rd(sys + static_cast<uintptr_t>(g_l.sys_ppu), &ppu) && pb::metrics_ok(vp[0], vp[1], vp[2], vp[3], ppu)) {
        t_metrics.valid = true;
        t_metrics.vx = vp[0];
        t_metrics.vy = vp[1];
        t_metrics.ppu = ppu;
    }
}

void frame_before(void* sys10) {
    if (g_ready.load(std::memory_order_acquire) != 1) return;
    if (t_frame_depth++ > 0) return;
    g_live.begin(t_staged);
    read_frame_metrics(reinterpret_cast<uintptr_t>(sys10));
}

void frame_after(bool unwinding = false) {
    if (t_frame_depth <= 0) return;
    if (--t_frame_depth > 0) return;
    if (!unwinding) g_live.commit(t_staged);  // an unwound frame's partial bars are not published
    t_staged.clear();
    t_metrics = pb::FrameMetrics{};
    g_cue.frame_end();
}

uintptr_t read_bundle() {
    uintptr_t app = 0, bundle = 0;
    if (!rd(g_sites.ui_app, &app) || !app) return 0;
    if (!rd(app + static_cast<uintptr_t>(g_l.bundle), &bundle)) return 0;
    return bundle;
}

void post_cue() {
    const uintptr_t fn = g_sites.hud_event_post;
    if (!fn || g_cue_type <= 0) return;
    const uint8_t type = static_cast<uint8_t>(g_cue_type);
    const KilnGateFunctionsApi* api = gf_api();
    if (gf_use_or_prod(api, api && gf::ui::hudEventPost::is_resolved(api))) {
        (void)gf::ui::hudEventPost::call(api, 0, type, 0);
    } else if (env().call_game) {
        uint64_t rax = 0;
        (void)env().call_game(fn, type, 0, &rax);
    }
}

void shield_after(Pending& p);

// The local player's shield on its health bar: the widget's rising segment set for it (see the file's comment).
void shield_before(Pending& p, const void*& style) {
    if (!g_shield_own_ready.load(std::memory_order_acquire) || !style || !env().write) return;
    int32_t amount = 0;
    uint32_t rgba = 0;
    if (!g_shields.own(&amount, &rgba)) return;
    const pb::ShieldLayout& l = g_sl;
    const uintptr_t b = p.bar_ptr;
    float scale = 0.0f, fill = 0.0f, trail = 0.0f;
    uint8_t falling = 0, rising = 0;
    if (!rd(b + static_cast<uintptr_t>(l.bar_scale), &scale) || !rd(b + static_cast<uintptr_t>(l.bar_fill), &fill) ||
        !rd(b + static_cast<uintptr_t>(l.bar_trail), &trail) || !rd(b + static_cast<uintptr_t>(l.bar_falling), &falling) ||
        !rd(b + static_cast<uintptr_t>(l.bar_rising), &rising) ||
        !rd(reinterpret_cast<uintptr_t>(style), &p.shield_style)) {
        return;
    }
    if (!std::isfinite(scale) || !(scale > 0.0f) || !std::isfinite(fill) || !std::isfinite(trail)) return;
    const pb::Segment seg = pb::shield_segment(fill / scale, amount, p.max, t_staged.health_width * t_metrics.ppu);
    if (!seg.ok) return;
    p.game_fill = fill;
    p.game_trail = trail;
    p.game_falling = falling;
    p.game_rising = rising;
    const float new_trail = seg.end * scale;
    const float new_fill = seg.fill * scale;
    const uint8_t zero = 0, one = 1;
    // The game's style is shared and can be read-only. Set both halves of its rising colour for just this draw.
    const pb::ShieldColour colour{pb::abgr_of_rgba(rgba), 1.0f};
    std::memcpy(p.shield_style + l.style_rising, &colour, sizeof colour);
    p.shield_fill = new_fill != fill;
    // all or nothing: what went in is what comes back out in shield_after
    p.shield = true;
    p.shield_amount = amount;
    bool ok = env().write(b + static_cast<uintptr_t>(l.bar_trail), &new_trail, sizeof new_trail) &&
              env().write(b + static_cast<uintptr_t>(l.bar_falling), &zero, 1) &&
              env().write(b + static_cast<uintptr_t>(l.bar_rising), &one, 1);
    if (ok && p.shield_fill) ok = env().write(b + static_cast<uintptr_t>(l.bar_fill), &new_fill, sizeof new_fill);
    if (ok) style = p.shield_style;
    else shield_after(p);  // restore before the widget draws a partial shield
}

void shield_after(Pending& p) {
    if (!p.shield || !env().write) return;
    const pb::ShieldLayout& l = g_sl;
    const uintptr_t b = p.bar_ptr;
    (void)env().write(b + static_cast<uintptr_t>(l.bar_trail), &p.game_trail, sizeof p.game_trail);
    (void)env().write(b + static_cast<uintptr_t>(l.bar_falling), &p.game_falling, 1);
    (void)env().write(b + static_cast<uintptr_t>(l.bar_rising), &p.game_rising, 1);
    if (p.shield_fill) (void)env().write(b + static_cast<uintptr_t>(l.bar_fill), &p.game_fill, sizeof p.game_fill);
    p.shield = false;
}

void bar_before(void* out, void* bar, const void*& style) {
    const uint32_t depth = t_bar_depth++;
    if (depth >= kDepthMax) return;
    Pending& p = t_pending[depth];
    p = Pending{};
    if (g_ready.load(std::memory_order_acquire) != 1 || !bar || !out) return;
    const int which = pb::bar_of_style(g_l, read_bundle(), reinterpret_cast<uintptr_t>(style));
    if (which < 0) return;
    p.bar = which;
    p.bar_ptr = reinterpret_cast<uintptr_t>(bar);
    p.out = reinterpret_cast<uintptr_t>(out);
    int32_t values[2]{};
    if (env().read && env().read(values, p.bar_ptr + static_cast<uintptr_t>(g_l.bar_values), sizeof values)) {
        p.value = values[0];
        p.max = values[1];
    }
    const uintptr_t tick_at = p.bar_ptr + static_cast<uintptr_t>(g_l.bar_tick);
    float game = 0.0f;
    const bool have_game = rd(tick_at, &game);
    p.game_fraction = have_game && std::isfinite(game) ? game : 0.0f;
    float spacing = 0.0f;
    if (have_game && g_ticks.get(static_cast<uint32_t>(which), &spacing) && env().write) {
        const float frac = pb::fraction_for(spacing, p.max);
        if (env().write(tick_at, &frac, sizeof frac)) {
            p.restore = true;
            p.overridden = true;
            p.spacing = frac > 0.0f ? spacing : 0.0f;
        }
    }
    if (which == KILN_UI_PLAYERBAR_HEALTH) shield_before(p, style);
    if (g_cue.pending() && g_cue.take()) post_cue();  // the HUD draws: UiApp and its UI data are live
}

void bar_after(bool unwinding = false) {
    if (t_bar_depth == 0) return;
    const uint32_t depth = --t_bar_depth;
    if (depth >= kDepthMax) return;
    Pending& p = t_pending[depth];
    if (p.bar < 0) return;
    if (p.restore && env().write) {
        (void)env().write(p.bar_ptr + static_cast<uintptr_t>(g_l.bar_tick), &p.game_fraction, sizeof p.game_fraction);
    }
    const int32_t shield_drawn = p.shield ? p.shield_amount : 0;
    shield_after(p);
    float rect[4]{};
    if (unwinding || !env().read || !env().read(rect, p.out, sizeof rect) || !pb::rect_ok(rect)) {
        p.bar = -1;
        return;
    }
    KilnUiPlayerBarSnapshot row{};
    row.size = sizeof row;
    row.bar = static_cast<uint32_t>(p.bar);
    row.value = p.value;
    row.max = p.max;
    row.canvas_x = rect[0];
    row.canvas_y = rect[1];
    row.canvas_w = rect[2];
    row.canvas_h = rect[3];
    pb::to_screen(t_metrics, &row);
    row.game_tick_spacing = pb::spacing_for(p.game_fraction, p.max);
    if (p.overridden) {
        row.flags |= KILN_UI_PLAYERBAR_SNAP_TICKS_SET;
        row.tick_spacing = p.spacing;
    } else {
        row.tick_spacing = row.game_tick_spacing;
    }
    if (shield_drawn > 0) {
        row.flags |= KILN_UI_PLAYERBAR_SNAP_SHIELD;
        row.shield = shield_drawn;
    }
    t_staged.put(row);
    p.bar = -1;
}

// The raw hooks (host tests and any build without gameFunctions). An exception that leaves the game's function closes
// the frame or the bar as unwinding (the tick fraction is put back, nothing partial is published); exceptions already
// in flight when the hook was entered (a draw from a destructor) do not count.
void KILN_PB_FASTCALL hk_frame(void* sys10, void* p2) {
    GameUiFrameFn orig = g_orig_frame;
    if (!orig) return;
    frame_before(sys10);
    struct Close {
        int in_flight = std::uncaught_exceptions();
        ~Close() { frame_after(std::uncaught_exceptions() > in_flight); }
    } close;
    orig(sys10, p2);
}

void* KILN_PB_FASTCALL hk_bar(void* out, void* bar, const void* style) {
    ResourceBarFn orig = g_orig_bar;
    if (!orig) return out;
    bar_before(out, bar, style);
    struct Close {
        int in_flight = std::uncaught_exceptions();
        ~Close() { bar_after(std::uncaught_exceptions() > in_flight); }
    } close;
    return orig(out, bar, style);
}

// Over-head bars: the widget being drawn, for the fill helper it calls.
void* KILN_PB_FASTCALL hk_draw_widget(void* widget, void* a2, void* a3, void* a4) {
    DrawWidgetFn orig = g_orig_draw_widget;
    if (!orig) return nullptr;
    struct Keep {
        uintptr_t widget = t_widget;
        uint32_t fills = t_widget_fills;
        ~Keep() {
            t_widget = widget;
            t_widget_fills = fills;
        }
    } keep;
    t_widget = reinterpret_cast<uintptr_t>(widget);
    t_widget_fills = 0;
    return orig(widget, a2, a3, a4);
}

// The over-head bar's health fill: with a shield, Kiln's fill and trail width and a colour block whose trail colour is the
// shield's (a copy: the caller's block is left as it is).
void KILN_PB_FASTCALL hk_overhead_fill(uint64_t size, const void* colours, float fill, float trail, uint64_t flag) {
    OverheadFillFn orig = g_orig_overhead_fill;
    if (!orig) return;
    const uintptr_t widget = t_widget;
    const uint32_t nth = widget ? t_widget_fills++ : 1u;
    alignas(16) uint8_t copy[pb::kOverheadStyleBytes];
    if (nth == 0 && (flag & 0xffu) == 0 && colours && g_shield_overhead_ready.load(std::memory_order_acquire) &&
        g_shields.count() != 0) {
        const pb::OverheadLayout& l = g_ol;
        uint32_t entity = 0;
        int32_t max = 0;
        pb::ShieldTable::Entry e{};
        if (rd(widget + static_cast<uintptr_t>(l.w_entity), &entity) && entity != 0 &&
            rd(widget + static_cast<uintptr_t>(l.w_max_health), &max) && g_shields.get(entity, &e)) {
            float width;
            std::memcpy(&width, &size, sizeof width);  // first component of the helper's Vec2
            const float width_px = t_metrics.valid ? width * t_metrics.ppu : width;
            const pb::Segment seg = pb::shield_segment(fill, e.amount, max, width_px);
            if (seg.ok && env().read && env().read(copy, reinterpret_cast<uintptr_t>(colours), sizeof copy)) {
                const pb::ShieldColour colour{pb::abgr_of_rgba(e.rgba), 1.0f};
                std::memcpy(copy + l.trail_colour, &colour, sizeof colour);
                orig(size, copy, seg.fill, seg.end - seg.fill, flag);
                return;
            }
        }
    }
    orig(size, colours, fill, trail, flag);
}

bool install_overhead() {
    if (!g_sites.draw_widget || !g_sites.overhead_fill || !env().hook_raw) return false;
    if (!g_orig_draw_widget &&
        (env().hook_raw(g_sites.draw_widget, "ui.playerbars/DrawCachedHealthWidget", 0,
                        reinterpret_cast<void*>(&hk_draw_widget), reinterpret_cast<void**>(&g_orig_draw_widget)) != KILN_OK ||
         !g_orig_draw_widget)) {
        return false;
    }
    if (!g_orig_overhead_fill &&
        (env().hook_raw(g_sites.overhead_fill, "ui.playerbars/OverheadBarFill", 0,
                        reinterpret_cast<void*>(&hk_overhead_fill),
                        reinterpret_cast<void**>(&g_orig_overhead_fill)) != KILN_OK ||
         !g_orig_overhead_fill)) {
        return false;  // the widget hook stays in and passes straight through
    }
    return true;
}

bool ensure_ready(std::string* why) {
    const int state = g_ready.load(std::memory_order_acquire);
    if (state != 0) {
        std::lock_guard lk(g_init_mu);
        if (why) *why = state == 1 ? std::string(kReadyMsg) : g_why;
        return state == 1;
    }
    std::lock_guard lk(g_init_mu);
    const int again = g_ready.load(std::memory_order_acquire);
    if (again != 0) {
        if (why) *why = again == 1 ? std::string(kReadyMsg) : g_why;
        return again == 1;
    }
    std::string err;
    // A raw hook that went in stays in (kiln.hooks has no removal here) and must keep calling the game's function, so
    // g_orig_* stay as they are: the hooks pass straight through while g_ready is -1.
    auto fail = [&](const std::string& reason) {
        g_gf->reset();
        g_why = reason;
        g_ready.store(-1, std::memory_order_release);
        if (why) *why = g_why;
        return false;
    };
    if (!read_sigdb_and_layout(&err)) return fail(err);

    const KilnGateFunctionsApi* api = gf_api();
    const bool frame_gf = gf_use_or_prod(api, api && gf::ui::gameUiFrame::is_resolved(api));
    const bool bar_gf = gf_use_or_prod(api, api && gf::ui::resourceBar::is_resolved(api));
    if ((!frame_gf || !bar_gf) && !env().hook_raw) return fail("kiln.hooks is unavailable");

    bool ok = true;
    if (frame_gf) {
        g_gf->frame_after = gf::ui::gameUiFrame::after(
            api, 0, [](const gf::ui::gameUiFrame::AfterEvent& ev) { frame_after(ev.unwinding()); }, 79, 0, "ui.playerbars/GameUiFrame");
        if (g_gf->frame_after.ok()) {
            g_gf->frame_before = gf::ui::gameUiFrame::before(
                api, 0, [](const gf::ui::gameUiFrame::BeforeEvent& ev) { frame_before(ev.uiSystem); }, 79, 0,
                "ui.playerbars/GameUiFrame");
        }
        ok = g_gf->frame_after.ok() && g_gf->frame_before.ok();
    } else {
        ok = env().hook_raw(g_sites.game_ui_frame, "ui.playerbars/GameUiFrame", 79, reinterpret_cast<void*>(&hk_frame),
                            reinterpret_cast<void**>(&g_orig_frame)) == KILN_OK &&
             g_orig_frame != nullptr;
    }
    if (ok) {
        if (bar_gf) {
            // AFTER first so that every BEFORE that ran is closed by its AFTER.
            g_gf->bar_after = gf::ui::resourceBar::after(
                api, 0, [](const gf::ui::resourceBar::AfterEvent& ev) { bar_after(ev.unwinding()); }, 0, 0, "ui.playerbars/ResourceBar");
            if (g_gf->bar_after.ok()) {
                g_gf->bar_before = gf::ui::resourceBar::before(
                    api, 0,
                    [](gf::ui::resourceBar::BeforeEvent& ev) { bar_before(ev.outRect, ev.bar, ev.style); }, 0, 0,
                    "ui.playerbars/ResourceBar");
            }
            ok = g_gf->bar_after.ok() && g_gf->bar_before.ok();
        } else {
            ok = env().hook_raw(g_sites.resource_bar, "ui.playerbars/ResourceBar", 0, reinterpret_cast<void*>(&hk_bar),
                                reinterpret_cast<void**>(&g_orig_bar)) == KILN_OK &&
                 g_orig_bar != nullptr;
        }
    }
    if (!ok) return fail("installing ui.player_bars hooks failed");
    // over-head shields: optional, the bars work without them
    g_shield_overhead_ready.store(install_overhead(), std::memory_order_release);
    g_why = kReadyMsg;
    g_ready.store(1, std::memory_order_release);
    if (why) *why = g_why;
    return true;
}

void write_reason(char* dst, size_t cap, const std::string& src) {
    if (!dst || cap == 0) return;
    const size_t n = (std::min)(src.size(), cap - 1);
    if (n > 0) std::memcpy(dst, src.data(), n);
    dst[n] = '\0';
}

bool owner_ok(KilnOwner owner) { return !owner || !env().owner_alive || env().owner_alive(owner); }

KilnResult KILN_CALL api_prepare(KilnUiPlayerBarsStatus* status) {
    if (!status || status->size < sizeof(KilnUiPlayerBarsStatus)) return KILN_ERR_INVALID_ARGUMENT;
    std::string why;
    const bool ok = ensure_ready(&why);
    status->ready = ok ? 1u : 0u;
    status->overrides = g_ticks.count();
    status->cue_ready = ok && g_cue_ready.load(std::memory_order_acquire) ? 1u : 0u;
    status->frame = g_live.frame();
    write_reason(status->reason, KILN_UI_PLAYERBARS_REASON_MAX, why);
    status->shields = 0;
    if (ok && g_shield_own_ready.load(std::memory_order_acquire)) status->shields |= KILN_UI_PLAYERBARS_SHIELD_OWN;
    if (ok && g_shield_overhead_ready.load(std::memory_order_acquire)) status->shields |= KILN_UI_PLAYERBARS_SHIELD_OVERHEAD;
    return ok ? KILN_OK : KILN_ERR_UNAVAILABLE;
}

KilnResult KILN_CALL api_copy(KilnUiPlayerBarSnapshot* out, uint32_t capacity, uint32_t* out_count, uint64_t* out_frame) {
    if (!out_count || (capacity > 0 && !out)) return KILN_ERR_INVALID_ARGUMENT;
    g_live.copy(out, capacity, out_count, out_frame);
    return KILN_OK;
}

KilnResult KILN_CALL api_set_tick_spacing(KilnOwner owner, uint32_t bar, float spacing) {
    if (bar >= pb::kBars || !pb::valid_spacing(spacing)) return KILN_ERR_INVALID_ARGUMENT;
    if (!owner_ok(owner)) return KILN_ERR_REVOKED;
    if (!ensure_ready(nullptr)) return KILN_ERR_UNAVAILABLE;
    return g_ticks.set(owner, bar, spacing, &owner_ok) ? KILN_OK : KILN_ERR_REVOKED;
}

KilnResult KILN_CALL api_clear_tick_spacing(KilnOwner owner, uint32_t bar) {
    if (bar >= pb::kBars) return KILN_ERR_INVALID_ARGUMENT;
    if (!owner_ok(owner)) return KILN_ERR_REVOKED;
    g_ticks.clear(owner, bar);
    return KILN_OK;
}

KilnResult KILN_CALL api_get_tick_spacing(uint32_t bar, float* out_spacing, uint32_t* out_set) {
    if (bar >= pb::kBars || !out_spacing || !out_set) return KILN_ERR_INVALID_ARGUMENT;
    float s = 0.0f;
    const bool set = g_ticks.get(bar, &s);
    *out_spacing = set ? s : 0.0f;
    *out_set = set ? 1u : 0u;
    return KILN_OK;
}

KilnResult KILN_CALL api_focus_full_cue(KilnOwner owner) {
    if (!owner_ok(owner)) return KILN_ERR_REVOKED;
    if (!ensure_ready(nullptr) || !g_cue_ready.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;
    g_cue.request();
    return KILN_OK;
}

KilnResult KILN_CALL api_set_own_shield(int32_t amount, uint32_t rgba) {
    g_shields.set_own(amount, rgba);
    return ensure_ready(nullptr) && g_shield_own_ready.load(std::memory_order_acquire) ? KILN_OK : KILN_ERR_UNAVAILABLE;
}

KilnResult KILN_CALL api_set_shield(uint32_t entity, int32_t amount, uint32_t rgba) {
    if (entity == 0) return KILN_ERR_INVALID_ARGUMENT;
    return g_shields.set(entity, amount, rgba) ? KILN_OK : KILN_ERR_BUFFER_TOO_SMALL;
}

KilnResult KILN_CALL api_clear_shields() {
    g_shields.clear();
    return KILN_OK;
}

const KilnUiPlayerBarsApi kTable = {
    {sizeof(KilnUiPlayerBarsApi), KILN_UI_PLAYERBARS_VERSION},
    &api_prepare,
    &api_copy,
    &api_set_tick_spacing,
    &api_clear_tick_spacing,
    &api_get_tick_spacing,
    &api_focus_full_cue,
    &api_set_own_shield,
    &api_set_shield,
    &api_clear_shields,
};

}  // namespace pb_impl
}  // namespace

const KilnUiPlayerBarsApi* playerbars_table() { return &pb_impl::kTable; }

void playerbars_owner_retired(KilnOwner owner) { pb_impl::g_ticks.retire_owner(owner); }

void KILN_CALL playerbars_world_event(const KilnWorldEvent* event, void*) {
    if (!event) return;
    if (event->kind == KILN_WORLD_CLIENT && (event->event == KILN_WORLD_STOPPING || event->event == KILN_WORLD_STARTED)) {
        pb_impl::g_shields.clear();  // another world's entities (Kiln.Ui sends what the new one has)
        pb_impl::g_live.clear_world();
        pb_impl::g_cue.reset();
    }
}

void playerbars_reset_for_tests() {
    std::lock_guard lk(pb_impl::g_init_mu);
    pb_impl::g_gf->reset();
    pb_impl::g_ready.store(0, std::memory_order_release);
    pb_impl::g_cue_ready.store(false, std::memory_order_release);
    pb_impl::g_why.clear();
    pb_impl::g_sites = pb_impl::Sites{};
    pb_impl::g_l = pb::Layout{};
    pb_impl::g_cue_type = -1;
    pb_impl::g_orig_frame = nullptr;
    pb_impl::g_orig_bar = nullptr;
    pb_impl::g_orig_draw_widget = nullptr;
    pb_impl::g_orig_overhead_fill = nullptr;
    pb_impl::g_shield_own_ready.store(false, std::memory_order_release);
    pb_impl::g_shield_overhead_ready.store(false, std::memory_order_release);
    pb_impl::g_sl = pb::ShieldLayout{};
    pb_impl::g_ol = pb::OverheadLayout{};
    pb_impl::g_shields.clear();
    pb_impl::g_ticks.reset();
    pb_impl::g_live.reset();
    pb_impl::g_cue.reset();
    pb_impl::t_frame_depth = 0;
    pb_impl::t_bar_depth = 0;
    pb_impl::t_widget = 0;
    pb_impl::t_widget_fills = 0;
    pb_impl::t_metrics = pb::FrameMetrics{};
    pb_impl::t_staged.clear();
}

}  // namespace kiln::uivalues

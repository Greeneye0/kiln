// SPDX-License-Identifier: MIT
// kiln.ui.chrome's pure rules (window_skin.h), no ImGui and no game: the window frame's geometry (the design's paddings,
// the title row, the close button, the minimum width), the scale switch, the notices' timing (entering, holding, leaving,
// reduced motion), their stagger (set once, per place, kept when an earlier one leaves), places and HUD anchors on wide and
// narrow canvases, stacking (newest nearest the edge, the limit, the newest always shown), their sizes against the
// design's plate 10, and word wrap (words, long words, UTF-8, line breaks, the ellipsis).
#include <cmath>
#include <cstdio>
#include <cstring>
#include <string>
#include <string_view>
#include <vector>

#include "../window_skin.h"

static int g_fail = 0, g_checks = 0;
#define CHECK(cond)                                                     \
    do {                                                                \
        ++g_checks;                                                     \
        if (!(cond)) {                                                  \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
            ++g_fail;                                                   \
        }                                                               \
    } while (0)

static bool near(float a, float b, float eps = 1e-3f) { return std::fabs(a - b) <= eps; }

namespace skin = kui::skin;
namespace units = kui::skin::units;
namespace theme = kui::theme;

static void window_frame() {
    // plate 09: 830 units wide, padding 19 40 24, a 34-unit title row, the contents 15 under it
    const skin::Chrome c = skin::chrome(830, 120, true, true);
    CHECK(near(c.pad_x, 40));
    CHECK(near(c.title_bar + c.pad_y, 19 + 34 + 15));  // the contents start where the design's .wintitle does
    CHECK(near(c.pad_y + c.bottom_extra, 24));         // and the bottom padding is the design's
    CHECK(near(c.row_y, 19 + 17));
    CHECK(near(c.mark.x0, 40) && near(c.mark.w(), 26) && near(c.mark.h(), 26) && near((c.mark.y0 + c.mark.y1) * 0.5f, c.row_y));
    CHECK(near(c.caption_x, 40 + 26 + 11));
    CHECK(near(c.close.x1, 830 - 40) && near(c.close.w(), 34) && near(c.close.y0, 19) && near(c.close.h(), 34));
    // the title row is never cut: mark, caption, the gap and the close button fit between the paddings
    CHECK(near(c.min_width, 40 + 26 + 11 + 120 + 20 + 34 + 40));
    CHECK(c.mark.y1 <= c.title_bar + c.pad_y && c.close.y1 <= c.title_bar + c.pad_y);  // the row sits above the contents
    // no close button: no box, a narrower minimum
    const skin::Chrome nc = skin::chrome(830, 120, true, false);
    CHECK(nc.close.w() == 0 && nc.min_width < c.min_width);
    // no title row (a panel the player only looks at): no title bar, plain paddings
    const skin::Chrome plain = skin::chrome(400, 120, false, false);
    CHECK(plain.title_bar == 0 && plain.bottom_extra == 0 && near(plain.pad_y, 24) && plain.min_width == 0);
    // a caption of no width (or a nonsense one) still fits the row's fixed parts
    CHECK(near(skin::chrome(500, -5, true, true).min_width, 40 + 26 + 11 + 20 + 34 + 40));
}

static void caption_with_note() {
    // 0.2.0-dev.33.2: a muted note after the caption, the mark's gap between them, one width for the minimum
    CHECK(near(skin::caption_span(120, 0), 120));                // no note: the caption alone, as before
    CHECK(near(skin::caption_span(120, 60), 120 + 11 + 60));
    CHECK(near(skin::caption_span(0, 60), 60));                  // a note without a caption starts where the caption would
    CHECK(near(skin::caption_span(-5, NAN), 0) && near(skin::caption_span(120, NAN), 120) && near(skin::caption_span(NAN, 60), 60));
    CHECK(near(skin::chrome(830, skin::caption_span(120, 60), true, true).min_width, 40 + 26 + 11 + 120 + 11 + 60 + 20 + 34 + 40));
    CHECK(near(skin::chrome(830, skin::caption_span(120, 0), true, true).min_width, skin::chrome(830, 120, true, true).min_width));
}

static void scale_switch() {
    CHECK(near(skin::look_scale(true, 1.0f, 2.0f), 2.0f));    // 4K, 100 % DPI: the game's scale
    CHECK(near(skin::look_scale(false, 1.0f, 2.0f), 1.0f));   // the player keeps the DPI rule
    CHECK(near(skin::look_scale(true, 1.5f, 0.0f), 1.5f));    // the game's scale unknown: the DPI rule
    CHECK(near(skin::look_scale(true, 1.5f, NAN), 1.5f));
    CHECK(near(skin::look_scale(false, NAN, 2.0f), 1.0f));    // nonsense: 1
    CHECK(near(skin::look_scale(false, -1, 2.0f), 1.0f));
    // what is drawn in a game-look window: at the window's scale (0.2.0-dev.32.17). Match on: the window is at the game's
    // scale, so exactly the game's (bit for bit, also a hair off while the look is rebuilt); Match off at 1080p and Windows
    // 150 %: the window's 1.5, not the game's 1 (a panel the page sized as rect / Ui.Scale came out at two thirds of it)
    for (float unit : {0.6667f, 1.0f, 4.0f / 3.0f, 2.0f}) {
        CHECK(skin::unit_in_window(unit, skin::look_scale(true, 1.5f, unit)) == unit);
        CHECK(skin::unit_in_window(unit, unit * (1 + 5e-5f)) == unit);
        CHECK(skin::unit_in_window(unit, 0) == unit);       // not in a game-look window: the game's
        CHECK(skin::unit_in_window(unit, NAN) == unit);
        CHECK(skin::unit_in_window(unit, -1) == unit);
    }
    for (float dpi : {1.0f, 1.25f, 1.5f, 2.0f, 3.0f})
        for (float unit : {1.0f, 4.0f / 3.0f, 2.0f}) {
            const float window = skin::look_scale(false, dpi, unit);  // Match off: the DPI rule
            CHECK(skin::unit_in_window(unit, window) == (std::fabs(dpi - unit) <= unit * 1e-3f ? unit : dpi));
        }
    CHECK(skin::unit_in_window(1.0f, 1.5f) == 1.5f && skin::unit_in_window(2.0f, 1.5f) == 1.5f);
    CHECK(skin::unit_in_window(0, 1.5f) == 0);  // no game scale yet: kiln.ui.theme's own answer stays
    // the window's fade as it appears: the shell's open motion; reduced motion shows it at once
    const KilnUiTokens t = theme::defaults();
    CHECK(near(skin::appear_alpha(t, 0), 0) && near(skin::appear_alpha(t, 220), 1) && skin::appear_alpha(t, 60) > 0.3f);
    theme::Player p;
    p.reduced_motion = true;
    CHECK(near(skin::appear_alpha(theme::defaults(p), 0), 1));
}

static void timing() {
    const KilnUiTokens t = theme::defaults();
    // before it starts (staggered): nothing
    CHECK(skin::phase(t, -10, 4000).state == KILN_UI_TOAST_WAITING && skin::phase(t, -10, 4000).alpha == 0);
    CHECK(skin::phase(t, NAN, 4000).state == KILN_UI_TOAST_WAITING);
    // entering over 160 ms, rising 6 units into place
    skin::Phase p = skin::phase(t, 0, 4000);
    CHECK(p.state == KILN_UI_TOAST_ENTERING && near(p.alpha, 0) && near(p.shift, 6));
    p = skin::phase(t, 80, 4000);
    CHECK(p.state == KILN_UI_TOAST_ENTERING && p.alpha > 0.5f && p.alpha < 1 && p.shift > 0 && p.shift < 6);
    // shown until its hold ends (the caller's duration, from the start of its entrance: style.css notice-out at 4.8 s)
    p = skin::phase(t, 160, 4800);
    CHECK(p.state == KILN_UI_TOAST_SHOWN && p.alpha == 1 && p.shift == 0);
    CHECK(skin::phase(t, 4799, 4800).state == KILN_UI_TOAST_SHOWN);
    // leaving over 200 ms, drifting 7 units up
    p = skin::phase(t, 4900, 4800);
    CHECK(p.state == KILN_UI_TOAST_LEAVING && p.alpha < 1 && p.alpha > 0 && p.shift < 0 && p.shift > -7);
    CHECK(skin::phase(t, 5000, 4800).state == KILN_UI_TOAST_DONE);
    // a hold shorter than the entrance still enters whole
    CHECK(skin::phase(t, 100, 50).state == KILN_UI_TOAST_ENTERING);
    CHECK(skin::phase(t, 160, 50).state == KILN_UI_TOAST_LEAVING);
    // reduced motion: on and off at once, no travel
    theme::Player rm;
    rm.reduced_motion = true;
    const KilnUiTokens r = theme::defaults(rm);
    p = skin::phase(r, 0, 4000);
    CHECK(p.state == KILN_UI_TOAST_SHOWN && p.alpha == 1 && p.shift == 0);
    CHECK(skin::phase(r, 4000, 4000).state == KILN_UI_TOAST_DONE);
}

static KilnUiChromeToast toast(uint64_t id, uint32_t place, float age, float delay = -1) {
    KilnUiChromeToast e{};
    e.size = sizeof e;
    e.id = id;
    e.place = place;
    e.age_ms = age;
    e.hold_ms = 4000;
    e.delay_ms = delay;
    return e;
}

static void stagger() {
    // four arriving together enter one after another, 160 ms apart (plate 10's stack, the review demo's order)
    KilnUiChromeToast l[4] = {toast(1, KILN_UI_PLACE_STACK, 0), toast(2, KILN_UI_PLACE_STACK, 0), toast(3, KILN_UI_PLACE_STACK, 0),
                              toast(4, KILN_UI_PLACE_STACK, 0)};
    skin::stagger(l, 4, 160);
    CHECK(near(l[0].delay_ms, 0) && near(l[1].delay_ms, 160) && near(l[2].delay_ms, 320) && near(l[3].delay_ms, 480));
    // the delay is set once: later frames keep it as the ages grow
    for (auto& e : l) e.age_ms += 1000;
    skin::stagger(l, 4, 160);
    CHECK(near(l[3].delay_ms, 480));
    // the first one leaving does not move the next one's start
    skin::stagger(l + 1, 3, 160);
    CHECK(near(l[1].delay_ms, 160) && near(l[2].delay_ms, 320));
    // a notice arriving long after the last one enters at once; one arriving just after waits the rest of the gap
    KilnUiChromeToast m[3] = {toast(1, KILN_UI_PLACE_STACK, 5000, 0), toast(2, KILN_UI_PLACE_STACK, 100, -1),
                              toast(3, KILN_UI_PLACE_STACK, 40, -1)};
    skin::stagger(m, 3, 160);
    CHECK(near(m[1].delay_ms, 0));
    CHECK(near(m[2].delay_ms, 160 - (100 - 40)));
    // places stagger on their own: a server notice is not held back by the stack
    KilnUiChromeToast n[3] = {toast(1, KILN_UI_PLACE_STACK, 0), toast(2, KILN_UI_PLACE_TOP_CENTER, 0), toast(3, KILN_UI_PLACE_STACK, 0)};
    skin::stagger(n, 3, 160);
    CHECK(near(n[1].delay_ms, 0) && near(n[2].delay_ms, 160));
    // reduced motion (no entrance): together
    KilnUiChromeToast z[2] = {toast(1, KILN_UI_PLACE_STACK, 0), toast(2, KILN_UI_PLACE_STACK, 0)};
    skin::stagger(z, 2, 0);
    CHECK(z[0].delay_ms == 0 && z[1].delay_ms == 0);
    // nonsense ages do not make nonsense delays
    KilnUiChromeToast q[2] = {toast(1, KILN_UI_PLACE_STACK, NAN), toast(2, KILN_UI_PLACE_STACK, -50)};
    skin::stagger(q, 2, 160);
    CHECK(std::isfinite(q[0].delay_ms) && std::isfinite(q[1].delay_ms) && q[1].delay_ms >= 0);
}

static void places() {
    const float inset = 72;
    // 1920 x 1080: plate 10's stack at the left, its bottom 108 units up; the server notice under the compass
    skin::Place s = skin::place(KILN_UI_PLACE_STACK, 1920, 1080, inset);
    CHECK(near(s.x, 72) && near(s.y, 1080 - 108) && s.up && s.ax == 0 && near(s.limit, 300));
    skin::Place tc = skin::place(KILN_UI_PLACE_TOP_CENTER, 1920, 1080, inset);
    CHECK(near(tc.x, 960) && near(tc.y, 73) && !tc.up && near(tc.ax, 0.5f));
    // ultrawide (3440 x 1440: a 2580-unit canvas): the right places follow the canvas' right edge
    skin::Place tr = skin::place(KILN_UI_PLACE_TOP_RIGHT, 2580, 1080, inset);
    CHECK(near(tr.x, 2580 - 72) && near(tr.ax, 1));
    CHECK(near(skin::place(KILN_UI_PLACE_TOP_CENTER, 2580, 1080, inset).x, 1290));
    // the anchors a mod's notices name map to the design's places
    CHECK(skin::place_of_anchor(KILN_UI_ANCHOR_BOTTOM_RIGHT) == KILN_UI_PLACE_STACK);
    CHECK(skin::place_of_anchor(KILN_UI_ANCHOR_BOTTOM_LEFT) == KILN_UI_PLACE_STACK);
    CHECK(skin::place_of_anchor(KILN_UI_ANCHOR_TOP_CENTER) == KILN_UI_PLACE_TOP_CENTER);
    CHECK(skin::place_of_anchor(KILN_UI_ANCHOR_TOP_LEFT) == KILN_UI_PLACE_TOP_LEFT);
    CHECK(skin::place_of_anchor(KILN_UI_ANCHOR_TOP_RIGHT) == KILN_UI_PLACE_TOP_RIGHT);
    CHECK(skin::place_of_anchor(99) == KILN_UI_PLACE_STACK);
    // a HUD box at the place's anchor comes first
    skin::Box hud{72, 900, 300, 972};
    skin::clear_of(s, hud, 11);
    CHECK(near(s.y, 889));
    skin::Box top_hud{900, 73, 1020, 119};
    skin::clear_of(tc, top_hud, 11);
    CHECK(near(tc.y, 130));
    skin::Place untouched = skin::place(KILN_UI_PLACE_STACK, 1920, 1080, inset);
    skin::clear_of(untouched, skin::Box{}, 11);
    CHECK(near(untouched.y, 972));
    CHECK(skin::anchor_of_place(KILN_UI_PLACE_STACK) == KILN_UI_ANCHOR_BOTTOM_LEFT);
    CHECK(skin::anchor_of_place(KILN_UI_PLACE_TOP_CENTER) == KILN_UI_ANCHOR_TOP_CENTER);
    // HUD anchors: plate 10's line at (72, 234) under the status bars; the corners and the middle
    skin::Anchor a = skin::anchor(KILN_UI_ANCHOR_TOP_LEFT, 1920, 1080, inset);
    CHECK(near(a.x, 72) && near(a.y, 234) && a.ax == 0 && a.ay == 0);
    a = skin::anchor(KILN_UI_ANCHOR_BOTTOM_RIGHT, 1920, 1080, inset);
    CHECK(near(a.x, 1848) && near(a.y, 972) && a.ax == 1 && a.ay == 1);
    a = skin::anchor(KILN_UI_ANCHOR_CENTER, 1920, 1080, inset);
    CHECK(near(a.x, 960) && near(a.y, 540) && near(a.ax, 0.5f) && near(a.ay, 0.5f));
    a = skin::anchor(KILN_UI_ANCHOR_BOTTOM_CENTER, 1920, 1080, inset);
    CHECK(near(a.y, 880) && a.ay == 1);  // above the hotbar
    CHECK(near(skin::anchor(77, 1920, 1080, inset).y, 234));  // unknown: top left
    // every anchor stays on the canvas
    for (uint32_t k = 0; k < KILN_UI_ANCHOR_COUNT; ++k) {
        const skin::Anchor b = skin::anchor(k, 1920, 1080, inset);
        CHECK(b.x > 0 && b.x < 1920 && b.y > 0 && b.y < 1080);
    }
}

static void panels() {
    CHECK(sizeof(KilnUiChromeApi) == 80 && offsetof(KilnUiChromeApi, toasts_avoiding) == 64);
    CHECK(offsetof(KilnUiChromeApi, hud_layout) == 72);
    CHECK(sizeof(KilnUiChromeHudLayout) == 64 && offsetof(KilnUiChromeHudLayout, rect) == 24);
    // The game's measured top left, active player scale and viewport origin survive a default layout.
    const auto a = skin::anchor(KILN_UI_ANCHOR_TOP_LEFT, 1920, 1080, 72);
    const skin::Box original{80 + a.x * 1.5f, 60 + a.y * 1.5f, 80 + (a.x + 200) * 1.5f, 60 + (a.y + 40) * 1.5f};
    KilnUiChromeHudLayout l{};
    l.size = sizeof(l);
    CHECK(!skin::arrange(l, original, 1.5f, 3200, 1800));
    CHECK(l.rect.x == 188 && l.rect.y == 411 && l.rect.width == 300 && l.rect.height == 60);
    CHECK(l.applied_scale == 1.5f && l.base_scale == 1.5f);
    l.flags = KILN_UI_HUD_PLACED;
    l.anchor = KILN_UI_ANCHOR_BOTTOM_RIGHT;
    l.offset_x = -24, l.offset_y = -20, l.scale = 2;
    CHECK(skin::arrange(l, original, 1.5f, 3200, 1800));
    CHECK(l.applied_scale == 3 && l.base_scale == 1.5f && l.original.x == 188 && l.original.y == 411);
    CHECK(l.rect.x == 2564 && l.rect.y == 1650 && l.rect.width == 600 && l.rect.height == 120);
    l.anchor = KILN_UI_ANCHOR_CENTER;
    l.offset_x = l.offset_y = 0;
    CHECK(skin::arrange(l, original, 1.5f, 3200, 1800));
    CHECK(l.rect.x == 1300 && l.rect.y == 840);
    // Tiny view: fit uniformly below minimum. Bad layouts leave normal rendering intact.
    l.offset_y = 1e36f;
    CHECK(skin::arrange(l, original, 1.5f, 120, 80));
    CHECK(near(l.applied_scale, 0.6f) && near(l.rect.width, 120) && near(l.rect.height, 24) && near(l.rect.y, 56));
    l.offset_y = NAN;
    CHECK(!skin::arrange(l, original, 1.5f, 120, 80) && l.rect.x == 188 && l.applied_scale == 1.5f);
    l.offset_y = 0, l.scale = 0;
    CHECK(!skin::arrange(l, original, 1.5f, 120, 80) && l.rect.width == 300);
    // Obstacles and animated notice bounds are already in overlay pixels. Only a true overlap moves the notice.
    const skin::Box view{30, 60, 830, 360};
    const skin::Box toast{50, 150, 170, 180};
    auto clear = [&](std::vector<skin::Box> boxes, bool up = false) {
        return skin::avoid_panels(toast, boxes, view, 8, up);
    };
    CHECK(clear({{170, 80, 230, 250}, {20, 140, NAN, 260}}).y0 == 150);
    CHECK(clear({{165, 174, 184, 186}}).y0 == 194);  // a sliver at the far corner
    CHECK(clear({{35, 190, 155, 211}, {165, 174, 184, 186}}).y0 == 219);  // reverse obstacle order
    CHECK(clear({{165, 174, 184, 186}}, true).y1 == 166);
    const auto slide = clear({{30, 60, 200, 360}});
    CHECK(slide.x0 == 208 && slide.y0 == 150 && slide.w() == 120 && slide.h() == 30);
    const auto left = skin::avoid_panels({680, 160, 800, 190}, {{675, 60, 830, 360}}, view, 8, true);
    CHECK(left.x1 == 667 && left.y0 == 160);
    // A tall ordinary HUD group can put the stack's start beyond the edge of its viewport.
    // Clamp the original notice first so the sideways search stays on screen and keeps the viewport origin.
    const auto high = skin::avoid_panels({50, -40, 170, -10}, {{30, 60, 200, 360}}, view, 8, true);
    CHECK(high.x0 == 208 && high.y0 == 60 && high.w() == 120 && high.h() == 30);
    const auto low = skin::avoid_panels({50, 380, 170, 410}, {{30, 60, 200, 360}}, view, 8, false);
    CHECK(low.x0 == 208 && low.y0 == 330);
    const auto full = skin::avoid_panels({780, 380, 900, 410}, {{30, 60, 830, 360}}, view, 8, false);
    CHECK(full.x0 == 710 && full.y0 == 330);
    // Older notices start from their own stack position and move around the displaced newest one.
    std::vector<skin::Box> boxes{{30, 110, 180, 360}};
    boxes.push_back(skin::avoid_panels({50, 210, 170, 240}, boxes, view, 8, true));
    CHECK(boxes.back().x0 == 50 && boxes.back().y0 == 72);
    const auto older = skin::avoid_panels({50, 172, 170, 202}, boxes, view, 8, true);
    CHECK(older.x0 == 188 && older.y0 == 172);
    CHECK(clear({{30, 60, 830, 360}}).x0 == 50);  // nowhere fits, still reachable
    CHECK(clear({}).x0 == 50 && clear({}).y0 == 150);  // remove in the same frame
}

static void stacking() {
    // plate 10: four 106-unit toasts 11 apart, the newest (Error) at the bottom edge, the oldest (Information) on top
    skin::Place p = skin::place(KILN_UI_PLACE_STACK, 1920, 1080, 72);
    const float h[4] = {106, 106, 106, 106};
    float top[4];
    bool shown[4];
    CHECK(skin::stack(h, 4, p, 11, top, shown) == 4);
    CHECK(near(top[3], 972 - 106) && near(top[2], 972 - 2 * 106 - 11) && near(top[0], 972 - 4 * 106 - 3 * 11));
    CHECK(shown[0] && shown[1] && shown[2] && shown[3]);
    CHECK(top[0] < top[1] && top[1] < top[2]);
    // more than fit under the limit: the oldest wait out of sight, the newest stay
    const float tall[8] = {106, 106, 106, 106, 106, 106, 106, 106};
    float t8[8];
    bool s8[8];
    const size_t n = skin::stack(tall, 8, p, 11, t8, s8);
    CHECK(n == 5);  // 972 - 300 = 672 units hold five 117-unit steps
    CHECK(!s8[0] && !s8[1] && !s8[2] && s8[3] && s8[7]);
    for (size_t k = 0; k < 8; ++k)
        if (s8[k]) CHECK(t8[k] >= p.limit);
    // the newest shows even when it alone is taller than the room
    const float huge[2] = {50, 900};
    float th[2];
    bool sh[2];
    CHECK(skin::stack(huge, 2, p, 11, th, sh) == 1 && sh[1] && !sh[0]);
    // a top stack grows down, newest at the top edge
    skin::Place tc = skin::place(KILN_UI_PLACE_TOP_CENTER, 1920, 1080, 72);
    const float hh[2] = {92, 92};
    float tt[2];
    bool ss[2];
    CHECK(skin::stack(hh, 2, tc, 11, tt, ss) == 2);
    CHECK(near(tt[1], 73) && near(tt[0], 73 + 92 + 11));
    // none
    CHECK(skin::stack(hh, 0, tc, 11, tt, ss) == 0);
    // a HUD box in a place's column stops the stack before it: a MiddleLeft line (centred at 540) under the left stack, a
    // three-line TopLeft box reaching past the stack's usual limit; boxes beside the column or on the far side do nothing
    skin::Place left = skin::place(KILN_UI_PLACE_STACK, 1920, 1080, 72);
    skin::stop_at(left, 72, 72 + units::kToastWidth, skin::Box{72, 517, 300, 563}, 11);
    CHECK(near(left.limit, 574));
    float t3[8];
    bool s3[8];
    CHECK(skin::stack(tall, 8, left, 11, t3, s3) == 3);  // 972 - 574 = 398 units hold three 117-unit steps
    for (size_t k = 0; k < 8; ++k)
        if (s3[k]) CHECK(t3[k] >= 574);
    skin::Place left2 = skin::place(KILN_UI_PLACE_STACK, 1920, 1080, 72);
    skin::stop_at(left2, 72, 542, skin::Box{72, 234, 360, 337}, 11);
    CHECK(near(left2.limit, 348));
    skin::stop_at(left2, 72, 542, skin::Box{1500, 517, 1848, 563}, 11);  // a MiddleRight box: another column
    skin::stop_at(left2, 72, 542, skin::Box{72, 990, 300, 1036}, 11);    // below the stack's edge
    skin::stop_at(left2, 72, 542, skin::Box{}, 11);                      // none
    CHECK(near(left2.limit, 348) && near(left2.y, 972));
    // a stack growing down (the top right one) stops over a MiddleRight box below its edge
    skin::Place right = skin::place(KILN_UI_PLACE_TOP_RIGHT, 1920, 1080, 72);
    skin::stop_at(right, 1848 - 470, 1848, skin::Box{1600, 517, 1848, 563}, 11);
    CHECK(near(right.limit, 506));
}

static void sizes() {
    // plate 10's toasts: a caption, one title line and one body line make a 106-unit toast (measured 510..616 on the plate)
    CHECK(std::fabs(skin::toast_height(1, 1, 1) - 106) < 2);
    CHECK(skin::toast_height(2, 1, 1) > skin::toast_height(1, 1, 1));
    CHECK(skin::toast_height(1, 0, 1) < skin::toast_height(1, 1, 1));
    CHECK(near(skin::toast_height(0, 0, 1), skin::toast_height(1, 0, 1)));  // a title line always
    CHECK(skin::toast_height(1, 1, 1.4f) > skin::toast_height(1, 1, 1));     // the player's text scale grows the lines
    CHECK(near(skin::toast_height(1, 1, NAN), skin::toast_height(1, 1, 1)));
    // the text column: the tone edge, the padding, the icon and its gap; 470 wide
    CHECK(near(skin::toast_text_x(), 3 + 17 + 27 + 14));
    CHECK(near(skin::toast_text_x() + skin::toast_text_w() + 24 + 1, units::kToastWidth));
    // the server notice (plate 10: 73..165): the caption in the body's strut, a 23-unit title line, 16 units of padding
    CHECK(std::fabs(skin::notice_height(1, 1) - 92) < 2);
    CHECK(near(skin::notice_text_x(), 1 + 28 + 26 + 18));
    // the HUD line (plate 10's "Cinderwatch · 84 m", 234..279)
    CHECK(std::fabs(skin::hud_height(1, 1) - 46.5f) < 1);
    CHECK(skin::hud_height(2, 1) > skin::hud_height(1, 1) + 20);
    // its parts (plate 10: the box 72..350, the icon 94..117, "Cinderwatch" from 132, the dot, "84 m" bold to 333): margin 5,
    // icon, margin 5 + gap 10, text, gap 10 + margin 5, dot, margin 5 + gap 10, value
    skin::HudParts hp = skin::hud_parts(true, 118, 6, 46);
    CHECK(near(hp.icon_x, 5) && near(hp.text_x, 43) && hp.dot && near(hp.dot_x, 43 + 118 + 15) && near(hp.value_x, 43 + 118 + 15 + 6 + 15));
    CHECK(near(hp.width, hp.value_x + 46));
    CHECK(near(2 + 2 * units::kHudPadX + hp.width, 1 + 16 + 5 + 23 + 5 + 10 + 118 + 15 + 6 + 15 + 46 + 16 + 1));
    // a plain line (every older caller): just its text, as before
    hp = skin::hud_parts(false, 118, 6, 0);
    CHECK(near(hp.text_x, 0) && !hp.dot && near(hp.width, 118));
    // a value without text: no dot; an icon alone
    hp = skin::hud_parts(false, 0, 6, 46);
    CHECK(!hp.dot && near(hp.value_x, 0) && near(hp.width, 46));
    hp = skin::hud_parts(true, 0, 6, 0);
    CHECK(!hp.dot && near(hp.icon_x, 5) && near(hp.width, 33));
    CHECK(near(skin::hud_parts(false, 0, 6, 0).width, 0));
}

// a measure of 10 units per byte (a monospaced stand-in for the game's font)
static float mono(std::string_view s) { return 10.0f * static_cast<float>(s.size()); }

static std::vector<std::string> lines(std::string_view s, const std::vector<skin::Span>& sp) {
    std::vector<std::string> v;
    for (const auto& x : sp) v.push_back(std::string(s.substr(x.at, x.len)) + (x.ellipsis ? "..." : ""));
    return v;
}

static void wrap() {
    // fits: one line
    std::string_view s = "Altar pinned";
    auto w = skin::wrap(s, 200, mono);
    CHECK(w.size() == 1 && lines(s, w)[0] == "Altar pinned");
    // breaks at spaces, never inside a word that fits a line, and drops the spaces at the break
    s = "Cinderwatch is marked on your compass.";
    w = skin::wrap(s, 150, mono);
    auto l = lines(s, w);
    CHECK(l.size() == 3 && l[0] == "Cinderwatch is" && l[1] == "marked on your" && l[2] == "compass.");
    for (const auto& x : w) CHECK(mono(s.substr(x.at, x.len)) <= 150);
    // a word wider than the line breaks between characters
    s = "Supercalifragilistic";
    w = skin::wrap(s, 60, mono);
    l = lines(s, w);
    CHECK(l.size() == 4 && l[0] == "Superc" && l[3] == "ic");
    // UTF-8: never between a character's bytes (ö is two bytes, 20 units here)
    s = "ööööö";
    w = skin::wrap(s, 45, mono);
    l = lines(s, w);
    CHECK(l.size() == 3 && l[0] == "öö" && l[2] == "ö");
    // a line narrower than one character still takes one
    w = skin::wrap("abc", 1, mono);
    CHECK(w.size() == 3);
    // '\n' ends a line; an empty line stays; '\r' and trailing spaces go
    s = "One\n\nTwo  \r\nThree";
    l = lines(s, skin::wrap(s, 500, mono));
    CHECK(l.size() == 4 && l[0] == "One" && l[1].empty() && l[2] == "Two" && l[3] == "Three");
    // leading spaces of a wrapped line go
    s = "aaaa    bbbb";
    l = lines(s, skin::wrap(s, 60, mono));
    CHECK(l.size() == 2 && l[1] == "bbbb");
    // more lines than allowed: the last one shown is cut to fit the ellipsis and marked
    s = "one two three four five six seven eight";
    w = skin::wrap(s, 100, mono, 2, 30);
    l = lines(s, w);
    CHECK(w.size() == 2 && !w[0].ellipsis && w[1].ellipsis);
    CHECK(mono(s.substr(w[1].at, w[1].len)) + 30 <= 100);
    CHECK(l[1].size() >= 4 && l[1].substr(l[1].size() - 3) == "...");
    // within the limit: nothing cut
    w = skin::wrap("short", 100, mono, 2, 30);
    CHECK(w.size() == 1 && !w[0].ellipsis);
    // an empty text is one empty line; a nonsense width is one unit
    CHECK(skin::wrap("", 100, mono).size() == 1);
    CHECK(skin::wrap("ab", NAN, mono).size() == 2);
    // a mod's huge text (a stack trace in a toast) is measured only as far as the lines shown: wrapping stops once one
    // line more than allowed exists, every frame stays cheap; the cut is the same as for a short text
    std::string big;
    for (int k = 0; k < 20000; ++k) big += "word" + std::to_string(k % 10) + (k % 37 == 0 ? "\n" : " ");
    size_t calls = 0;
    auto counted = [&](std::string_view v) {
        ++calls;
        return mono(v);
    };
    w = skin::wrap(big, 300, counted, 4, 30);
    CHECK(w.size() == 4 && w[3].ellipsis);
    CHECK(calls < 400);
    std::string blob(100000, 'x');  // one word, no spaces
    calls = 0;
    w = skin::wrap(blob, 300, counted, 4, 30);
    CHECK(w.size() == 4 && w[3].ellipsis && w[0].len == 30);
    CHECK(calls < 1000);
    // without a limit every line is still there
    CHECK(skin::wrap(big, 300, mono).size() > 1000);
}

// A toast's lines: a title and a body; a long one-line toast (every published mod's: Hud.Toast has no title) goes on in
// the body's lines instead of being cut after the title's two
static void toast_lines() {
    auto big = [](std::string_view v) { return 20.0f * static_cast<float>(v.size()); };  // the bold title, wider
    // fits: a title and a body as given
    auto l = skin::toast_lines("Altar pinned", "Cinderwatch is marked.", 300, big, mono, 2, 4, 60, 30);
    CHECK(l.title.size() == 1 && l.body.size() == 1 && !l.body_in_title);
    // a long sentence with no body: two title lines, the rest in the body's lines, nothing cut, nothing lost
    const std::string_view s = "Placed through the game's own building input; this server can't confirm it (it has no More Flame Altars 0.5.0).";
    l = skin::toast_lines(s, "", 300, big, mono, 2, 4, 60, 30);
    CHECK(l.title.size() == 2 && !l.title[0].ellipsis && !l.title[1].ellipsis && l.body_in_title && !l.body.empty());
    std::string all;
    for (const auto& x : l.title) all += std::string(s.substr(x.at, x.len)) + " ";
    for (const auto& x : l.body) all += std::string(s.substr(x.at, x.len)) + " ";
    CHECK(all.find("0.5.0).") != std::string::npos && !l.body.back().ellipsis);
    CHECK(l.body.front().at >= l.title.back().at + l.title.back().len);  // the body starts after the title, in the title's text
    for (const auto& x : l.body) CHECK(mono(s.substr(x.at, x.len)) <= 300);
    // longer still: the body's last line is cut with the ellipsis
    std::string huge;
    for (int k = 0; k < 60; ++k) huge += "word ";
    l = skin::toast_lines(huge, "", 300, big, mono, 2, 4, 60, 30);
    CHECK(l.title.size() == 2 && l.body.size() == 4 && l.body.back().ellipsis);
    // with a body of its own, the title is cut as before
    l = skin::toast_lines(s, "Body.", 300, big, mono, 2, 4, 60, 30);
    CHECK(l.title.size() == 2 && l.title[1].ellipsis && !l.body_in_title && l.body.size() == 1);
    // empty: one title line, no body
    l = skin::toast_lines("", "", 300, big, mono, 2, 4, 60, 30);
    CHECK(l.title.size() == 1 && l.body.empty());
}

// The tone icons are the game's: Error is its cross ("missing"), not the empty box of an unmet requirement
static void tone_art() {
    CHECK(std::string(skin::kToneArt[KILN_UI_CHROME_TONE_INFO]) == "icons.genericIcons.infoCircle");
    CHECK(std::string(skin::kToneArt[KILN_UI_CHROME_TONE_OK]) == "icons.genericIcons.checkmark");
    CHECK(std::string(skin::kToneArt[KILN_UI_CHROME_TONE_WARN]) == "icons.genericIcons.warningTriangle");
    CHECK(std::string(skin::kToneArt[KILN_UI_CHROME_TONE_BAD]) == "icons.genericIcons.missing");
}

// (0.2.0-dev.32.11, notice-dup) a toast the player clicks away: a left click on it is seen (KILN_UI_TOAST_CLICKED), one
// beside it, an everyday toast, a frame without a press or a toast not on screen are not; its close mark sits where the
// ember diamond does, inside the box.
static void dismiss() {
    const skin::Box b{100, 600, 570, 700};
    const uint32_t on = KILN_UI_TOAST_DISMISS;
    CHECK(skin::toast_clicked(on, KILN_UI_TOAST_SHOWN, b, true, 300, 650));
    CHECK(skin::toast_clicked(on, KILN_UI_TOAST_ENTERING, b, true, 100, 600));
    CHECK(!skin::toast_clicked(on, KILN_UI_TOAST_SHOWN, b, true, 960, 540));   // the world's centre (mouse look): not on it
    CHECK(!skin::toast_clicked(on, KILN_UI_TOAST_SHOWN, b, true, 570, 650));   // the right edge is outside
    CHECK(!skin::toast_clicked(on, KILN_UI_TOAST_SHOWN, b, false, 300, 650));  // no press this frame
    CHECK(!skin::toast_clicked(0, KILN_UI_TOAST_SHOWN, b, true, 300, 650));    // an everyday toast keeps its timer only
    CHECK(!skin::toast_clicked(on, KILN_UI_TOAST_LEAVING, b, true, 300, 650)); // already going
    CHECK(!skin::toast_clicked(on, KILN_UI_TOAST_WAITING, b, true, 300, 650)); // not drawn yet
    CHECK(!skin::toast_clicked(on, KILN_UI_TOAST_SHOWN, b, true, NAN, 650));
    CHECK(KILN_UI_TOAST_CLICKED != KILN_UI_TOAST_DISMISS && (KILN_UI_TOAST_CLICKED & KILN_UI_TOAST_DISMISS) == 0);
    for (float s : {1.0f, 1.5f, 2.0f}) {
        const skin::Box m = skin::close_mark(b, s);
        CHECK(m.x0 > b.x0 && m.x1 <= b.x1 && m.y0 >= b.y0 && m.y1 < b.y1);
        CHECK(near(m.w(), skin::kCloseMark * s) && near(m.h(), skin::kCloseMark * s));
        CHECK(near((m.x0 + m.x1) * 0.5f, b.x1 - (units::kSparkRight + units::kSpark * 0.5f) * s));
    }
}

int main() {
    window_frame();
    caption_with_note();
    scale_switch();
    timing();
    stagger();
    places();
    stacking();
    panels();
    sizes();
    wrap();
    toast_lines();
    tone_art();
    dismiss();
    std::printf("window_skin_test: %d checks, %d failed\n", g_checks, g_fail);
    return g_fail ? 1 : 0;
}

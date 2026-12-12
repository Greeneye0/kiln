// SPDX-License-Identifier: MIT
// Pure unit tests for kiln.ui.playerbars rules without the game (src/services/ui_playerbars_core.h).
#include "ui_playerbars_core.h"

#include <cmath>
#include <cstdio>
#include <atomic>
#include <thread>
#include <vector>

namespace pb = kiln::ui::playerbars;

static int g_failed = 0;
#define CHECK(cond, msg)                                     \
    do {                                                     \
        if (!(cond)) {                                       \
            std::fprintf(stderr, "FAIL %s:%d %s\n", __FILE__, __LINE__, msg); \
            ++g_failed;                                      \
        }                                                    \
    } while (0)

static bool near(float a, float b) { return std::fabs(a - b) < 1e-3f; }

static pb::Layout good_layout() {
    pb::Layout l{};
    l.bundle = 0xc8;
    l.style[KILN_UI_PLAYERBAR_HEALTH] = 0xe1c8;
    l.style[KILN_UI_PLAYERBAR_MANA] = 0xe228;
    l.style[KILN_UI_PLAYERBAR_STAMINA] = 0xe1f8;
    l.style[KILN_UI_PLAYERBAR_FOCUS] = 0xe258;
    l.bar_tick = 0x54;
    l.bar_values = 0x18;
    l.sys_frame_arg = 0x10;
    l.sys_viewport = 0x40;
    l.sys_ppu = 0x50;
    return l;
}

static void layout_tests() {
    pb::Layout l = good_layout();
    CHECK(pb::layout_fits(l), "the 27234833 layout fits");
    pb::Layout dup = l;
    dup.style[KILN_UI_PLAYERBAR_FOCUS] = dup.style[KILN_UI_PLAYERBAR_HEALTH];
    CHECK(!pb::layout_fits(dup), "two bars with one style cannot be told apart");
    pb::Layout overlap = l;
    overlap.bar_tick = overlap.bar_values + 4;
    CHECK(!pb::layout_fits(overlap), "tick inside the value pair is refused");
    pb::Layout missing = l;
    missing.style[KILN_UI_PLAYERBAR_MANA] = -1;
    CHECK(!pb::layout_fits(missing), "a missing style is refused");
    pb::ShieldLayout shield{4, 0x34, 0x7c, 0x50, 0xd5, 0x28};
    CHECK(pb::shield_layout_fits(shield), "the measured shield layout fits");
    shield.style_rising += 4;
    CHECK(!pb::shield_layout_fits(shield), "a rising colour that crosses the end of the resource style is refused");
    shield.style_rising -= 4;
    shield.bar_rising = shield.bar_fill + 3;
    CHECK(!pb::shield_layout_fits(shield), "a rising flag inside the fill is refused");
    shield.bar_rising = 0xd5;
    shield.bar_falling = shield.bar_trail;
    CHECK(!pb::shield_layout_fits(shield), "a falling flag on the trail is refused");
    CHECK(!pb::overhead_layout_fits({0, 0x84, INT64_MAX}), "a trail colour offset out of range is refused");
    CHECK(pb::overhead_layout_fits({0, 0x84, 32}) && !pb::overhead_layout_fits({0, 0x84, 36}) &&
              !pb::overhead_layout_fits({0, 0x84, 48}), "only the fifth pair of the overhead colour block can be the trail");

    const uintptr_t bundle = 0x10000000;
    CHECK(pb::bar_of_style(l, bundle, bundle + 0xe1c8) == KILN_UI_PLAYERBAR_HEALTH, "health style");
    CHECK(pb::bar_of_style(l, bundle, bundle + 0xe228) == KILN_UI_PLAYERBAR_MANA, "mana style");
    CHECK(pb::bar_of_style(l, bundle, bundle + 0xe1f8) == KILN_UI_PLAYERBAR_STAMINA, "stamina style");
    CHECK(pb::bar_of_style(l, bundle, bundle + 0xe258) == KILN_UI_PLAYERBAR_FOCUS, "focus style");
    CHECK(pb::bar_of_style(l, bundle, bundle + 0xdacc) == -1, "another bar the widget draws (a mount's) is left alone");
    CHECK(pb::bar_of_style(l, 0, 0xe1c8) == -1, "no bundle: nothing is a player bar");
    CHECK(pb::bar_of_style(l, bundle, bundle - 8) == -1, "a style below the bundle is not one");
}

static void math_tests() {
    CHECK(near(pb::fraction_for(100.0f, 400), 0.25f), "100 units on a 400 bar: a tick every quarter");
    CHECK(pb::fraction_for(100.0f, 0) == 0.0f, "no max: no ticks");
    CHECK(pb::fraction_for(0.0f, 400) == 0.0f, "spacing 0: no ticks");
    CHECK(pb::fraction_for(NAN, 400) == 0.0f, "NaN: no ticks");
    CHECK(pb::fraction_for(0.1f, 100) == 0.0f && pb::fraction_for(1e-30f, 100) == 0.0f &&
              pb::fraction_for(1.0f, 1000000) == 0.0f,
          "more than KILN_UI_PLAYERBARS_MAX_TICKS ticks: none (the widget's float loop would stall)");
    CHECK(near(pb::fraction_for(100.0f / KILN_UI_PLAYERBARS_MAX_TICKS, 100), 1.0f / KILN_UI_PLAYERBARS_MAX_TICKS),
          "exactly KILN_UI_PLAYERBARS_MAX_TICKS ticks: drawn");
    CHECK(near(pb::spacing_for(0.25f, 400), 100.0f), "the game's fraction back to units");
    CHECK(pb::spacing_for(-1.0f, 400) == 0.0f && pb::spacing_for(INFINITY, 400) == 0.0f, "garbage fraction reads as none");
    CHECK(pb::valid_spacing(0.0f) && pb::valid_spacing(50.0f), "0 and 50 are valid spacings");
    CHECK(!pb::valid_spacing(-1.0f) && !pb::valid_spacing(NAN) && !pb::valid_spacing(INFINITY), "negative/NaN/inf refused");

    pb::FrameMetrics m{true, 20.0f, 10.0f, 1.5f};
    KilnUiPlayerBarSnapshot s{};
    s.canvas_x = 100.0f;
    s.canvas_y = 600.0f;
    s.canvas_w = 260.0f;
    s.canvas_h = 6.0f;
    pb::to_screen(m, &s);
    CHECK((s.flags & KILN_UI_PLAYERBAR_SNAP_SCREEN) && near(s.screen_x, 170.0f) && near(s.screen_y, 910.0f) &&
              near(s.screen_w, 390.0f) && near(s.screen_h, 9.0f),
          "canvas -> screen: viewport origin + canvas * pixels per unit");
    pb::to_screen(pb::FrameMetrics{}, &s);
    CHECK(!(s.flags & KILN_UI_PLAYERBAR_SNAP_SCREEN) && s.screen_x == 0.0f, "no metrics: no screen rectangle");
    CHECK(pb::metrics_ok(0, 0, 1920, 1080, 1.0f) && !pb::metrics_ok(0, 0, 0, 1080, 1.0f) &&
              !pb::metrics_ok(0, 0, 1920, 1080, 0.0f),
          "viewport/ppu sanity");
    const float bad[4] = {0, 0, -1, 5};
    const float good[4] = {1, 2, 3, 4};
    CHECK(!pb::rect_ok(bad) && pb::rect_ok(good), "negative width refused");
}

static void override_tests() {
    pb::TickOverrides t;
    float s = 0;
    CHECK(!t.get(KILN_UI_PLAYERBAR_FOCUS, &s), "no override at first");
    CHECK(t.set(1, KILN_UI_PLAYERBAR_FOCUS, 50.0f), "owner 1 sets focus 50");
    CHECK(t.get(KILN_UI_PLAYERBAR_FOCUS, &s) && s == 50.0f, "focus reads 50");
    CHECK(t.set(2, KILN_UI_PLAYERBAR_FOCUS, 25.0f) && t.get(KILN_UI_PLAYERBAR_FOCUS, &s) && s == 25.0f,
          "the most recent owner wins");
    CHECK(t.set(1, KILN_UI_PLAYERBAR_FOCUS, 10.0f) && t.get(KILN_UI_PLAYERBAR_FOCUS, &s) && s == 10.0f,
          "owner 1 setting again moves to the top");
    t.clear(1, KILN_UI_PLAYERBAR_FOCUS);
    CHECK(t.get(KILN_UI_PLAYERBAR_FOCUS, &s) && s == 25.0f, "clearing falls back to owner 2");
    CHECK(t.set(2, KILN_UI_PLAYERBAR_HEALTH, 0.0f) && t.get(KILN_UI_PLAYERBAR_HEALTH, &s) && s == 0.0f,
          "spacing 0 is an override (no ticks), not a clear");
    CHECK(t.count() == 2, "two bars overridden");
    t.retire_owner(2);
    CHECK(!t.get(KILN_UI_PLAYERBAR_FOCUS, &s) && !t.get(KILN_UI_PLAYERBAR_HEALTH, &s) && t.count() == 0,
          "an unloading owner's overrides go");
    CHECK(!t.set(1, KILN_UI_PLAYERBAR_COUNT, 1.0f) && !t.set(1, 0, -5.0f), "bad bar / bad spacing refused");

    // readers on the frame path while another thread sets
    std::atomic<bool> stop{false};
    std::thread w([&] {
        for (int i = 0; i < 2000; ++i) t.set(7, KILN_UI_PLAYERBAR_MANA, static_cast<float>(i % 7));
        stop = true;
    });
    bool sane = true;
    while (!stop) {
        float v = 0;
        if (t.get(KILN_UI_PLAYERBAR_MANA, &v) && !(v >= 0.0f && v < 7.0f)) sane = false;
    }
    w.join();
    CHECK(sane, "concurrent reads see whole values");
}

static void live_tests() {
    pb::Live live;
    pb::Staged st;
    KilnUiPlayerBarSnapshot rows[4]{};
    uint32_t n = 0;
    uint64_t frame = 0;
    live.copy(rows, 4, &n, &frame);
    CHECK(n == 4 && frame == 0 && rows[2].bar == 2 && rows[2].flags == 0 && rows[3].size == sizeof(KilnUiPlayerBarSnapshot),
          "before any frame: four empty rows indexed by bar");

    KilnUiPlayerBarSnapshot h{};
    h.bar = KILN_UI_PLAYERBAR_HEALTH;
    h.value = 80;
    h.max = 100;
    h.canvas_x = 10;
    st.put(h);
    KilnUiPlayerBarSnapshot f{};
    f.bar = KILN_UI_PLAYERBAR_FOCUS;
    f.value = 40;
    f.max = 100;
    st.put(f);
    live.commit(st);
    live.copy(rows, 4, &n, &frame);
    CHECK(frame == 1 && (rows[0].flags & KILN_UI_PLAYERBAR_SNAP_VISIBLE) && (rows[0].flags & KILN_UI_PLAYERBAR_SNAP_SEEN) &&
              rows[0].value == 80 && rows[0].frame == 1 && (rows[3].flags & KILN_UI_PLAYERBAR_SNAP_VISIBLE) &&
              !(rows[1].flags & KILN_UI_PLAYERBAR_SNAP_VISIBLE),
          "drawn bars are visible, the mana bar the HUD left out is not");

    st.clear();
    st.put(h);
    live.commit(st);
    live.copy(rows, 4, &n, &frame);
    CHECK(frame == 2 && !(rows[3].flags & KILN_UI_PLAYERBAR_SNAP_VISIBLE) && (rows[3].flags & KILN_UI_PLAYERBAR_SNAP_SEEN) &&
              rows[3].frame == 1 && rows[3].value == 40,
          "a bar not drawn this frame keeps its last rectangle, SEEN, and loses VISIBLE");
    live.copy(rows, 2, &n, nullptr);
    CHECK(n == 2, "capacity limits the rows");
    live.clear_world();
    live.copy(rows, 4, &n, &frame);
    CHECK(frame == 2 && rows[0].flags == 0 && rows[0].value == 0, "a world change forgets the bars, keeps the frame count");
    live.commit(st);
    live.copy(rows, 4, &n, &frame);
    CHECK(frame == 2 && !rows[0].flags, "last world's pending frame is discarded");
    live.begin(st);
    st.put(h);
    live.commit(st);
    live.copy(rows, 4, &n, &frame);
    CHECK(frame == 3 && (rows[0].flags & KILN_UI_PLAYERBAR_SNAP_VISIBLE), "new world's first frame is accepted");
}

static void shield_tests() {
    const auto first = pb::shield_segment(1, 1, 1000, 0);
    CHECK(first.ok && first.fill == 0.99f && first.end == 1, "a last point before the first measured layout remains visible");
    const auto tiny = pb::shield_segment(0.5f, 1, INT32_MAX, 400);
    CHECK(tiny.ok && tiny.fill == 0.5f && tiny.end == 0.505f, "a small remaining shield cannot round to zero");
    CHECK(!pb::shield_segment(1, 0, 1000, 200).ok && !pb::shield_segment(1, 1, 0, 200).ok &&
              !pb::shield_segment(NAN, 30, 1000, 200).ok, "no sliver on depletion or invalid bar values");
    const auto clamped = pb::shield_segment(-1, INT32_MAX, 1000, 1);
    CHECK(clamped.ok && !clamped.fill && clamped.end == 1, "the visible shield cannot escape the bar");
}

static void cue_tests() {
    pb::CueQueue q;
    CHECK(!q.pending() && !q.take(), "nothing queued");
    q.request();
    q.request();
    CHECK(q.pending() && q.take() && !q.take(), "two requests before a draw post once");
    q.request();
    for (uint32_t i = 0; i < KILN_UI_PLAYERBARS_CUE_FRAMES - 1; ++i) q.frame_end();
    CHECK(q.pending(), "still queued one frame before it expires");
    q.frame_end();
    CHECK(!q.pending() && !q.take(), "dropped after the frame budget without a HUD draw");
}

// The UI thread commits frames and takes cues while mod threads copy snapshots and queue cues (run under TSan too).
static void concurrency_tests() {
    pb::Live live;
    pb::CueQueue q;
    std::atomic<bool> done{false};
    std::atomic<int> posted{0};
    q.request();  // at least one cue is waiting for the first frame
    std::thread ui([&] {
        pb::Staged st;
        for (int i = 0; i < 3000; ++i) {
            st.clear();
            KilnUiPlayerBarSnapshot r{};
            r.bar = KILN_UI_PLAYERBAR_FOCUS;
            r.value = i;
            r.max = 3000;
            st.put(r);
            if (q.pending() && q.take()) posted.fetch_add(1);
            live.commit(st);
            q.frame_end();
        }
        done = true;
    });
    bool sane = true;
    uint64_t last = 0;
    while (!done) {
        q.request();
        KilnUiPlayerBarSnapshot rows[4]{};
        uint32_t n = 0;
        uint64_t frame = 0;
        live.copy(rows, 4, &n, &frame);
        if (frame < last || (frame > 0 && (rows[KILN_UI_PLAYERBAR_FOCUS].frame != frame ||
                                           rows[KILN_UI_PLAYERBAR_FOCUS].value != static_cast<int32_t>(frame) - 1)))
            sane = false;
        last = frame;
    }
    ui.join();
    CHECK(sane && posted.load() > 0, "concurrent copies see whole frames in order; cues queued from another thread post");
}

int main() {
    layout_tests();
    math_tests();
    override_tests();
    live_tests();
    shield_tests();
    cue_tests();
    concurrency_tests();
    if (g_failed) {
        std::fprintf(stderr, "ui_playerbars_test: %d failed\n", g_failed);
        return 1;
    }
    std::printf("ui_playerbars_test: passed\n");
    return 0;
}

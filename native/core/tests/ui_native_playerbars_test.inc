// SPDX-License-Identifier: MIT
// Integration tests for kiln.ui.playerbars (ui_native_playerbars.cpp) against fake game memory and kiln.hooks' raw path
// (the GameFunctionsCore path: native/services/ui/tests/game_functions_pilot_test.cpp).
// (included inside ui_values_test.cpp's anonymous namespace)
namespace pbtest {

constexpr uintptr_t kSymFrame = 0xb100;
constexpr uintptr_t kSymBar = 0xb110;
constexpr uintptr_t kSymPost = 0xb120;
constexpr int64_t kBundleOff = 0xc8;
constexpr int64_t kStyle[4] = {0x100, 0x180, 0x140, 0x1c0};  // health, mana, stamina, focus
constexpr int64_t kTick = 0x54;
constexpr int64_t kValues = 0x18;

alignas(16) uint8_t g_sys[0x120]{};
alignas(16) uint8_t g_app[0x200]{};
alignas(16) uint8_t g_bundle[0x400]{};
alignas(16) uint8_t g_bars[5][0xd8]{};  // the four player bars and a mount's bar (another style)
uint64_t g_app_ptr = 0;
float g_tick_seen[5]{};
int g_post_calls = 0;
uint64_t g_post_type = 0;
bool g_draw_mana = true;
bool g_throw_focus = false;  // the game's widget throws while it draws the focus bar
int g_frame_calls = 0;
float g_health_fill = 0, g_health_trail = 0;
uint32_t g_health_colour = 0;
uint8_t g_health_falling = 0, g_health_rising = 0;

using FrameFn = void (*)(void*, void*);
using BarFn = void* (*)(void*, void*, const void*);
BarFn g_bar_hook = nullptr;
bool g_stop_during_draw = false, g_nested_draw = false;

using WidgetFn = void* (*)(void*, void*, void*, void*);
using FillFn = void (*)(uint64_t, const void*, float, float, uint64_t);
WidgetFn g_widget_hook = nullptr;
FillFn g_fill_hook = nullptr;
alignas(16) uint8_t g_colours[48]{};
struct OverheadDraw {
    float fill, trail, strength;
    uint32_t colour;
    bool private_style;
};
OverheadDraw g_first{}, g_second{};
float g_widget_fill = 0;

void fake_fill(uint64_t, const void* colours, float fill, float trail, uint64_t flag) {
    auto& draw = flag ? g_second : g_first;
    const auto* bytes = static_cast<const uint8_t*>(colours);
    draw.fill = fill;
    draw.trail = trail;
    draw.private_style = colours != g_colours;
    std::memcpy(&draw.colour, bytes + 32, 4);
    std::memcpy(&draw.strength, bytes + 36, 4);
    CHECK(!std::memcmp(bytes, g_colours, 32) && !std::memcmp(bytes + 40, g_colours + 40, 8),
          "playerbars: overhead copy preserves the other five colours");
}

void* fake_widget(void* widget, void*, void*, void*) {
    const float size[] = {100, 6};
    uint64_t packed;
    std::memcpy(&packed, size, sizeof packed);
    g_fill_hook(packed, g_colours, g_widget_fill, 0.25f, 0);
    g_fill_hook(packed, g_colours, 0.6f, 0.125f, 1);
    return widget;
}

void set_bar(int i, int32_t value, int32_t max, float tick) {
    std::memset(g_bars[i], 0, sizeof g_bars[i]);
    std::memcpy(g_bars[i] + kValues, &value, 4);
    std::memcpy(g_bars[i] + kValues + 4, &max, 4);
    std::memcpy(g_bars[i] + kTick, &tick, 4);
}

// The game's ResourceBar: notes the tick fraction it draws with and lays the bar out at a fixed place per bar.
void* fake_bar(void* out, void* bar, const void* style) {
    const int i = static_cast<int>((static_cast<uint8_t*>(bar) - &g_bars[0][0]) / 0xd8);
    std::memcpy(&g_tick_seen[i], static_cast<uint8_t*>(bar) + kTick, 4);
    if (i == 0) {
        std::memcpy(&g_health_fill, g_bars[0] + 0x34, 4);
        std::memcpy(&g_health_trail, g_bars[0] + 0x7c, 4);
        std::memcpy(&g_health_colour, static_cast<const uint8_t*>(style) + 0x28, 4);
        g_health_falling = g_bars[0][0x50];
        g_health_rising = g_bars[0][0xd5];
        if (g_nested_draw) {
            g_nested_draw = false;
            uint8_t outer[48];
            std::memcpy(outer, style, sizeof outer);
            playerbars_table()->set_own_shield(20, 0x123456ff);
            float inner[4]{};
            g_bar_hook(inner, bar, g_bundle + kStyle[0]);
            CHECK(g_health_colour == 0xff563412 && !std::memcmp(outer, style, sizeof outer),
                  "playerbars: a nested draw keeps the outer style intact");
        }
        if (g_stop_during_draw) {
            g_stop_during_draw = false;
            KilnWorldEvent ev{};
            ev.kind = KILN_WORLD_CLIENT;
            ev.event = KILN_WORLD_STOPPING;
            playerbars_world_event(&ev, nullptr);
        }
    }
    if (g_throw_focus && i == 3) throw 7;
    const float rect[4] = {100.0f, 600.0f + 10.0f * i, 260.0f, 6.0f};
    std::memcpy(out, rect, sizeof rect);
    return out;
}

// The game's UI frame: the HUD draws health, mana (unless hidden), stamina, a mount's bar and the focus bar.
void fake_frame(void*, void*) {
    ++g_frame_calls;
    const int order[5] = {0, 1, 2, 4, 3};
    for (int i : order) {
        if (i == 1 && !g_draw_mana) continue;
        float rect[4]{};
        const int style_index = i == 4 ? -1 : i;
        const uintptr_t style = style_index < 0 ? reinterpret_cast<uintptr_t>(g_bundle) + 0x300
                                                : reinterpret_cast<uintptr_t>(g_bundle) + kStyle[style_index];
        g_bar_hook(rect, g_bars[i], reinterpret_cast<const void*>(style));
    }
}

void install_sigdb() {
    fake::rows.insert("ui.player_bars");
    fake::symbols["ui/GameUiFrame"] = kSymFrame;
    fake::symbols["ui/ResourceBar"] = kSymBar;
    fake::symbols["ui/HudEventPost"] = kSymPost;
    fake::symbols["ui/UiApp"] = reinterpret_cast<uintptr_t>(&g_app_ptr);
    fake::constants["ui/pb.bundle"] = kBundleOff;
    fake::constants["ui/pb.style_health"] = kStyle[0];
    fake::constants["ui/pb.style_mana"] = kStyle[1];
    fake::constants["ui/pb.style_stamina"] = kStyle[2];
    fake::constants["ui/pb.style_focus"] = kStyle[3];
    fake::constants["ui/pb.bar_tick"] = kTick;
    fake::constants["ui/pb.bar_values"] = kValues;
    fake::constants["ui/hud.special_full"] = 0xf;
    fake::constants["ui/sys.frame_arg"] = 0x10;
    fake::constants["ui/sys.viewport"] = 0x40;
    fake::constants["ui/sys.px_per_unit"] = 0x50;
    std::memset(g_sys, 0, sizeof g_sys);
    const float vp[4] = {20.0f, 10.0f, 1920.0f, 1080.0f};
    std::memcpy(g_sys + 0x40, vp, sizeof vp);
    const float ppu = 1.5f;
    std::memcpy(g_sys + 0x50, &ppu, 4);
    g_app_ptr = reinterpret_cast<uintptr_t>(g_app);
    const uintptr_t bundle = reinterpret_cast<uintptr_t>(g_bundle);
    std::memcpy(g_app + kBundleOff, &bundle, 8);
    env().call_game = [](uintptr_t fn, uintptr_t a, uintptr_t b, uint64_t* rax) {
        if (fn != kSymPost || b != 0) return false;
        ++g_post_calls;
        g_post_type = a;
        *rax = 0;
        return true;
    };
}

std::set<std::string> g_features;

// Points the raw hooks kiln.ui.playerbars installed at the fake game functions; returns the GameUiFrame hook.
FrameFn wire() {
    FrameFn hk_frame = nullptr;
    for (const auto& r : fake::raws) {
        if (r.target == kSymFrame) {
            *r.original = reinterpret_cast<void*>(&fake_frame);
            hk_frame = reinterpret_cast<FrameFn>(r.fn);
        }
        if (r.target == kSymBar) {
            *r.original = reinterpret_cast<void*>(&fake_bar);
            g_bar_hook = reinterpret_cast<BarFn>(r.fn);
        }
        if (r.target == 0xb130) {
            *r.original = reinterpret_cast<void*>(&fake_widget);
            g_widget_hook = reinterpret_cast<WidgetFn>(r.fn);
        }
        if (r.target == 0xb140) {
            *r.original = reinterpret_cast<void*>(&fake_fill);
            g_fill_hook = reinterpret_cast<FillFn>(r.fn);
        }
    }
    return hk_frame;
}

void native_playerbars_tests() {
    const auto* T = playerbars_table();
    CHECK(T && T->header.size == sizeof(KilnUiPlayerBarsApi) && T->header.version == KILN_UI_PLAYERBARS_VERSION,
          "playerbars table header valid");

    // 1. The feature closed: unavailable, with the reason.
    fake::reset();
    playerbars_reset_for_tests();
    install_sigdb();
    g_features = {};
    env().feature_open = [](const char* n) { return n && g_features.count(n) != 0; };
    {
        KilnUiPlayerBarsStatus st{};
        st.size = sizeof st;
        CHECK(T->prepare(&st) == KILN_ERR_UNAVAILABLE && st.ready == 0 && std::strstr(st.reason, "ui.player_bars"),
              "playerbars: unavailable while ui.player_bars is closed, and says so");
        CHECK(T->set_tick_spacing(0, KILN_UI_PLAYERBAR_FOCUS, 50.0f) == KILN_ERR_UNAVAILABLE,
              "playerbars: no tick spacing while unavailable");
    }

    // 2. Ready: hooks, argument checks.
    fake::reset();
    playerbars_reset_for_tests();
    install_sigdb();
    g_features = {"ui.player_bars", "ui.focus_full_cue"};
    env().feature_open = [](const char* n) { return n && g_features.count(n) != 0; };
    const KilnOwner o1 = fake::owner("focus_gain");
    const KilnOwner o2 = fake::owner("other_hud");
    {
        KilnUiPlayerBarsStatus st{};
        st.size = sizeof st;
        CHECK(T->prepare(&st) == KILN_OK && st.ready == 1 && st.cue_ready == 1, "playerbars: prepare installs and is ready");
        CHECK(T->set_tick_spacing(o1, 9, 1.0f) == KILN_ERR_INVALID_ARGUMENT &&
                  T->set_tick_spacing(o1, 0, -1.0f) == KILN_ERR_INVALID_ARGUMENT &&
                  T->set_tick_spacing(o1, 0, NAN) == KILN_ERR_INVALID_ARGUMENT,
              "playerbars: bad bar / spacing refused");
        CHECK(T->copy(nullptr, 1, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT, "playerbars: copy needs out_count");
    }
    FrameFn hk_frame = wire();
    CHECK(hk_frame && g_bar_hook, "playerbars: GameUiFrame and ResourceBar hooked");
    if (!hk_frame || !g_bar_hook) return;

    // 3. A frame: four anchors, the mount's bar ignored, the game's mana ticks reported in units.
    set_bar(0, 300, 400, 0.0f);
    set_bar(1, 120, 200, 0.125f);  // the game's mana ticks: 25 mana (the selected spell's cost)
    set_bar(2, 90, 100, 0.0f);
    set_bar(3, 40, 100, 0.0f);
    set_bar(4, 5, 10, 0.5f);
    void* sys10 = g_sys + 0x10;
    hk_frame(sys10, nullptr);
    KilnUiPlayerBarSnapshot rows[4]{};
    uint32_t n = 0;
    uint64_t frame = 0;
    CHECK(T->copy(rows, 4, &n, &frame) == KILN_OK && n == 4 && frame == 1, "playerbars: one committed frame");
    bool all_visible = true;
    for (uint32_t i = 0; i < 4; ++i) all_visible = all_visible && (rows[i].flags & KILN_UI_PLAYERBAR_SNAP_VISIBLE);
    CHECK(all_visible, "playerbars: all four bars visible");
    CHECK(rows[KILN_UI_PLAYERBAR_STAMINA].value == 90 && rows[KILN_UI_PLAYERBAR_STAMINA].max == 100 &&
              std::fabs(rows[KILN_UI_PLAYERBAR_STAMINA].canvas_y - 620.0f) < 1e-3f &&
              std::fabs(rows[KILN_UI_PLAYERBAR_STAMINA].screen_x - (20.0f + 100.0f * 1.5f)) < 1e-3f &&
              std::fabs(rows[KILN_UI_PLAYERBAR_STAMINA].screen_w - 390.0f) < 1e-3f &&
              (rows[KILN_UI_PLAYERBAR_STAMINA].flags & KILN_UI_PLAYERBAR_SNAP_SCREEN),
          "playerbars: stamina's canvas and screen rectangle, value and max");
    CHECK(std::fabs(rows[KILN_UI_PLAYERBAR_MANA].game_tick_spacing - 25.0f) < 1e-3f &&
              std::fabs(rows[KILN_UI_PLAYERBAR_MANA].tick_spacing - 25.0f) < 1e-3f &&
              rows[KILN_UI_PLAYERBAR_FOCUS].tick_spacing == 0.0f,
          "playerbars: the game's mana ticks in units; focus has none");

    // 4. Tick spacing: written only while the game draws the bar, the game's fraction back afterwards.
    const size_t writes_before = fake::writes;
    CHECK(T->set_tick_spacing(o1, KILN_UI_PLAYERBAR_FOCUS, 50.0f) == KILN_OK, "o1: focus ticks every 50");
    CHECK(T->set_tick_spacing(o2, KILN_UI_PLAYERBAR_MANA, 0.0f) == KILN_OK, "o2: mana without ticks");
    hk_frame(sys10, nullptr);
    float focus_after = -1.0f, mana_after = -1.0f, mount_after = -1.0f;
    std::memcpy(&focus_after, g_bars[3] + kTick, 4);
    std::memcpy(&mana_after, g_bars[1] + kTick, 4);
    std::memcpy(&mount_after, g_bars[4] + kTick, 4);
    CHECK(std::fabs(g_tick_seen[3] - 0.5f) < 1e-6f && g_tick_seen[1] == 0.0f && std::fabs(g_tick_seen[4] - 0.5f) < 1e-6f,
          "playerbars: the widget drew focus at 50/100, mana with none, the mount's bar untouched");
    CHECK(focus_after == 0.0f && std::fabs(mana_after - 0.125f) < 1e-6f && std::fabs(mount_after - 0.5f) < 1e-6f,
          "playerbars: the game's fractions are back after each draw");
    CHECK(fake::writes - writes_before == 4, "playerbars: exactly one write and one restore per overridden bar");
    T->copy(rows, 4, &n, &frame);
    CHECK((rows[KILN_UI_PLAYERBAR_FOCUS].flags & KILN_UI_PLAYERBAR_SNAP_TICKS_SET) &&
              rows[KILN_UI_PLAYERBAR_FOCUS].tick_spacing == 50.0f && rows[KILN_UI_PLAYERBAR_MANA].tick_spacing == 0.0f &&
              std::fabs(rows[KILN_UI_PLAYERBAR_MANA].game_tick_spacing - 25.0f) < 1e-3f,
          "playerbars: snapshots report the drawn and the game's spacing");
    float s = -1;
    uint32_t set = 0;
    CHECK(T->get_tick_spacing(KILN_UI_PLAYERBAR_FOCUS, &s, &set) == KILN_OK && set == 1 && s == 50.0f,
          "playerbars: get_tick_spacing reads the override");
    fake::revoke(o1);
    CHECK(T->get_tick_spacing(KILN_UI_PLAYERBAR_FOCUS, &s, &set) == KILN_OK && set == 0,
          "playerbars: an unloaded owner's spacing goes");
    CHECK(T->set_tick_spacing(o1, KILN_UI_PLAYERBAR_FOCUS, 5.0f) == KILN_ERR_REVOKED, "playerbars: revoked owner refused");

    // 5. A bar the HUD leaves out is not visible and keeps its last rectangle.
    g_draw_mana = false;
    hk_frame(sys10, nullptr);
    T->copy(rows, 4, &n, &frame);
    CHECK(!(rows[KILN_UI_PLAYERBAR_MANA].flags & KILN_UI_PLAYERBAR_SNAP_VISIBLE) &&
              (rows[KILN_UI_PLAYERBAR_MANA].flags & KILN_UI_PLAYERBAR_SNAP_SEEN) && rows[KILN_UI_PLAYERBAR_MANA].frame == frame - 1 &&
              (rows[KILN_UI_PLAYERBAR_HEALTH].flags & KILN_UI_PLAYERBAR_SNAP_VISIBLE),
          "playerbars: hidden mana bar: not visible, last rectangle kept");
    g_draw_mana = true;

    // 6. The HUD cue: posted once, on the UI thread, while the HUD draws.
    g_post_calls = 0;
    CHECK(T->focus_full_cue(o2) == KILN_OK, "playerbars: focus_full_cue queued");
    CHECK(g_post_calls == 0, "playerbars: nothing posted off the UI frame");
    hk_frame(sys10, nullptr);
    hk_frame(sys10, nullptr);
    CHECK(g_post_calls == 1 && g_post_type == 0xf, "playerbars: the cue is the game's focus-full HUD event, posted once");

    // 7. A client world change forgets the bars.
    KilnWorldEvent ev{};
    ev.kind = KILN_WORLD_CLIENT;
    ev.event = KILN_WORLD_STOPPING;
    playerbars_world_event(&ev, nullptr);
    T->copy(rows, 4, &n, &frame);
    CHECK(rows[0].flags == 0 && rows[3].flags == 0, "playerbars: world stop clears the anchors");

    // 8. No cue feature: focus_full_cue unavailable, the anchors still work.
    fake::reset();
    playerbars_reset_for_tests();
    install_sigdb();
    g_features = {"ui.player_bars"};
    env().feature_open = [](const char* n) { return n && g_features.count(n) != 0; };
    {
        KilnUiPlayerBarsStatus st{};
        st.size = sizeof st;
        CHECK(T->prepare(&st) == KILN_OK && st.cue_ready == 0 && T->focus_full_cue(0) == KILN_ERR_UNAVAILABLE,
              "playerbars: without ui.focus_full_cue the cue is unavailable, the bars are not");
    }

    // 9. A spacing finer than KILN_UI_PLAYERBARS_MAX_TICKS ticks per bar draws none (the widget's float loop would
    //    stall on a tiny step and hang the UI thread); 1/512 of the max still draws.
    hk_frame = wire();
    CHECK(hk_frame && g_bar_hook, "playerbars 9: hooks wired");
    if (!hk_frame || !g_bar_hook) return;
    const KilnOwner o3 = fake::owner("fine_ticks");
    set_bar(0, 300, 400, 0.0f);
    set_bar(1, 120, 200, 0.125f);
    set_bar(2, 90, 100, 0.0f);
    set_bar(3, 40, 100, 0.0f);
    set_bar(4, 5, 10, 0.5f);
    CHECK(T->set_tick_spacing(o3, KILN_UI_PLAYERBAR_FOCUS, 0.1f) == KILN_OK, "o3: focus every 0.1 (1000 ticks)");
    hk_frame(sys10, nullptr);
    T->copy(rows, 4, &n, &frame);
    CHECK(g_tick_seen[3] == 0.0f && rows[KILN_UI_PLAYERBAR_FOCUS].tick_spacing == 0.0f &&
              (rows[KILN_UI_PLAYERBAR_FOCUS].flags & KILN_UI_PLAYERBAR_SNAP_TICKS_SET),
          "playerbars: more than 512 ticks: none drawn, reported as 0 with the mod's override set");
    CHECK(T->set_tick_spacing(o3, KILN_UI_PLAYERBAR_FOCUS, 100.0f / KILN_UI_PLAYERBARS_MAX_TICKS) == KILN_OK,
          "o3: focus at exactly 512 ticks");
    hk_frame(sys10, nullptr);
    CHECK(g_tick_seen[3] > 0.0f, "playerbars: 512 ticks are drawn");

    // 10. The game's widget throws mid-draw: the fraction is the game's again, the frame is not published, and the
    //     next frame works (the depth counters are balanced).
    CHECK(T->set_tick_spacing(o3, KILN_UI_PLAYERBAR_FOCUS, 50.0f) == KILN_OK, "o3: focus every 50");
    T->copy(rows, 4, &n, &frame);
    const uint64_t frame_before_throw = frame;
    g_throw_focus = true;
    bool threw = false;
    try {
        hk_frame(sys10, nullptr);
    } catch (int) {
        threw = true;
    }
    g_throw_focus = false;
    float focus_tick = -1.0f;
    std::memcpy(&focus_tick, g_bars[3] + kTick, 4);
    T->copy(rows, 4, &n, &frame);
    CHECK(threw && std::fabs(g_tick_seen[3] - 0.5f) < 1e-6f && focus_tick == 0.0f && frame == frame_before_throw,
          "playerbars: a throwing draw gets the game's fraction back and publishes nothing");
    hk_frame(sys10, nullptr);
    T->copy(rows, 4, &n, &frame);
    CHECK(frame == frame_before_throw + 1 && (rows[KILN_UI_PLAYERBAR_FOCUS].flags & KILN_UI_PLAYERBAR_SNAP_VISIBLE) &&
              rows[KILN_UI_PLAYERBAR_FOCUS].tick_spacing == 50.0f,
          "playerbars: the frame after the throw is published");

    // 11. One raw hook goes in and the next fails: the service is unavailable, and the hook that went in keeps calling
    //     the game's function (a null continuation would swallow the game's UI frame).
    fake::reset();
    playerbars_reset_for_tests();
    install_sigdb();
    g_features = {"ui.player_bars"};
    env().feature_open = [](const char* n) { return n && g_features.count(n) != 0; };
    const auto saved_hook_raw = env().hook_raw;
    env().hook_raw = [](uintptr_t t, const char* label, int32_t priority, void* fn, void** original) -> KilnResult {
        if (t != kSymFrame) return KILN_ERR_INTERNAL;
        fake::raws.push_back({t, label, fn, original, priority});
        *original = reinterpret_cast<void*>(&fake_frame);
        return KILN_OK;
    };
    {
        KilnUiPlayerBarsStatus st{};
        st.size = sizeof st;
        CHECK(T->prepare(&st) == KILN_ERR_UNAVAILABLE && st.ready == 0, "playerbars: a failed install is unavailable");
    }
    env().hook_raw = saved_hook_raw;
    FrameFn half = nullptr;
    for (const auto& r : fake::raws)
        if (r.target == kSymFrame) half = reinterpret_cast<FrameFn>(r.fn);
    g_bar_hook = &fake_bar;  // the widget itself (its hook never went in)
    g_frame_calls = 0;
    if (half) half(sys10, nullptr);
    CHECK(half && g_frame_calls == 1, "playerbars: the installed GameUiFrame hook still calls the game's frame");
    playerbars_reset_for_tests();

    // 12. A mod can unload while its first tick override is still installing the hooks.
    fake::reset();
    install_sigdb();
    static const KilnOwner late = fake::owner("unload_during_prepare");
    env().feature_open = [](const char* name) {
        if (std::strcmp(name, "ui.player_bars") != 0) return false;
        fake::revoke(late);
        return true;
    };
    CHECK(T->set_tick_spacing(late, 0, 10) == KILN_ERR_REVOKED && T->get_tick_spacing(0, &s, &set) == KILN_OK && !set,
          "playerbars: a tick override cannot outlive an owner retired during prepare");

    // 13. Match the shield fields even on a client without a verified layout.
    fake::reset();
    playerbars_reset_for_tests();
    install_sigdb();
    g_features = {"ui.player_bars", "ui.shield_bars", "ui.shield_overhead"};
    env().feature_open = [](const char* name) { return name && g_features.count(name) != 0; };
    fake::constants["ui/pb.bar_scale"] = 4;
    fake::constants["ui/pb.bar_fill"] = 0x34;
    fake::constants["ui/pb.bar_trail"] = 0x7c;
    fake::constants["ui/pb.bar_falling"] = 0x50;
    fake::constants["ui/pb.bar_rising"] = 0xd5;
    fake::constants["ui/pb.style_rising"] = 0x28;
    fake::symbols["ui/DrawCachedHealthWidget"] = 0xb130;
    fake::symbols["ui/OverheadBarFill"] = 0xb140;
    fake::constants["ui/eb.w_entity"] = 0;
    fake::constants["ui/eb.w_max_health"] = 0x84;
    fake::constants["ui/ohb.trail_colour"] = 0x20;
    fake::layout_supported = false;
    KilnUiPlayerBarsStatus st{};
    st.size = sizeof st;
    CHECK(T->prepare(&st) == KILN_OK && st.shields == 0 && fake::raws.size() == 2,
          "playerbars: matching symbols alone never enable shield writes or overhead hooks");
    playerbars_reset_for_tests();
    fake::raws.clear();
    fake::layout_supported = true;
    CHECK(T->prepare(&st) == KILN_OK && st.shields == (KILN_UI_PLAYERBARS_SHIELD_OWN | KILN_UI_PLAYERBARS_SHIELD_OVERHEAD),
          "playerbars: both shield paths are available on the measured build");

    // 14. A full bar makes room for the shield. A failed write must leave the original trail intact during the draw.
    hk_frame = wire();
    if (!hk_frame || !g_bar_hook) return;
    set_bar(0, 400, 400, 0);
    const float scale = 1, trail = 0.875f;
    std::memcpy(g_bars[0] + 4, &scale, 4);
    std::memcpy(g_bars[0] + 0x34, &scale, 4);
    std::memcpy(g_bars[0] + 0x7c, &trail, 4);
    g_bars[0][0x50] = 1;
    uint8_t original[sizeof g_bars[0]]{};
    std::memcpy(original, g_bars[0], sizeof original);
    CHECK(T->set_own_shield(100, 0xaaddffff) == KILN_OK, "playerbars: shield accepted");
    hk_frame(sys10, nullptr);
    T->copy(rows, 4, &n, &frame);
    CHECK(g_health_fill == 0.75f && g_health_trail == 1 && g_health_colour == 0xffffddaa &&
              !g_health_falling && g_health_rising && rows[0].shield == 100 && (rows[0].flags & KILN_UI_PLAYERBAR_SNAP_SHIELD),
          "playerbars: shield covers the last quarter of a full bar");
    CHECK(!std::memcmp(original, g_bars[0], sizeof original) && !g_bundle[kStyle[0] + 0x28],
          "playerbars: shield restores the health bar and style after the draw");
    const auto write = env().write;
    env().write = [](uintptr_t dst, const void* src, size_t size) {
        if (dst == reinterpret_cast<uintptr_t>(g_bundle + kStyle[0] + 0x28)) return false;
        std::memcpy(reinterpret_cast<void*>(dst), src, size);
        return true;
    };
    hk_frame(sys10, nullptr);
    T->copy(rows, 4, &n, &frame);
    CHECK(g_health_fill == 0.75f && g_health_trail == 1 && g_health_colour == 0xffffddaa && rows[0].shield == 100,
          "playerbars: a read-only UI bundle supports the full-bar shield");
    env().write = [](uintptr_t dst, const void* src, size_t size) {
        if (dst == reinterpret_cast<uintptr_t>(g_bars[0] + 0x34)) return false;
        std::memcpy(reinterpret_cast<void*>(dst), src, size);
        return true;
    };
    hk_frame(sys10, nullptr);
    env().write = write;
    T->copy(rows, 4, &n, &frame);
    CHECK(g_health_fill == 1 && g_health_trail == trail && g_health_falling && !g_health_rising &&
              !g_health_colour && !rows[0].shield && !(rows[0].flags & KILN_UI_PLAYERBAR_SNAP_SHIELD),
          "playerbars: a failed fill write rolls back before the widget draws");

    // 15. A final point remains visible at full and partial health. The reported pool stays exact.
    for (const int hp : {1000, 500}) {
        set_bar(0, hp, 1000, 0);
        const float fill = hp / 1000.0f;
        std::memcpy(g_bars[0] + 4, &scale, 4);
        std::memcpy(g_bars[0] + 0x34, &fill, 4);
        T->set_own_shield(1, 0xf4eedcff);
        hk_frame(sys10, nullptr);
        T->copy(rows, 4, &n, &frame);
        CHECK(rows[0].shield == 1 && g_health_colour == 0xffdceef4 &&
                  std::fabs((g_health_trail - g_health_fill) * rows[0].screen_w - 2.0f) < 0.001f &&
                  (hp == 1000 ? g_health_trail == 1 : g_health_fill == 0.5f),
              "playerbars: the last point spans two HUD pixels at %d HP", hp);
    }
    g_nested_draw = true;
    hk_frame(sys10, nullptr);

    // 16. Only the primary overhead bar gets the shield, even when the original trail is invisible.
    CHECK(g_widget_hook && g_fill_hook, "playerbars: both overhead hooks installed");
    if (!g_widget_hook || !g_fill_hook) return;
    std::memset(g_colours, 0x5a, sizeof g_colours);
    std::memset(g_colours + 32, 0, 8);
    uint8_t colours[sizeof g_colours];
    std::memcpy(colours, g_colours, sizeof colours);
    uint8_t widget[0x88]{};
    const uint32_t entity = 42;
    const int32_t max = 1000;
    std::memcpy(widget, &entity, 4);
    std::memcpy(widget + 0x84, &max, 4);
    auto overhead = [&](float fill, int amount, float start, float length) {
        g_widget_fill = fill;
        CHECK(T->set_shield(entity, amount, 0xf4eedcff) == KILN_OK, "playerbars: overhead pool accepted");
        g_widget_hook(widget, nullptr, nullptr, nullptr);
        CHECK(g_first.private_style == (amount > 0) && std::fabs(g_first.fill - start) < 1e-6f &&
                  std::fabs(g_first.trail - length) < 1e-6f && g_first.colour == (amount ? 0xffdceef4u : 0u) &&
                  g_first.strength == (amount ? 1 : 0),
              "playerbars: overhead segment at %.2f for %d HP", fill, amount);
        CHECK(!g_second.private_style && g_second.fill == 0.6f && g_second.trail == 0.125f &&
                  !std::memcmp(g_colours, colours, sizeof colours),
              "playerbars: secondary bar and shared colours unchanged");
    };
    overhead(1, 30, 0.97f, 0.03f);
    overhead(0.5f, 30, 0.5f, 0.03f);
    overhead(0.5f, 1, 0.5f, 2.0f / 100);
    overhead(1, 1, 1 - 2.0f / 100, 2.0f / 100);
    overhead(1, 0, 1, 0.25f);
    overhead(1, 3000, 0, 1);

    // 17. A world stop during a draw must not republish the old shield at frame end.
    g_stop_during_draw = true;
    hk_frame(sys10, nullptr);
    T->copy(rows, 4, &n, &frame);
    CHECK(!rows[0].flags && !rows[0].shield, "playerbars: a late frame cannot revive a stopped world's shield");
    g_widget_hook(widget, nullptr, nullptr, nullptr);
    CHECK(!g_first.private_style, "playerbars: the old overhead pool is gone");
    hk_frame(sys10, nullptr);
    T->copy(rows, 4, &n, &frame);
    CHECK((rows[0].flags & KILN_UI_PLAYERBAR_SNAP_VISIBLE) && !rows[0].shield && !g_health_rising,
          "playerbars: the next draw has no stale shield");
    playerbars_reset_for_tests();
}

}  // namespace pbtest

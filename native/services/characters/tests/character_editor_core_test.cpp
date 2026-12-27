// SPDX-License-Identifier: MIT
// Host unit tests for kiln.character_editor's pure core (ASan/UBSan + TSan).
#include <atomic>
#include <cassert>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <set>
#include <string>
#include <thread>
#include <vector>

#include "../character_editor_core.h"

using namespace kiln::chareditor;

namespace {

KilnStr ks(const char* s) { return KilnStr{s, s ? std::strlen(s) : 0}; }

struct FakeUi final : UiOps {
    uintptr_t next_id = 1;
    std::vector<uintptr_t> open_frames;
    std::vector<std::string> texts;
    std::vector<uint32_t> fills;
    std::vector<uint32_t> images_drawn;
    std::set<int> click_on_test_num;  // 1-based click_test call index that returns true
    int click_calls = 0;
    uint32_t fake_image_id = 777;
    bool fail_next_begin = false;

    uintptr_t begin_vstack(float) override {
        if (fail_next_begin) return fail_next_begin = false, 0;
        const uintptr_t h = next_id++;
        open_frames.push_back(h);
        return h;
    }
    uintptr_t begin_grid(uint32_t, float, float) override {
        if (fail_next_begin) return fail_next_begin = false, 0;
        const uintptr_t h = next_id++;
        open_frames.push_back(h);
        return h;
    }
    uintptr_t begin_child(uint64_t, float, float, float, float, float) override {
        if (fail_next_begin) return fail_next_begin = false, 0;
        const uintptr_t h = next_id++;
        open_frames.push_back(h);
        return h;
    }
    void end_frame(uintptr_t handle) override {
        assert(!open_frames.empty() && open_frames.back() == handle);
        open_frames.pop_back();
    }
    bool fill_rect(uintptr_t, uint32_t abgr, float) override {
        fills.push_back(abgr);
        return true;
    }
    bool draw_image(uintptr_t, uint32_t ui_image_id, uint32_t, float) override {
        images_drawn.push_back(ui_image_id);
        return true;
    }
    bool draw_text(std::string_view text, uint32_t, bool, bool) override {
        texts.emplace_back(text);
        return true;
    }
    bool click_test(uintptr_t) override {
        ++click_calls;
        return click_on_test_num.count(click_calls) != 0;
    }
    uint32_t resolve_image(KilnOwner, uint64_t image_key, uintptr_t) override {
        return image_key != 0 ? fake_image_id : 0u;
    }
};

void test_color_and_slider_math() {
    assert(rgba_to_abgr(0x112233ffu) == 0xff332211u);
    assert(rgba_to_abgr(0xff000080u) == 0x800000ffu);
    assert(fnv1a64("") == 0xcbf29ce484222325ull);
    assert(fnv1a64("Looks") != fnv1a64("Other"));

    assert(std::fabs(snap_slider(0.37f, 0.0f, 1.0f, 0.25f) - 0.25f) < 1e-5f);
    assert(std::fabs(snap_slider(0.38f, 0.0f, 1.0f, 0.25f) - 0.50f) < 1e-5f);
    assert(std::fabs(snap_slider(-5.0f, 0.0f, 10.0f, 1.0f) - 0.0f) < 1e-5f);
    assert(std::fabs(snap_slider(99.0f, 0.0f, 10.0f, 1.0f) - 10.0f) < 1e-5f);
    assert(std::fabs(step_slider(0.5f, +1, 0.0f, 1.0f, 0.25f) - 0.75f) < 1e-5f);
    assert(std::fabs(step_slider(0.0f, -1, 0.0f, 1.0f, 0.25f) - 0.0f) < 1e-5f);
    assert(format_slider_value(5.0f, 1.0f) == "5");
    assert(format_slider_value(0.5f, 0.1f) == "0.5");
}

void test_tab_bar_and_overflow_paging() {
    Core core;
    TabBarEntryRaw vanilla[10]{};
    for (uint8_t i = 0; i < 10; ++i) {
        vanilla[i].tab_index = i;
        vanilla[i].icon[0] = static_cast<uint8_t>(0xa0 + i);
    }

    // No mod tabs -> build_tab_bar returns false (vanilla untouched).
    std::vector<TabBarEntryRaw> out;
    std::vector<std::string> labels;
    assert(!core.build_tab_bar(KILN_CHAR_EDITOR_MODE_CREATOR, vanilla, 10, &out, &labels));

    // Register 8 tabs (more than 6 inline slots): first 5 go to 10..14, slot 15 is overflow pager holding 5..7.
    for (int i = 0; i < 8; ++i) {
        std::string title = "Tab" + std::to_string(i);
        KilnCharEditorTab t{};
        t.size = sizeof(t);
        t.tab_id = static_cast<uint64_t>(i + 1);
        t.modes = KILN_CHAR_EDITOR_SHOW_BOTH;
        t.order = i * 10;
        t.icon = static_cast<uint32_t>(i % 10);
        t.camera = (i == 0) ? KILN_CHAR_EDITOR_CAM_HEAD : KILN_CHAR_EDITOR_CAM_DEFAULT;
        t.title = ks(title.c_str());
        assert(core.set_tab(101, &t) == KILN_OK);
    }

    assert(core.build_tab_bar(KILN_CHAR_EDITOR_MODE_CREATOR, vanilla, 10, &out, &labels));
    assert(out.size() == 16);  // 10 vanilla + 6 mod slots (never overflows 16)
    assert(out[10].tab_index == 10 && out[10].icon[0] == 0xa0);
    assert(out[14].tab_index == 14 && out[14].icon[0] == 0xa4);
    assert(out[15].tab_index == 15);  // overflow pager
    assert(std::string(out[15].label.ptr, out[15].label.len) == "More");
    assert(core.slot_camera(KILN_CHAR_EDITOR_MODE_CREATOR, 10) == KILN_CHAR_EDITOR_CAM_HEAD);
    assert(core.clamp_tab_index(KILN_CHAR_EDITOR_MODE_CREATOR, 16) == kVanillaTabName);
    assert(core.clamp_tab_index(KILN_CHAR_EDITOR_MODE_BARBER, 16) == kVanillaTabBody);

    // Clicking the second extra tab pill in slot 15 switches overflow selection to Tab6!
    FakeUi ui;
    ui.click_on_test_num.insert(2);  // pill 0 = Tab5 (click 1), pill 1 = Tab6 (click 2)
    assert(core.render_slot(KILN_CHAR_EDITOR_MODE_CREATOR, 15, ui));
    assert(ui.open_frames.empty());

    FakeUi ui2;
    assert(core.render_slot(KILN_CHAR_EDITOR_MODE_CREATOR, 15, ui2));
    assert(ui2.open_frames.empty());
    bool saw_tab6 = false;
    for (const auto& txt : ui2.texts)
        if (txt == "Tab6") saw_tab6 = true;
    assert(saw_tab6);
}

void test_all_row_widgets_and_actions() {
    Core core;

    KilnCharEditorItem swatches[2]{};
    swatches[0] = {sizeof(KilnCharEditorItem), 0xff0000ffu, 0, ks("Red")};
    swatches[1] = {sizeof(KilnCharEditorItem), 0x00ff00ffu, 0, ks("Green")};

    KilnCharEditorItem tiles[2]{};
    tiles[0] = {sizeof(KilnCharEditorItem), 0x334455ffu, 55, ks("Hero")};
    tiles[1] = {sizeof(KilnCharEditorItem), 0x667788ffu, 0, ks("Ranger")};

    KilnCharEditorRow rows[6]{};
    rows[0] = {sizeof(KilnCharEditorRow), KILN_CHAR_EDITOR_ROW_LABEL, 10, ks("Header"), 0, 0, 0, -1, 0, 0, 0, 0, 0, 0, nullptr, 0, 0};
    rows[1] = {sizeof(KilnCharEditorRow), KILN_CHAR_EDITOR_ROW_SWATCHES, 11, ks("Skin"), 0, 4, 0, 0, 0, 0, 0, 0, 0, 0, swatches, 2, 0};
    rows[2] = {sizeof(KilnCharEditorRow), KILN_CHAR_EDITOR_ROW_TILES, 12, ks("Presets"), 0, 2, 1.5f, 1, 0, 0, 0, 0, 0, 0, tiles, 2, 0};
    rows[3] = {sizeof(KilnCharEditorRow), KILN_CHAR_EDITOR_ROW_SLIDER, 13, ks("Intensity"), 0, 0, 0, -1, 0.0f, 10.0f, 1.0f, 5.0f, 0, 0, nullptr, 0, 0};
    rows[4] = {sizeof(KilnCharEditorRow), KILN_CHAR_EDITOR_ROW_TOGGLE, 14, ks("New Proportions"), 0, 0, 0, -1, 0, 0, 0, 0, 1, 0, nullptr, 0, 0};
    rows[5] = {sizeof(KilnCharEditorRow), KILN_CHAR_EDITOR_ROW_BUTTON, 15, ks("Reset"), 0, 0, 0, -1, 0, 0, 0, 0, 0, 0, nullptr, 0, 0};

    KilnCharEditorTab tab{};
    tab.size = sizeof(tab);
    tab.tab_id = 42;
    tab.modes = KILN_CHAR_EDITOR_SHOW_BOTH;
    tab.title = ks("Looks");
    tab.rows = rows;
    tab.row_count = 6;
    assert(core.set_tab(7, &tab) == KILN_OK);

    // Click order: swatches(1,2), tiles(3,4), slider minus(5), segs(6..15), plus(16), toggle(17), button(18)
    FakeUi ui;
    ui.click_on_test_num = {2, 3, 16, 17, 18};  // swatch[1], tile[0], slider '+', toggle OFF, button
    assert(core.render_slot(KILN_CHAR_EDITOR_MODE_BARBER, 10, ui));
    assert(ui.open_frames.empty());
    assert(ui.images_drawn.size() == 1 && ui.images_drawn[0] == 777u);

    KilnCharEditorEvent evs[16]{};
    uint32_t n = 0;
    assert(core.poll_events(evs, 16, &n) == KILN_OK);
    assert(n == 5);
    assert(evs[0].kind == KILN_CHAR_EDITOR_EV_ROW_ACTION && evs[0].row_id == 11 && evs[0].item_index == 1);
    assert(evs[1].kind == KILN_CHAR_EDITOR_EV_ROW_ACTION && evs[1].row_id == 12 && evs[1].item_index == 0);
    assert(evs[2].kind == KILN_CHAR_EDITOR_EV_ROW_ACTION && evs[2].row_id == 13 && std::fabs(evs[2].slider_value - 6.0f) < 1e-4f);
    assert(evs[3].kind == KILN_CHAR_EDITOR_EV_ROW_ACTION && evs[3].row_id == 14 && evs[3].toggle_value == 0u);
    assert(evs[4].kind == KILN_CHAR_EDITOR_EV_ROW_ACTION && evs[4].row_id == 15);
}

void test_lifecycle_and_preview_auto_clear() {
    Core core;
    uint8_t guid[16] = {1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16};
    uint8_t setup[44]{};
    setup[0] = 1;  // Male
    uint32_t preset = 0x11223344u;
    std::memcpy(setup + kSetupPresetOff, &preset, 4);

    // 1. Creator open -> preview set -> finish clears preview automatically!
    core.on_creator_begin(2, guid, setup, "Hero");
    assert(core.current_mode() == KILN_CHAR_EDITOR_MODE_CREATOR);
    assert(core.active_creator_slot() == 2);

    KilnCharEditorPreview vp{};
    vp.size = sizeof(vp);
    vp.flags = KILN_CHAR_EDITOR_PREVIEW_SKIN_COLOR | KILN_CHAR_EDITOR_PREVIEW_HAIR_COLOR_ID;
    vp.skin_rgba = 0x112233ffu;
    vp.hair_color_id = 0x55667788u;
    assert(core.set_preview(5, KILN_CHAR_EDITOR_PREVIEW_LAYER_VISUALS, &vp) == KILN_OK);

    KilnCharEditorPreview ep{};
    ep.size = sizeof(ep);
    ep.flags = KILN_CHAR_EDITOR_PREVIEW_SKIN_COLOR | KILN_CHAR_EDITOR_PREVIEW_LOOK | KILN_CHAR_EDITOR_PREVIEW_HAIR_ITEM;
    ep.skin_rgba = 0xaa00bbffu;  // higher layer wins over layer 0!
    ep.hair_item = 0x99887766u;
    uint32_t new_preset = 0xabcdef01u;
    std::memcpy(ep.setup + kSetupPresetOff, &new_preset, 4);
    assert(core.set_preview(6, KILN_CHAR_EDITOR_PREVIEW_LAYER_EDITOR, &ep) == KILN_OK);

    // Test AppearancePrefix before & after composition
    uint8_t out_setup[44]{};
    bool preset_changed = false, hair_ov = false, hair_hide = false, beard_ov = false, beard_hide = false;
    uint32_t out_preset = 0, out_hair = 0, out_beard = 0;
    assert(core.compose_preview_before(setup, out_setup, &preset_changed, &out_preset, &hair_ov, &out_hair, &hair_hide, &beard_ov,
                                       &out_beard, &beard_hide));
    assert(preset_changed && out_preset == new_preset);
    assert(hair_ov && !hair_hide && out_hair == 0x99887766u);
    assert(core.resolve_preview_gradient_color(1, 1, 3) == 0x55667788u);

    // 24 appearance records of 0x58 bytes each; mark slot 0 non-zero GUID, slot 1 zero GUID
    std::vector<uint8_t> recs(24 * 0x58, 0);
    recs[0] = 1;  // slot 0 has model GUID
    recs[15 * 0x58] = 1;  // slot 15 (armour, > body_last=14) must NOT be overwritten
    PreviewRecordLayout pl{};
    core.apply_preview_after(recs.data(), pl);
    uint32_t got_skin = 0;
    std::memcpy(&got_skin, recs.data() + 0x48, 4);
    assert(got_skin == rgba_to_abgr(0xaa00bbffu));
    assert(recs[0x54] == 1);
    assert(recs[0x58 + 0x54] == 0);       // empty slot untouched
    assert(recs[15 * 0x58 + 0x54] == 0);  // armour slot untouched

    // Finish creator -> emits FINISHED + auto-clears preview
    core.on_creator_finish(2, guid, true, setup, true, "Alden");
    assert(core.current_mode() == KILN_CHAR_EDITOR_MODE_NONE);
    assert(!core.has_active_preview());

    KilnCharEditorEvent evs[8]{};
    uint32_t n = 0;
    assert(core.poll_events(evs, 8, &n) == KILN_OK);
    assert(n == 2);
    assert(evs[0].kind == KILN_CHAR_EDITOR_EV_OPENED && evs[0].mode == KILN_CHAR_EDITOR_MODE_CREATOR && evs[0].has_guid == 1);
    assert(evs[1].kind == KILN_CHAR_EDITOR_EV_FINISHED && evs[1].applied == 1 && std::string(evs[1].name) == "Alden");

    // 2. Barber open -> visuals layer persists after close, editor layer auto-clears!
    assert(core.set_preview(5, KILN_CHAR_EDITOR_PREVIEW_LAYER_VISUALS, &vp) == KILN_OK);
    core.on_barber_page(setup, 100);
    assert(core.set_preview(6, KILN_CHAR_EDITOR_PREVIEW_LAYER_EDITOR, &ep) == KILN_OK);
    core.on_barber_apply(setup);
    core.on_ui_frame_tick(101);
    assert(core.current_mode() == KILN_CHAR_EDITOR_MODE_BARBER);
    core.keep_barber_alive(102);  // a barber frame without its page (prompt over it) keeps it open
    core.on_ui_frame_tick(104);
    assert(core.current_mode() == KILN_CHAR_EDITOR_MODE_BARBER);
    core.on_ui_frame_tick(105);  // 3 frames gone -> closed (applied)
    assert(core.current_mode() == KILN_CHAR_EDITOR_MODE_NONE);
    core.keep_barber_alive(106);  // never opens a closed barber
    assert(core.current_mode() == KILN_CHAR_EDITOR_MODE_NONE);
    // Editor layer cleared, Visuals layer preserved for in-world!
    const EffectivePreview rem = core.effective_preview();
    assert((rem.flags & KILN_CHAR_EDITOR_PREVIEW_LOOK) == 0);
    assert(rem.skin_abgr == rgba_to_abgr(0x112233ffu));

    assert(core.poll_events(evs, 8, &n) == KILN_OK);
    assert(n == 2);
    assert(evs[0].kind == KILN_CHAR_EDITOR_EV_OPENED && evs[0].mode == KILN_CHAR_EDITOR_MODE_BARBER);
    assert(evs[1].kind == KILN_CHAR_EDITOR_EV_FINISHED && evs[1].mode == KILN_CHAR_EDITOR_MODE_BARBER && evs[1].applied == 1);
}

void test_owner_retirement_and_images() {
    Core core;
    uint8_t px[16]{};
    uint64_t pk1 = 0;
    assert(core.supply_image(10, 1, 2, 2, px, 8, &pk1) == KILN_OK && pk1 != 0);
    assert(core.lookup_image_pool_key(10, 1) == pk1);
    auto up = core.take_pending_image_uploads(1);
    assert(up.size() == 1 && up[0].pool_key == pk1);
    assert(core.take_pending_image_uploads(1).empty());
    // Epoch move triggers re-supply
    core.note_image_epoch_moved(2);
    assert(core.take_pending_image_uploads(2).size() == 1);

    // Owner retirement wipes tabs, previews, images and rejects future calls with KILN_ERR_REVOKED
    KilnCharEditorTab t{};
    t.size = sizeof(t);
    t.tab_id = 1;
    t.modes = KILN_CHAR_EDITOR_SHOW_BOTH;
    t.title = ks("Temp");
    assert(core.set_tab(10, &t) == KILN_OK);
    // Re-supplying a key moves it to a fresh pool key and hands back the old one for release.
    uint64_t pk2 = 0, replaced = 0;
    assert(core.supply_image(10, 1, 2, 2, px, 8, &pk2, &replaced) == KILN_OK && pk2 != pk1 && replaced == pk1);
    assert(core.has_pending_image_uploads(2));
    assert(core.take_pending_image_uploads(2).size() == 1 && !core.has_pending_image_uploads(2));
    assert(core.has_pending_image_uploads(3));  // the pool's images moved: everything goes again
    // clear_owner hands back every pool key the owner held.
    uint64_t pk3 = 0;
    assert(core.supply_image(11, 7, 2, 2, px, 8, &pk3) == KILN_OK);
    std::vector<uint64_t> released;
    assert(core.clear_owner(11, &released) == KILN_OK && released.size() == 1 && released[0] == pk3);
    assert(core.lookup_image_pool_key(11, 7) == 0);
    released.clear();
    core.mark_owner_revoked(10, &released);
    assert(released.size() == 1 && released[0] == pk2);
    assert(!core.has_pending_image_uploads(4));  // nothing held, nothing to upload
    assert(!core.has_tabs_for_mode(KILN_CHAR_EDITOR_MODE_CREATOR));
    assert(core.lookup_image_pool_key(10, 1) == 0);
    assert(core.set_tab(10, &t) == KILN_ERR_REVOKED);
    assert(core.supply_image(10, 2, 2, 2, px, 8) == KILN_ERR_REVOKED);
}

// The page indexes its tab list with the current tab and no bounds check: a Kiln index past this frame's list must be
// moved back (to Name in the creator, Body in the barber); the game's own indices never are.
void test_stale_tab_index() {
    for (uint64_t t = 0; t < kVanillaTabCount; ++t) {
        assert(!tab_index_stale(t, kVanillaTabCount));  // vanilla tabs, no mod tabs
        assert(!tab_index_stale(t, 0));                  // even when the list could not be read
    }
    assert(tab_index_stale(10, 10));   // the selected mod tab was removed / its mod unloaded / native tabs faulted
    assert(tab_index_stale(15, 12));   // fewer mod tabs than before
    assert(!tab_index_stale(11, 12));  // still there
    assert(tab_index_stale(16, 16));   // never past the 16-entry inline list
    assert(fallback_tab_index(KILN_CHAR_EDITOR_MODE_CREATOR) == kVanillaTabName);
    assert(fallback_tab_index(KILN_CHAR_EDITOR_MODE_BARBER) == kVanillaTabBody);

    // The next-tab advance past the last mod tab lands on the same fallback.
    Core core;
    KilnCharEditorTab t{};
    t.size = sizeof(t);
    t.tab_id = 1;
    t.modes = KILN_CHAR_EDITOR_SHOW_BOTH;
    t.title = ks("One");
    assert(core.set_tab(7, &t) == KILN_OK);
    assert(core.clamp_tab_index(KILN_CHAR_EDITOR_MODE_CREATOR, 10) == 10);
    assert(core.clamp_tab_index(KILN_CHAR_EDITOR_MODE_CREATOR, 11) == fallback_tab_index(KILN_CHAR_EDITOR_MODE_CREATOR));
    assert(core.clamp_tab_index(KILN_CHAR_EDITOR_MODE_BARBER, 11) == fallback_tab_index(KILN_CHAR_EDITOR_MODE_BARBER));
    assert(core.clamp_tab_index(KILN_CHAR_EDITOR_MODE_CREATOR, 8) == 8);
}

// ---- Opening the barber screen: Core with a game that shows screens as the real one does ----
constexpr int64_t kInGame = 1, kChat = 43, kBarber = 46, kNoUi = 51;

struct FakeGame {
    static inline thread_local Core::Clock::time_point now{};
    Core core{[] { return now; }};
    int frame_ms = 40;
    int64_t hud = kInGame;
    bool in_play = true, readable = true, obeys = true;
    int64_t asked_for = 0;  // toggleHudScreen's queue: applied after the frame
    int asks = 0;
    uint64_t frame_no = 1000;
    std::vector<KilnCharEditorEvent> events;

    void frame() {
        now += std::chrono::milliseconds(frame_ms);
        ++frame_no;
        const uint8_t look[44]{1};
        if (in_play && hud == kBarber) core.on_barber_page(look, frame_no);
        if (core.open_waiting() && core.open_step({readable, in_play, in_play ? hud : 0, kInGame, kNoUi}, 1)) {
            ++asks;
            if (obeys) asked_for = kBarber;
        }
        core.on_ui_frame_tick(frame_no);
        if (asked_for) hud = asked_for, asked_for = 0;
        KilnCharEditorEvent evs[8]{};
        uint32_t n = 0;
        while (core.poll_events(evs, 8, &n) == KILN_OK && n) events.insert(events.end(), evs, evs + n);
    }
    void frames(int n) {
        while (n-- > 0) frame();
    }
    // The one result of request `id`; -1 while none came.
    int result(uint64_t id) const {
        int r = -1;
        for (const auto& e : events)
            if (e.kind == KILN_CHAR_EDITOR_EV_OPEN_RESULT && e.tab_id == id) {
                assert(r == -1);
                r = static_cast<int>(e.tab_index);
            }
        return r;
    }
    const KilnCharEditorEvent* last(uint32_t kind) const {
        const KilnCharEditorEvent* f = nullptr;
        for (const auto& e : events)
            if (e.kind == kind) f = &e;
        return f;
    }
};

uint64_t ask(FakeGame& g, KilnOwner owner) {
    uint64_t id = 0;
    assert(g.core.request_open(owner, &id, 1) == KILN_OK && id);
    return id;
}

void test_open_shows_and_names_the_opener() {
    FakeGame g;
    g.frames(3);
    assert(!g.core.open_waiting() && g.asks == 0);
    const uint64_t id = ask(g, 9);
    g.frames(3);
    assert(g.asks == 1 && g.result(id) == KILN_CHAR_EDITOR_OPEN_SHOWN && !g.core.open_waiting());
    assert(g.events.size() == 2 && g.events[0].kind == KILN_CHAR_EDITOR_EV_OPENED);  // OPENED first, then the result
    assert(g.events[0].owner == 9 && g.events[0].tab_id == id);
    // The player's Apply closes it: FINISHED names the opener too, and the next barber visit does not.
    const uint8_t look[44]{2};
    g.core.on_barber_apply(look);
    g.hud = kInGame;
    g.frames(5);
    const auto* fin = g.last(KILN_CHAR_EDITOR_EV_FINISHED);
    assert(fin && fin->applied == 1 && fin->owner == 9 && fin->tab_id == id);
    g.hud = kBarber;
    g.frames(2);
    const auto* own = g.last(KILN_CHAR_EDITOR_EV_OPENED);
    assert(own->owner == 0 && own->tab_id == 0);
    g.hud = kInGame;
    g.frames(5);
    const auto* left = g.last(KILN_CHAR_EDITOR_EV_CANCELLED);
    assert(left && left->owner == 0 && left->applied == 0);
}

void test_open_waits_for_the_plain_hud() {
    FakeGame g;
    g.hud = kChat;  // a chat command: the chat closes a moment later
    const uint64_t id = ask(g, 9);
    g.frames(4);
    assert(g.asks == 0 && g.result(id) == -1);
    g.hud = kInGame;
    g.frames(3);
    assert(g.asks == 1 && g.result(id) == KILN_CHAR_EDITOR_OPEN_SHOWN);
    // Asked again in the frame the player left it: never mistaken for the screen that just closed.
    g.hud = kInGame;
    const uint64_t again = ask(g, 8);
    g.frames(10);
    assert(g.asks == 2 && g.result(again) == KILN_CHAR_EDITOR_OPEN_SHOWN);
    assert(g.last(KILN_CHAR_EDITOR_EV_OPENED)->owner == 8 && g.last(KILN_CHAR_EDITOR_EV_CANCELLED)->owner == 9);
}

void test_open_refusals() {
    const auto refused = [](void (*set)(FakeGame&), int want, int asks) {
        FakeGame g;
        set(g);
        const uint64_t id = ask(g, 9);
        g.frames(static_cast<int>(KILN_CHAR_EDITOR_OPEN_FRAMES) * 2 + 3);
        assert(g.result(id) == want && g.asks == asks && !g.core.open_waiting());
        assert(!g.last(KILN_CHAR_EDITOR_EV_OPENED));
    };
    refused([](FakeGame& g) { g.in_play = false; }, KILN_CHAR_EDITOR_OPEN_NOT_IN_WORLD, 0);
    refused([](FakeGame& g) { g.hud = 9; }, KILN_CHAR_EDITOR_OPEN_OTHER_SCREEN, 0);
    refused([](FakeGame& g) { g.hud = kNoUi; }, KILN_CHAR_EDITOR_OPEN_HUD_HIDDEN, 0);
    refused([](FakeGame& g) { g.readable = false; }, KILN_CHAR_EDITOR_OPEN_UNAVAILABLE, 0);
    refused([](FakeGame& g) { g.obeys = false; }, KILN_CHAR_EDITOR_OPEN_NOT_SEEN, 1);

    // One request at a time; the second is answered at once and the first goes on.
    FakeGame g;
    const uint64_t first = ask(g, 9), second = ask(g, 8);
    g.frames(3);
    assert(g.result(second) == KILN_CHAR_EDITOR_OPEN_BUSY && g.result(first) == KILN_CHAR_EDITOR_OPEN_SHOWN);
    // The barber screen is up already.
    const uint64_t third = ask(g, 8);
    g.frames(static_cast<int>(KILN_CHAR_EDITOR_OPEN_FRAMES) + 2);
    assert(g.result(third) == KILN_CHAR_EDITOR_OPEN_OTHER_SCREEN && g.asks == 1);
}

void test_open_cancel_unload_and_world_end() {
    {   // taken back before the game was asked
        FakeGame g;
        g.hud = kChat;
        const uint64_t id = ask(g, 9);
        g.frame();
        assert(g.core.cancel_open(8, id) == KILN_ERR_NOT_FOUND);
        assert(g.core.cancel_open(9, id) == KILN_OK && !g.core.open_waiting());
        g.hud = kInGame;
        g.frames(40);
        assert(g.asks == 0 && g.result(id) == -1 && g.hud == kInGame);
    }
    {   // too late: the game was asked, the result comes
        FakeGame g;
        const uint64_t id = ask(g, 9);
        g.frame();
        assert(g.core.cancel_open(9, id) == KILN_ERR_NOT_FOUND);
        g.frames(2);
        assert(g.result(id) == KILN_CHAR_EDITOR_OPEN_SHOWN);
    }
    {   // the mod unloads: a waiting request goes, a shown screen stays the game's and still ends
        FakeGame g;
        g.hud = kChat;
        ask(g, 9);
        g.core.mark_owner_revoked(9);
        assert(!g.core.open_waiting());
        uint64_t id = 0;
        assert(g.core.request_open(9, &id, 1) == KILN_ERR_REVOKED);
        g.hud = kInGame;
        const uint64_t other = ask(g, 8);
        g.frames(3);
        g.core.mark_owner_revoked(8);
        g.frames(3);
        assert(g.result(other) == KILN_CHAR_EDITOR_OPEN_SHOWN && g.core.current_mode() == KILN_CHAR_EDITOR_MODE_BARBER);
        g.hud = kInGame;
        g.frames(5);
        assert(g.core.current_mode() == KILN_CHAR_EDITOR_MODE_NONE && g.last(KILN_CHAR_EDITOR_EV_CANCELLED));
    }
    {   // the world closes between the call and the screen, then while the screen shows
        FakeGame g;
        const uint64_t id = ask(g, 9);
        g.frame();
        g.in_play = false;
        g.frame();
        assert(g.result(id) == KILN_CHAR_EDITOR_OPEN_NOT_IN_WORLD && !g.core.open_waiting());
        g.in_play = true;
        g.hud = kInGame;
        const uint64_t next = ask(g, 9);
        g.frames(3);
        assert(g.result(next) == KILN_CHAR_EDITOR_OPEN_SHOWN);
        g.in_play = false;
        g.frames(5);
        assert(g.core.current_mode() == KILN_CHAR_EDITOR_MODE_NONE);
        assert(g.last(KILN_CHAR_EDITOR_EV_CANCELLED)->tab_id == next);
    }
    {   // a fault or a refused hook ends the waiting one
        FakeGame g;
        const uint64_t id = ask(g, 9);
        g.core.disable_open();
        uint64_t later = 0;
        assert(g.core.request_open(9, &later, 1) == KILN_ERR_UNAVAILABLE);
        g.frame();
        assert(g.result(id) == KILN_CHAR_EDITOR_OPEN_UNAVAILABLE && g.asks == 0);
    }
    uint64_t id = 0;
    Core core;
    assert(core.request_open(0, &id, 1) == KILN_ERR_INVALID_ARGUMENT && core.request_open(9, nullptr, 1) == KILN_ERR_INVALID_ARGUMENT);
}

void test_open_handoff() {
    FakeGame g;
    const uint64_t id = ask(g, 9);
    const OpenView view{true, true, kInGame, kInGame, kNoUi};
    assert(g.core.open_step(view, 1) == id);
    // Between handing the call to the UI and returning from the game, cancellation must already be too late.
    assert(g.core.cancel_open(9, id) == KILN_ERR_NOT_FOUND);
    g.core.mark_owner_revoked(9);
    assert(!g.core.open_step(view, 1));  // nested tap
    g.core.on_barber_page(nullptr, g.frame_no);  // even a synchronous page belongs to this request
    g.frame();
    assert(g.result(id) == KILN_CHAR_EDITOR_OPEN_SHOWN);
    assert(g.last(KILN_CHAR_EDITOR_EV_OPENED)->owner == 9);
}

void test_open_owner_retired_before_cancel() {
    FakeGame g;
    const auto id = ask(g, 9);
    g.core.mark_owner_revoked(9);
    assert(g.core.cancel_open(9, id) == KILN_ERR_NOT_FOUND);  // managed unload came second
    g.frame();
    assert(g.asks == 0 && g.result(id) == KILN_CHAR_EDITOR_OPEN_MOD_UNLOADED);
}

void test_open_event_pressure() {
    FakeGame g;
    const uint64_t id = ask(g, 9);
    std::vector<uint64_t> busy;
    for (size_t i = 0; i < kMaxEvents + 32; ++i) {
        uint64_t extra = 0;
        const auto rc = g.core.request_open(8, &extra, 1);
        if (rc == KILN_OK) busy.push_back(extra);
        else assert(rc == KILN_ERR_BUFFER_TOO_SMALL);
    }
    g.frame();
    for (auto extra : busy) assert(g.result(extra) == KILN_CHAR_EDITOR_OPEN_BUSY);
    g.core.on_barber_page(nullptr, g.frame_no);
    g.core.on_ui_frame_tick(g.frame_no + 5);
    // Right through the next visit, ordinary tab traffic must not displace the first result or its lifecycle.
    for (size_t i = 0; i < kMaxEvents + 32; ++i)
        g.core.on_customization_page(KILN_CHAR_EDITOR_MODE_BARBER, nullptr, "", 1 + i % 2, g.frame_no + 6);
    g.frame();
    assert(g.result(id) == KILN_CHAR_EDITOR_OPEN_SHOWN);
    assert(g.last(KILN_CHAR_EDITOR_EV_CANCELLED) && g.last(KILN_CHAR_EDITOR_EV_CANCELLED)->tab_id == id);
    assert(g.last(KILN_CHAR_EDITOR_EV_OPENED)->tab_id == 0);
}

void test_open_fast_frames() {
    FakeGame g;
    g.frame_ms = 4;  // 250 fps, both waits used to end after 124 ms
    g.hud = kChat;
    const uint64_t id = ask(g, 9);
    g.frames(249);
    assert(g.result(id) == -1 && g.asks == 0);
    g.hud = kInGame;
    g.obeys = false;
    g.frame();  // 1000 ms since the request, time for the second wait to start
    g.frames(249);
    assert(g.result(id) == -1 && g.asks == 1);
    g.frame();
    assert(g.result(id) == KILN_CHAR_EDITOR_OPEN_NOT_SEEN);
    // A visit after the answer is untagged. A new request waiting for this visit to end cannot claim it.
    g.hud = kBarber;
    const auto next = ask(g, 8);
    g.frame();
    assert(g.last(KILN_CHAR_EDITOR_EV_OPENED)->tab_id == 0 && g.result(next) == -1);
    g.frames(249);
    assert(g.result(next) == KILN_CHAR_EDITOR_OPEN_OTHER_SCREEN && g.asks == 1);
}

void test_open_slow_frames() {
    FakeGame g;
    g.frame_ms = 100;
    g.hud = kChat;
    const auto id = ask(g, 9);
    g.frames(29);
    assert(g.result(id) == -1);
    g.hud = kInGame;
    g.obeys = false;
    g.frame();
    g.frames(29);
    assert(g.result(id) == -1 && g.asks == 1);
    g.frame();
    assert(g.result(id) == KILN_CHAR_EDITOR_OPEN_NOT_SEEN);
}

void test_concurrent_stress() {
    Core core;
    std::atomic<bool> stop{false};
    std::thread writer([&] {
        for (int i = 0; i < 400; ++i) {
            KilnCharEditorTab t{};
            t.size = sizeof(t);
            t.tab_id = static_cast<uint64_t>((i % 4) + 1);
            t.modes = KILN_CHAR_EDITOR_SHOW_BOTH;
            t.title = ks("Stress");
            core.set_tab(50, &t);

            KilnCharEditorPreview p{};
            p.size = sizeof(p);
            p.flags = KILN_CHAR_EDITOR_PREVIEW_SKIN_COLOR;
            p.skin_rgba = static_cast<uint32_t>(i);
            core.set_preview(50, KILN_CHAR_EDITOR_PREVIEW_LAYER_EDITOR, &p);
            if (i % 10 == 0) core.remove_tab(50, 1);
            uint64_t open_id = 0;
            core.request_open(50, &open_id, 1);
            if (i % 3 == 0) core.cancel_open(50, open_id);
        }
        stop.store(true, std::memory_order_release);
    });
    std::thread reader([&] {
        uint8_t setup[44]{};
        uint8_t out_s[44]{};
        std::vector<uint8_t> recs(24 * 0x58, 0);
        PreviewRecordLayout pl{};
        while (!stop.load(std::memory_order_acquire)) {
            FakeUi ui;
            core.render_slot(KILN_CHAR_EDITOR_MODE_CREATOR, 10, ui);
            core.compose_preview_before(setup, out_s, nullptr, nullptr, nullptr, nullptr, nullptr, nullptr, nullptr, nullptr);
            core.apply_preview_after(recs.data(), pl);
            if (core.open_waiting()) core.open_step({true, true, kInGame, kInGame, kNoUi}, 1);
            core.on_ui_frame_tick(1);
            KilnCharEditorEvent evs[8]{};
            uint32_t n = 0;
            core.poll_events(evs, 8, &n);
        }
    });
    writer.join();
    reader.join();
}

}  // namespace

int main() {
    test_color_and_slider_math();
    test_tab_bar_and_overflow_paging();
    test_stale_tab_index();
    test_all_row_widgets_and_actions();
    test_lifecycle_and_preview_auto_clear();
    test_owner_retirement_and_images();
    test_open_shows_and_names_the_opener();
    test_open_waits_for_the_plain_hud();
    test_open_refusals();
    test_open_cancel_unload_and_world_end();
    test_open_handoff();
    test_open_owner_retired_before_cancel();
    test_open_event_pressure();
    test_open_fast_frames();
    test_open_slow_frames();
    test_concurrent_stress();
    std::printf("character_editor_core_test: ALL PASSED\n");
    return 0;
}

// SPDX-License-Identifier: MIT
// A slider's mouse wheel (slider_wheel.h, widgets_core.cpp's slider_impl) against Dear ImGui 1.93's own wheel on a
// headless context under ASan/UBSan: a page that scrolls both ways, a slider item made as kiln.ui.widgets makes it
// (ItemAdd, ButtonBehavior) taking the wheel through slider_wheel::take, a button 4 pixels under it. Played (HTR's
// report, reopened 12-17: the wheel slips to the page mid-turn, and sometimes on the first notch):
//  - a notch with the pointer resting on the slider steps it, never the page; a hand on the mouse (2-pixel jitter) still
//    rests;
//  - a fast spin with the pointer wandering a few pixels past the slider's edges stays on the slider, and the page moving
//    under it (a row growing, a list noting its own scrolling) does not end the lock;
//  - the pointer leaving mid-spin hands the wheel to the page at once, and Dear ImGui's own lock keeps it there; onto the
//    button under the slider (inside the slack, but another item) too;
//  - a sideways part of the wheel never scrolls the page or starts Dear ImGui's lock while the slider has the wheel;
//  - the owner's rule (0.2.0-dev.32.2): the page scrolled past the slider never changes it, nor a notch right after the
//    page stopped; once the page has been still, the slider under the resting pointer takes the next notch;
//  - a pause of a second ends the lock;
//  - a list that scrolled itself (widgets_note_scroll) keeps the first notch off the slider;
//  - a slider gone mid-turn (its window closed, its page changed) with the wheel turning every frame lets go of it at the
//    frame's end (frame_end) after a frame, so the page scrolls; one frame missed keeps it;
//  - a second slider 4 pixels under the first: the pointer moving onto it mid-turn hands the wheel to the page, never to
//    it; resting on it later, it takes the wheel;
//  - at UI scale 2 the slack is 16 pixels.
// io.ConfigInputTrickleEventQueue is off: each frame gets its pointer move and its wheel together.
#include "../slider_wheel.h"

#include <cfloat>
#include <cmath>
#include <cstdio>

namespace sw = kui::slider_wheel;
namespace ws = kui::wstate;

static int g_fail = 0, g_checks = 0;
#define CHECK(cond)                                                     \
    do {                                                                \
        ++g_checks;                                                     \
        if (!(cond)) {                                                  \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
            ++g_fail;                                                   \
        }                                                               \
    } while (0)

constexpr float kSliderW = 200, kSliderH = 36, kOtherGap = 4, kOtherH = 30;
constexpr float kRest = 3, kSlack = 8;  // kPointerRestUnits and kWheelSlackUnits at scale 1
static float g_scale = 1;               // the UI scale the slider's rest and slack are taken at

// The page as the last frame drew it.
struct Page {
    float slider_y = 120;     // the slider's place in the page's content
    bool draw_slider = true;
    float set_scroll = -1;    // >= 0: scroll the page there in the next frame (as a row growing moves it)
    bool other_slider = false;  // the item under the slider is a second slider (else a button)
    int steps = 0;            // notches the slider took, all frames
    int last = 0;             // this frame's
    int other_steps = 0;      // notches the second slider took
    bool hovered = false;     // the slider, this frame
    ImVec2 min, max;          // the slider's screen rectangle
    ImVec2 other_min, other_max;
};
static sw::Clocks g_clocks;
static ws::Anim g_anim, g_other_anim;
static Page g_page;

static ImGuiWindow* page_window() { return ImGui::FindWindowByName("Page"); }
static float scroll_y() { return page_window()->Scroll.y; }
static float scroll_x() { return page_window()->Scroll.x; }
static bool imgui_wheel_lock() { return GImGui->WheelingWindow != nullptr; }
static void move(float x, float y) { ImGui::GetIO().AddMousePosEvent(x, y); }
static ImVec2 center() { return ImVec2((g_page.min.x + g_page.max.x) / 2, (g_page.min.y + g_page.max.y) / 2); }

// A slider's wheel this frame, as slider_impl asks for it.
static int slider(ImGuiWindow* win, ImGuiID id, const ImRect& bb, bool hovered, ws::Anim& a) {
    sw::watch(g_clocks, win, kRest * g_scale);
    sw::Slider s;
    s.id = id;
    s.min = bb.Min, s.max = bb.Max;
    s.can_wheel = true;
    s.hovered = hovered;
    s.slack_px = kSlack * g_scale;
    return sw::take(g_clocks, a, s);
}

// One frame at 60 Hz with this much wheel (up = +1, as io.MouseWheel).
static void frame(float wy = 0, float wx = 0) {
    ImGuiIO& io = ImGui::GetIO();
    io.DeltaTime = 1.0f / 60;
    if (wy != 0 || wx != 0) io.AddMouseWheelEvent(wx, wy);
    ImGui::NewFrame();
    ImGui::SetNextWindowPos(ImVec2(0, 0), ImGuiCond_Always);
    ImGui::SetNextWindowSize(ImVec2(400, 300), ImGuiCond_Always);
    ImGui::Begin("Page", nullptr, ImGuiWindowFlags_NoSavedSettings | ImGuiWindowFlags_NoTitleBar | ImGuiWindowFlags_NoResize |
                                      ImGuiWindowFlags_NoMove | ImGuiWindowFlags_NoCollapse | ImGuiWindowFlags_HorizontalScrollbar);
    ImGuiWindow* win = ImGui::GetCurrentWindow();
    Page& p = g_page;
    if (p.set_scroll >= 0) {
        ImGui::SetScrollY(p.set_scroll);
        p.set_scroll = -1;
    }
    p.last = 0;
    p.hovered = false;
    ImGui::SetCursorPos(ImVec2(40, p.slider_y));
    const ImVec2 pos = win->DC.CursorPos;
    const ImRect bb(pos, ImVec2(pos.x + kSliderW, pos.y + kSliderH));
    p.min = bb.Min, p.max = bb.Max;
    ImGui::ItemSize(ImVec2(kSliderW, kSliderH));
    if (p.draw_slider) {
        const ImGuiID id = win->GetID("slider");
        if (ImGui::ItemAdd(bb, id)) {  // as slider_impl: a slider scrolled out of sight is not drawn and asks nothing
            bool held = false;
            ImGui::ButtonBehavior(bb, id, &p.hovered, &held);
            p.last = slider(win, id, bb, p.hovered, g_anim);
            p.steps += p.last;
        }
    }
    ImGui::SetCursorPos(ImVec2(40, p.slider_y + kSliderH + kOtherGap));
    if (p.other_slider) {
        const ImVec2 at = win->DC.CursorPos;
        const ImRect ob(at, ImVec2(at.x + kSliderW, at.y + kOtherH));
        ImGui::ItemSize(ImVec2(kSliderW, kOtherH));
        const ImGuiID oid = win->GetID("other slider");
        if (ImGui::ItemAdd(ob, oid)) {
            bool hovered = false, held = false;
            ImGui::ButtonBehavior(ob, oid, &hovered, &held);
            p.other_steps += slider(win, oid, ob, hovered, g_other_anim);
        }
    } else {
        ImGui::Button("other", ImVec2(kSliderW, kOtherH));
    }
    p.other_min = ImGui::GetItemRectMin(), p.other_max = ImGui::GetItemRectMax();
    ImGui::SetCursorPos(ImVec2(1990, 1990));  // content: 2000 x 2000, both ways scrollable
    ImGui::Dummy(ImVec2(10, 10));
    ImGui::End();
    sw::frame_end(g_clocks);  // widgets_frame_end
    ImGui::Render();
}
static void idle(double ms) {
    for (int i = 0, n = static_cast<int>(std::ceil(ms / (1000.0 / 60))); i < n; ++i) frame();
}

static void reset(float slider_y, bool other_slider = false, float scale = 1) {
    if (ImGui::GetCurrentContext()) ImGui::DestroyContext();
    ImGui::CreateContext();
    ImGuiIO& io = ImGui::GetIO();
    io.IniFilename = nullptr;
    io.DisplaySize = ImVec2(800, 600);
    io.ConfigInputTrickleEventQueue = false;
    unsigned char* pixels = nullptr;
    int fw = 0, fh = 0;
    io.Fonts->AddFontDefault();
    io.Fonts->GetTexDataAsRGBA32(&pixels, &fw, &fh);
    g_clocks = sw::Clocks{};
    g_anim = g_other_anim = ws::Anim{};
    g_page = Page{};
    g_page.slider_y = slider_y;
    g_page.other_slider = other_slider;
    g_scale = scale;
    move(-FLT_MAX, -FLT_MAX);
    frame();
    frame();
}

// The pointer onto the slider's middle and resting there `ms`.
static void rest_on_slider(double ms = 150) {
    const ImVec2 c = center();
    move(c.x, c.y);
    idle(ms);
}

static void first_notch_and_jitter() {
    reset(120);
    rest_on_slider();
    frame(-1);
    CHECK(g_page.last == -1 && g_page.steps == -1);
    CHECK(scroll_y() == 0 && !imgui_wheel_lock());
    // a hand on the mouse: a pixel or two of jitter every frame is still resting (0.2.0-dev.33.7 counted any movement)
    reset(120);
    const ImVec2 c = center();
    for (int i = 0; i < 12; ++i) {
        move(c.x + (i % 2 ? 1.0f : -1.0f), c.y + (i % 3 ? 1.0f : 0.0f));
        frame();
    }
    move(c.x + 1, c.y - 1);
    frame(-1);
    CHECK(g_page.steps == -1 && scroll_y() == 0);
    // a pointer that just arrived does not take it (the owner's rule): the page scrolls
    reset(120);
    move(center().x, center().y);
    frame();
    frame(-1);
    CHECK(g_page.steps == 0 && scroll_y() > 0);
}

static void fast_spin_near_edges() {
    reset(120);
    rest_on_slider();
    frame(-1);
    CHECK(g_page.steps == -1);
    // spinning fast, the pointer wanders up to 3 pixels past each edge (within the slack, over no other item)
    const ImVec2 c = center();
    const float hw = kSliderW / 2, hh = kSliderH / 2;
    const ImVec2 at[] = {{c.x, c.y + hh + 2}, {c.x, c.y - hh - 3}, {c.x + hw + 2, c.y}, {c.x - hw - 3, c.y},
                         {c.x + hw + 3, c.y + hh + 3}, {c.x, c.y}};
    bool every = true;
    for (int i = 0; i < 60; ++i) {
        move(at[i % 6].x, at[i % 6].y);
        frame(-1);
        every = every && g_page.last == -1;
    }
    CHECK(every && g_page.steps == -61);
    CHECK(scroll_y() == 0 && !imgui_wheel_lock());
    // the page moves under it mid-spin (a row above grew: the slider 10 pixels up, the pointer still on it), and a list
    // that scrolls itself noted a scroll: the lock holds
    move(c.x, c.y);
    frame(-1);
    g_page.set_scroll = 10;
    frame(-1);
    sw::note(g_clocks, 77);
    for (int i = 0; i < 10; ++i) {
        sw::note(g_clocks, 77);
        frame(-1);
    }
    CHECK(g_page.steps == -73);
    CHECK(scroll_y() == 10 && !imgui_wheel_lock());
    // a slow, steady turn: a notch every 300 ms for 3 s, the pointer still
    for (int i = 0; i < 10; ++i) {
        idle(283);
        frame(1);
    }
    CHECK(g_page.steps == -63 && scroll_y() == 10);
    // a touchpad: quarter notches add up on the slider
    for (int i = 0; i < 8; ++i) frame(0.25f);
    CHECK(g_page.steps == -61 && scroll_y() == 10);
}

static void pointer_leaves() {
    reset(120);
    rest_on_slider();
    for (int i = 0; i < 5; ++i) frame(-1);
    CHECK(g_page.steps == -5);
    // off the slider and its slack mid-spin: the page scrolls from that notch on, the slider stays where it is
    const ImVec2 c = center();
    move(c.x + kSliderW / 2 + kSlack + 4, c.y);
    frame(-1);
    CHECK(g_page.last == 0 && scroll_y() > 0);
    float before = scroll_y();
    for (int i = 0; i < 5; ++i) frame(-1);
    CHECK(g_page.steps == -5 && scroll_y() > before);
    // the slider let go of the wheel keys: Dear ImGui's own lock holds the page's wheel now (it takes the keys for the
    // page every frame)
    CHECK(imgui_wheel_lock() && ImGui::GetKeyOwner(ImGuiKey_MouseWheelY) == page_window()->ID);

    // onto the button under the slider (4 pixels under it: inside the slack, but another item's)
    reset(120);
    rest_on_slider();
    frame(-1);
    move(center().x, g_page.other_min.y + 2);
    frame(-1);  // the button was not hovered last frame yet: one more step at most
    frame(-1);
    const int steps = g_page.steps;
    CHECK(steps == -2 || steps == -3);
    before = scroll_y();
    CHECK(before > 0);
    for (int i = 0; i < 3; ++i) frame(-1);
    CHECK(g_page.steps == steps && scroll_y() > before);

    // back onto the slider while the page still scrolls: the page keeps the wheel (it was just scrolled)
    reset(120);
    rest_on_slider();
    frame(-1);
    const ImVec2 c2 = center();
    move(c2.x, c2.y + 60);
    frame(-1);
    frame(-1);
    const int at_leave = g_page.steps;
    for (int i = 0; i < 6; ++i) {
        if (g_page.max.y > 0) move(center().x, center().y);  // follow the slider while it is on the page
        frame(-1);
    }
    CHECK(g_page.steps == at_leave);
}

static void sideways() {
    reset(120);
    rest_on_slider();
    for (int i = 0; i < 20; ++i) frame(-1, 0.3f);  // a touchpad swipe that is not quite vertical
    CHECK(g_page.steps == -20);
    CHECK(scroll_x() == 0 && scroll_y() == 0 && !imgui_wheel_lock());
    // sideways only, the slider resting under the pointer: nothing scrolls, nothing steps
    reset(120);
    rest_on_slider();
    for (int i = 0; i < 5; ++i) frame(0, 0.5f);
    CHECK(g_page.steps == 0 && scroll_x() == 0 && !imgui_wheel_lock());
}

static void scrolled_past() {
    // the page scrolls under a resting pointer, the slider passing under it: never changed
    reset(400);
    move(140, 150);
    idle(300);
    bool passed = false;
    int frames = 0;
    for (; frames < 80; ++frames) {
        frame(-0.25f);
        passed = passed || g_page.hovered;
        if (g_page.hovered && frames > 3) break;  // stop the swipe with the slider under the pointer
    }
    CHECK(passed && g_page.steps == 0 && scroll_y() > 0);
    CHECK(imgui_wheel_lock());
    // a notch 100 ms after the page stopped, the pointer still on the slider: the page's (Dear ImGui's lock, and the rule)
    idle(100);
    float before = scroll_y();
    frame(-1);
    CHECK(g_page.steps == 0 && scroll_y() > before);

    // the same swipe, then the page left still: the slider under the resting pointer takes the next notch
    reset(400);
    move(140, 150);
    idle(300);
    for (int i = 0; i < 80; ++i) {
        frame(-0.25f);
        if (g_page.hovered && i > 3) break;
    }
    CHECK(g_page.hovered && g_page.steps == 0);
    idle(1100);  // Dear ImGui's lock lets go 0.7 s after the last notch, then the page is still 0.2 s
    CHECK(!imgui_wheel_lock());
    before = scroll_y();
    frame(-1);
    CHECK(g_page.steps == -1 && scroll_y() == before);
}

static void pause_ends_lock() {
    reset(120);
    rest_on_slider();
    frame(-1);
    // the pointer 3 pixels under the slider (inside the slack, over nothing), then a pause of 1.1 s: the lock is over
    move(center().x, g_page.max.y + 3);
    frame();
    idle(1100);
    frame(-1);
    CHECK(g_page.steps == -1 && scroll_y() > 0);
    // the same pointer, 0.9 s: still locked in
    reset(120);
    rest_on_slider();
    frame(-1);
    move(center().x, g_page.max.y + 3);
    frame();
    idle(900);
    frame(-1);
    CHECK(g_page.steps == -2 && scroll_y() == 0);
}

static void noted_list_scroll() {
    // a list that scrolls itself (widgets_note_scroll) just moved: the first notch is the page's
    reset(120);
    rest_on_slider();
    sw::note(g_clocks, 5);
    frame(-1);
    CHECK(g_page.steps == 0 && scroll_y() > 0);
    // 200 ms after it stopped: the slider's
    reset(120);
    rest_on_slider();
    sw::note(g_clocks, 5);
    idle(250);
    frame(-1);
    CHECK(g_page.steps == -1 && scroll_y() == 0);
}

static void not_drawn() {
    // the slider not drawn for a frame mid-spin (a page change): that notch goes nowhere, and the next one asks the
    // first-notch rule again (resting, page still: the slider's)
    reset(120);
    rest_on_slider();
    frame(-1);
    g_page.draw_slider = false;
    frame(-1);
    g_page.draw_slider = true;
    CHECK(g_page.steps == -1);
    frame(-1);
    CHECK(g_page.steps == -2 && scroll_y() == 0);
}

static void gone_mid_turn() {
    // the wheel turning every frame (a touchpad, a free-spinning wheel) when the slider goes for good (its window closed):
    // the frame it went and the next one go nowhere (Dear ImGui still gives them to the slider's id), then the page scrolls
    reset(120);
    rest_on_slider();
    frame(-0.5f);
    frame(-0.5f);
    CHECK(g_page.steps == -1 && scroll_y() == 0);
    g_page.draw_slider = false;
    frame(-0.5f);
    frame(-0.5f);
    CHECK(scroll_y() == 0);
    frame(-0.5f);
    CHECK(scroll_y() > 0 && imgui_wheel_lock());
    const float before = scroll_y();
    for (int i = 0; i < 4; ++i) frame(-0.5f);
    CHECK(scroll_y() > before && g_page.steps == -1);
    // one frame missed, the wheel turning every frame: still the slider's when it is back (the first notch's rule)
    reset(120);
    rest_on_slider();
    frame(-1);
    g_page.draw_slider = false;
    frame(-1);
    g_page.draw_slider = true;
    for (int i = 0; i < 4; ++i) frame(-1);
    CHECK(g_page.steps == -5 && scroll_y() == 0);
}

static void two_sliders() {
    // a second slider 4 pixels under the first (inside the first's slack): mid-turn, the pointer moving onto it (well past
    // the rest circle) hands the wheel to the page within a frame; the second never steps
    reset(120, true);
    rest_on_slider();
    for (int i = 0; i < 3; ++i) frame(-1);
    CHECK(g_page.steps == -3);
    move(center().x, g_page.other_min.y + 2);
    frame(-1);  // the second was not hovered last frame yet: the first may take this one
    frame(-1);
    const int steps = g_page.steps;
    CHECK(steps == -4 || steps == -5);
    float before = scroll_y();
    for (int i = 0; i < 4; ++i) frame(-1);
    CHECK(g_page.steps == steps && g_page.other_steps == 0 && scroll_y() > before);
    // the page back where it was; resting on the second, the page still for a while: it takes the next notch, the first
    // does not
    g_page.set_scroll = 0;
    idle(100);
    move((g_page.other_min.x + g_page.other_max.x) / 2, (g_page.other_min.y + g_page.other_max.y) / 2);
    idle(1100);
    before = scroll_y();
    frame(-1);
    CHECK(g_page.other_steps == -1 && g_page.steps == steps && scroll_y() == before);
}

static void scaled() {
    // UI scale 2: 16 pixels of slack. 12 pixels right of the slider's edge (over nothing) stays locked in; at scale 1 it
    // lets go
    for (float scale : {2.0f, 1.0f}) {
        reset(120, false, scale);
        rest_on_slider();
        frame(-1);
        move(g_page.max.x + 12, center().y);
        for (int i = 0; i < 3; ++i) frame(-1);
        if (scale == 2) CHECK(g_page.steps == -4 && scroll_y() == 0);
        else CHECK(g_page.steps == -1 && scroll_y() > 0);
    }
}

int main() {
    first_notch_and_jitter();
    fast_spin_near_edges();
    pointer_leaves();
    sideways();
    scrolled_past();
    pause_ends_lock();
    noted_list_scroll();
    not_drawn();
    gone_mid_turn();
    two_sliders();
    scaled();
    ImGui::DestroyContext();
    std::printf("wheel_lock_test: %d checks, %d failed\n", g_checks, g_fail);
    return g_fail ? 1 : 0;
}

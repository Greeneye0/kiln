// SPDX-License-Identifier: MIT
// One press of Esc / B, one effect, when Dear ImGui closed one of its own pop-ups with it (popup_back.h, GitHub kiln#182),
// on a headless Dear ImGui context under ASan/UBSan, with the navigation flags kiln.ui sets (keyboard and gamepad) and the
// frame order build_frame keeps (popups_open, NewFrame, keep_popup_press, then the readers). Read as Kiln.Ui reads them
// (kiln.ui's key_pressed slot, with and without a claim): with nothing open Esc and B reach the readers (the Kiln menu
// closes on them); a combo's list open: ImGui closes it and the readers see no press, the next press is theirs; the same
// for B; a modal pop-up ImGui does not close: the press is the readers' (the modal's own Back answers it); the press that
// only clears the focus or leaves a child window locks nothing.
#include "../draw_slots.h"
#include "../popup_back.h"
#include <cstdio>
#include <cstring>

namespace kui {
bool drawing = false;
bool in_frame() { return drawing; }
void style_push(uint32_t) {}
void style_pop() {}
bool style_push_font(uint32_t) { return false; }
void image_draw(KilnHandle, float, float) {}
bool image_button(const char*, KilnHandle, float, float) { return false; }
}  // namespace kui

static int g_fail = 0, g_checks = 0;
#define CHECK(cond)                                                     \
    do {                                                                \
        ++g_checks;                                                     \
        if (!(cond)) {                                                  \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
            ++g_fail;                                                   \
        }                                                               \
    } while (0)

// What one overlay frame's readers saw after NewFrame (kiln.ui's key_pressed slot as UiDraw.KeyPressed calls it).
struct Seen {
    bool kept = false;       // keep_popup_press locked the press
    bool esc = false, b = false, x1 = false, x2 = false;
    bool esc_claim = false, b_claim = false, x1_claim = false, x2_claim = false;  // UiDraw.KeyPressed(..., claim: true)
    int open = 0;            // ImGui's open pop-ups after the frame
};

constexpr uint32_t kKeyMouseBack = 49u;
constexpr uint32_t kKeyMouseForward = 54u;

enum class Open { none, list, modal, combo, nested, modal_list };

// One frame the way build_frame runs it: the Kiln menu's window with a row and a combo; `open` opens a list (a combo's) or a
// modal question this frame; `child`: the row is inside a child window (a page's scrolling region); `focus`: the keyboard
// and controller focus is asked for the row (it lands at the next frame's start).
static Seen frame(Open open = Open::none, bool child = false, bool claim = false, bool focus = false) {
    Seen s;
    ImGui::GetIO().DeltaTime = 1.0f / 60;
    const int before = kui::back::popups_open();
    ImGui::NewFrame();
    s.kept = kui::back::keep_popup_press(before);
    kui::drawing = true;
    if (claim) {
        s.esc_claim = kui_draw::t_key_pressed(KILN_UI_KEY_ESCAPE, KILN_UI_KEYQ_CLAIM);
        s.b_claim = kui_draw::t_key_pressed(KILN_UI_KEY_GAMEPAD_B, KILN_UI_KEYQ_CLAIM);
        s.x1_claim = kui_draw::t_key_pressed(kKeyMouseBack, KILN_UI_KEYQ_CLAIM);
        s.x2_claim = kui_draw::t_key_pressed(kKeyMouseForward, KILN_UI_KEYQ_CLAIM);
    }
    s.esc = kui_draw::t_key_pressed(KILN_UI_KEY_ESCAPE, 0);
    s.b = kui_draw::t_key_pressed(KILN_UI_KEY_GAMEPAD_B, 0);
    s.x1 = kui_draw::t_key_pressed(kKeyMouseBack, 0);
    s.x2 = kui_draw::t_key_pressed(kKeyMouseForward, 0);
    ImGui::SetNextWindowPos(ImVec2(0, 0));
    ImGui::SetNextWindowSize(ImVec2(600, 400));
    ImGui::Begin("Kiln###kiln.shell", nullptr, ImGuiWindowFlags_NoSavedSettings);
    if (child) ImGui::BeginChild("page", ImVec2(300, 200));
    if (focus) ImGui::SetKeyboardFocusHere();
    ImGui::Button("row");
    if (child) ImGui::EndChild();
    // Exercise a real Combo as well as BeginPopup: the latter also models mods' own popups in this shared context.
    if (open == Open::combo) GImGui->NavActivateId = GImGui->NavActivateDownId = ImGui::GetID("Device");
    if (ImGui::BeginCombo("Device", "Auto")) {
        ImGui::Selectable("Auto");
        ImGui::Selectable("Xbox");
        ImGui::EndCombo();
    }
    if (open == Open::list || open == Open::nested) ImGui::OpenPopup("##ComboList");
    if (open == Open::modal || open == Open::modal_list) ImGui::OpenPopup("Disable?");
    if (ImGui::BeginPopup("##ComboList")) {
        ImGui::Selectable("Auto");
        ImGui::Selectable("Xbox");
        if (open == Open::nested) ImGui::OpenPopup("child");
        if (ImGui::BeginPopup("child")) {
            ImGui::Selectable("Nested option");
            ImGui::EndPopup();
        }
        ImGui::EndPopup();
    }
    if (ImGui::BeginPopupModal("Disable?", nullptr, ImGuiWindowFlags_AlwaysAutoResize)) {
        ImGui::Text("Switch it off?");
        if (open == Open::modal_list) ImGui::OpenPopup("options");
        if (ImGui::BeginPopup("options")) {
            ImGui::Selectable("Modal option");
            ImGui::EndPopup();
        }
        ImGui::EndPopup();
    }
    ImGui::End();
    kui::drawing = false;
    ImGui::Render();
    s.open = kui::back::popups_open();
    return s;
}

// One press: down for a frame (what it saw), then up for a frame.
static Seen press(ImGuiKey key, Open open = Open::none, bool child = false, bool claim = false) {
    ImGui::GetIO().AddKeyEvent(key, true);
    const Seen s = frame(open, child, claim);
    ImGui::GetIO().AddKeyEvent(key, false);
    frame(Open::none, child);
    return s;
}

// One Mouse4 press (with optional Shift modifier): down for a frame, then up for a frame.
static Seen press_mouse_back(bool shift = false, Open open = Open::none, bool child = false, bool claim = false) {
    ImGuiIO& io = ImGui::GetIO();
    if (shift) io.AddKeyEvent(ImGuiMod_Shift, true);
    io.AddMouseButtonEvent(3, true);
    const Seen s = frame(open, child, claim);
    io.AddMouseButtonEvent(3, false);
    if (shift) io.AddKeyEvent(ImGuiMod_Shift, false);
    frame(Open::none, child);
    return s;
}

// One Mouse5 press (with optional modifier): down for a frame, then up for a frame.
static Seen press_mouse_forward(ImGuiKey mod = ImGuiKey_None, Open open = Open::none, bool child = false, bool claim = false) {
    ImGuiIO& io = ImGui::GetIO();
    if (mod != ImGuiKey_None) io.AddKeyEvent(mod, true);
    io.AddMouseButtonEvent(4, true);
    const Seen s = frame(open, child, claim);
    io.AddMouseButtonEvent(4, false);
    if (mod != ImGuiKey_None) io.AddKeyEvent(mod, false);
    frame(Open::none, child);
    return s;
}

static void open_list() {
    frame(Open::list);
    frame();
    CHECK(kui::back::popups_open() == 1);
}


// The d-pad keys (the next release): UiDraw.KeyPressed(UiKey.GamepadDpad*) reads the pad; with a claim ImGui's own navigation
// does not see the press, so a widget that adjusts with the d-pad (the colour picker) does not also move the focus.
struct PadFrame {
    bool     down = false;   // the reader saw the d-pad's Down go down this frame
    ImGuiID  nav = 0;        // ImGui's navigation focus after the frame
};

static PadFrame pad_frame(bool claim, bool focus_one = false) {
    PadFrame p;
    ImGui::GetIO().DeltaTime = 1.0f / 60;
    ImGui::NewFrame();
    kui::drawing = true;
    p.down = kui_draw::t_key_pressed(KILN_UI_KEY_GAMEPAD_DPAD_DOWN, claim ? uint32_t(KILN_UI_KEYQ_CLAIM) : 0u);
    ImGui::SetNextWindowPos(ImVec2(0, 0));
    ImGui::SetNextWindowSize(ImVec2(300, 200));
    ImGui::Begin("Pad###kiln.pad", nullptr, ImGuiWindowFlags_NoSavedSettings);
    if (focus_one) ImGui::SetKeyboardFocusHere();
    ImGui::Button("one");
    ImGui::Button("two");
    ImGui::End();
    kui::drawing = false;
    ImGui::Render();
    p.nav = GImGui->NavId;
    return p;
}

static void test_dpad_keys() {
    // the four ids read the four d-pad keys (the same ImGui key the pad feed sets) and nothing else
    const uint32_t ids[4] = {KILN_UI_KEY_GAMEPAD_DPAD_UP, KILN_UI_KEY_GAMEPAD_DPAD_DOWN, KILN_UI_KEY_GAMEPAD_DPAD_LEFT,
                             KILN_UI_KEY_GAMEPAD_DPAD_RIGHT};
    const ImGuiKey keys[4] = {ImGuiKey_GamepadDpadUp, ImGuiKey_GamepadDpadDown, ImGuiKey_GamepadDpadLeft, ImGuiKey_GamepadDpadRight};
    for (int i = 0; i < 4; ++i) {
        ImGui::GetIO().AddKeyEvent(keys[i], true);
        ImGui::GetIO().DeltaTime = 1.0f / 60;
        ImGui::NewFrame();
        kui::drawing = true;
        for (int j = 0; j < 4; ++j) CHECK(kui_draw::t_key_pressed(ids[j], 0) == (i == j));
        CHECK(!kui_draw::t_key_pressed(KILN_UI_KEY_LEFT, 0));  // the arrow keys are another key
        kui::drawing = false;
        ImGui::Begin("x");
        ImGui::End();
        ImGui::Render();
        ImGui::GetIO().AddKeyEvent(keys[i], false);
        frame();
    }

    // focus on "one": a d-pad Down nobody claims moves ImGui's focus to "two"; a claimed one (claimed every frame, as a
    // widget does) reaches the reader and leaves the focus where it is
    pad_frame(false, true);
    pad_frame(false);
    pad_frame(false);
    const ImGuiID one = GImGui->NavId;
    CHECK(one != 0);
    ImGui::GetIO().AddKeyEvent(ImGuiKey_GamepadDpadDown, true);
    PadFrame p = pad_frame(false);
    CHECK(p.down);
    ImGui::GetIO().AddKeyEvent(ImGuiKey_GamepadDpadDown, false);
    pad_frame(false);
    p = pad_frame(false);
    CHECK(p.nav != one);

    pad_frame(false, true);
    pad_frame(true);
    pad_frame(true);
    CHECK(GImGui->NavId == one);
    ImGui::GetIO().AddKeyEvent(ImGuiKey_GamepadDpadDown, true);
    p = pad_frame(true);
    CHECK(p.down);
    ImGui::GetIO().AddKeyEvent(ImGuiKey_GamepadDpadDown, false);
    pad_frame(true);
    p = pad_frame(true);
    CHECK(p.nav == one);
}

int main() {
    // outside any context: nothing open, nothing locked
    CHECK(kui::back::popups_open() == 0);
    CHECK(!kui::back::keep_popup_press(1));

    ImGui::CreateContext();
    ImGuiIO& io = ImGui::GetIO();
    io.IniFilename = nullptr;
    io.DisplaySize = ImVec2(1280, 720);
    io.ConfigFlags |= ImGuiConfigFlags_NavEnableKeyboard | ImGuiConfigFlags_NavEnableGamepad;  // as kiln.ui (ui.cpp)
    io.BackendFlags |= ImGuiBackendFlags_HasGamepad;                                         // as feed_pad (input.cpp)
    unsigned char* pixels = nullptr;
    int fw = 0, fh = 0;
    io.Fonts->AddFontDefault();
    io.Fonts->GetTexDataAsRGBA32(&pixels, &fw, &fh);
    frame();
    frame();

    // nothing open: Esc and B reach every reader (the Kiln menu closes on them)
    Seen s = press(ImGuiKey_Escape);
    CHECK(!s.kept && s.esc && !s.b);
    s = press(ImGuiKey_GamepadFaceRight);
    CHECK(!s.kept && s.b && !s.esc);

    // a combo's list open: Esc closes the list only; the readers see no press (the menu stays), then the next press is theirs
    open_list();
    s = press(ImGuiKey_Escape, Open::none, false, true);
    CHECK(s.kept);
    CHECK(s.open == 0);
    CHECK(!s.esc && !s.b);
    CHECK(!s.esc_claim);  // locked for a claimant too
    s = press(ImGuiKey_Escape);
    CHECK(!s.kept && s.esc);

    // the same with the controller's B
    open_list();
    s = press(ImGuiKey_GamepadFaceRight);
    CHECK(s.kept);
    CHECK(s.open == 0);
    CHECK(!s.b && !s.esc);
    s = press(ImGuiKey_GamepadFaceRight);
    CHECK(!s.kept && s.b);

    // the focus in a child window (a page's scrolling region): ImGui leaves the child, nothing is locked, the press is Back
    frame(Open::none, true, false, true);
    frame(Open::none, true);
    CHECK(GImGui->NavWindow && (GImGui->NavWindow->Flags & ImGuiWindowFlags_ChildWindow));
    s = press(ImGuiKey_GamepadFaceRight, Open::none, true);
    CHECK(!s.kept && s.b);
    s = press(ImGuiKey_Escape, Open::none, true);
    CHECK(!s.kept && s.esc);

    // Actual Combo cancellation and a claimant of either key; the lock ends next frame even while the key is held.
    for (ImGuiKey key : {ImGuiKey_Escape, ImGuiKey_GamepadFaceRight}) {
        frame(Open::combo);
        frame();
        CHECK(kui::back::popups_open() == 1);
        io.AddKeyEvent(key, true);
        s = frame(Open::none, false, true);
        CHECK(s.kept && s.open == 0);
        CHECK(!s.esc && !s.b && !s.esc_claim && !s.b_claim);
        s = frame();
        CHECK(!s.kept && !kui::back::locked(key));
        io.AddKeyEvent(key, false);
        frame();
        s = press(key);
        CHECK(!s.kept && (key == ImGuiKey_Escape ? s.esc : s.b));
    }

    // Nested BeginPopup (including a mod's own popup): each press removes only the top popup, not its parent/menu.
    frame(Open::nested);
    frame();
    CHECK(kui::back::popups_open() == 2);
    s = press(ImGuiKey_Escape);
    CHECK(s.kept && s.open == 1 && !s.esc && !s.b);
    s = press(ImGuiKey_GamepadFaceRight);
    CHECK(s.kept && s.open == 0 && !s.esc && !s.b);
    s = press(ImGuiKey_Escape);
    CHECK(!s.kept && s.esc);

    // A popup closed by code without a cancel press never locks keys, nor does the later genuine Escape.
    open_list();
    ImGui::ClosePopupToLevel(0, true);
    s = frame();
    CHECK(!s.kept && !kui::back::locked(ImGuiKey_Escape) && !kui::back::locked(ImGuiKey_GamepadFaceRight));
    s = press(ImGuiKey_Escape);
    CHECK(!s.kept && s.esc);

    // A non-modal popup above a modal takes the first B; the next B belongs to the modal's own Back.
    frame(Open::modal_list);
    frame();
    CHECK(kui::back::popups_open() == 2);
    s = press(ImGuiKey_GamepadFaceRight, Open::none, false, true);
    CHECK(s.kept && s.open == 1 && !s.esc && !s.b && !s.esc_claim && !s.b_claim);
    s = press(ImGuiKey_GamepadFaceRight);
    CHECK(!s.kept && s.open == 1 && s.b);
    ImGui::ClosePopupToLevel(0, true);
    frame();

    // a modal question: ImGui does not close it, so the press is the readers' (the question's own Back answers it)
    frame(Open::modal);
    frame();
    CHECK(kui::back::popups_open() == 1);
    s = press(ImGuiKey_Escape);
    CHECK(!s.kept && s.esc);
    CHECK(s.open == 1);
    ImGui::ClosePopupToLevel(0, true);
    frame();

    // Mouse4 (XBUTTON1) Back: plain Mouse4 reaches readers with nothing open; Shift+Mouse4 never acts as Back
    s = press_mouse_back(false, Open::none, false, true);
    CHECK(!s.kept && s.x1 && s.x1_claim && !s.esc && !s.b);
    s = press_mouse_back(true, Open::none, false, true);
    CHECK(!s.kept && !s.x1 && !s.x1_claim);

    // Non-modal popup open: plain Mouse4 closes only the popup and locks Back for that frame; Shift+Mouse4 leaves it
    open_list();
    s = press_mouse_back(true, Open::none, false, true);
    CHECK(!s.kept && s.open == 1 && !s.x1 && !s.x1_claim);
    s = press_mouse_back(false, Open::none, false, true);
    CHECK(s.kept && s.open == 0 && !s.x1 && !s.x1_claim && !s.esc && !s.b);
    s = press_mouse_back(false, Open::none, false, true);
    CHECK(!s.kept && s.x1 && s.x1_claim);

    // Nested non-modal popups: plain Mouse4 unwinds one popup per click; modal + list unwinds list then hands Mouse4 to modal
    frame(Open::nested);
    frame();
    CHECK(kui::back::popups_open() == 2);
    s = press_mouse_back();
    CHECK(s.kept && s.open == 1 && !s.x1);
    s = press_mouse_back();
    CHECK(s.kept && s.open == 0 && !s.x1);
    frame(Open::modal_list);
    frame();
    CHECK(kui::back::popups_open() == 2);
    s = press_mouse_back(false, Open::none, false, true);
    CHECK(s.kept && s.open == 1 && !s.x1 && !s.x1_claim);
    s = press_mouse_back(false, Open::none, false, true);
    CHECK(!s.kept && s.open == 1 && s.x1 && s.x1_claim);
    ImGui::ClosePopupToLevel(0, true);
    frame();

    // Rapid Mouse4 double-click arriving within a single frame batch: ImGui trickles both presses so neither is dropped.
    io.AddMouseButtonEvent(3, true);
    io.AddMouseButtonEvent(3, false);
    io.AddMouseButtonEvent(3, true);
    io.AddMouseButtonEvent(3, false);
    int seen_x1 = 0;
    for (int i = 0; i < 6; ++i) {
        s = frame();
        if (s.x1) ++seen_x1;
    }
    CHECK(seen_x1 == 2);

    // Non-claiming Mouse4 readers (KilnShell, UiPanelFocus, UrlPromptDialog) run every frame without stealing
    // ImGuiKeyOwner_NoOwner, so keep_popup_press continues closing non-modal popups across consecutive frames.
    frame(Open::list);
    frame(Open::none, false, false);
    CHECK(kui::back::popups_open() == 1);
    io.AddMouseButtonEvent(3, true);
    s = frame(Open::none, false, false);
    io.AddMouseButtonEvent(3, false);
    frame(Open::none, false, false);
    CHECK(s.kept && s.open == 0 && !s.x1 && !s.x1_claim);
    io.AddMouseButtonEvent(3, true);
    s = frame(Open::none, false, false);
    io.AddMouseButtonEvent(3, false);
    frame(Open::none, false, false);
    CHECK(!s.kept && s.x1);

    // Mouse5 (XBUTTON2) Forward: plain Mouse5 reaches readers when no popup is open; modifier chords are ignored.
    s = press_mouse_forward(ImGuiKey_None, Open::none, false, true);
    CHECK(!s.kept && s.x2 && s.x2_claim && !s.x1 && !s.esc && !s.b);
    for (ImGuiKey mod : {ImGuiMod_Shift, ImGuiMod_Ctrl, ImGuiMod_Alt}) {
        s = press_mouse_forward(mod, Open::none, false, true);
        CHECK(!s.kept && !s.x2 && !s.x2_claim);
    }

    // While any popup or modal is open, Mouse5 does nothing and leaves the popup open; closing the popup unlocks Mouse5.
    open_list();
    s = press_mouse_forward(ImGuiKey_None, Open::none, false, true);
    CHECK(!s.kept && s.open == 1 && !s.x2 && !s.x2_claim);
    // On the frame Mouse4 closes the popup, keep_popup_press also locks Mouse5.
    io.AddMouseButtonEvent(3, true);
    io.AddMouseButtonEvent(4, true);
    s = frame(Open::none, false, true);
    io.AddMouseButtonEvent(3, false);
    io.AddMouseButtonEvent(4, false);
    frame();
    CHECK(s.kept && s.open == 0 && !s.x1 && !s.x2 && !s.x2_claim);
    s = press_mouse_forward(ImGuiKey_None, Open::none, false, true);
    CHECK(!s.kept && s.x2 && s.x2_claim);

    frame(Open::modal);
    frame();
    CHECK(kui::back::popups_open() == 1);
    s = press_mouse_forward(ImGuiKey_None, Open::none, false, true);
    CHECK(!s.kept && s.open == 1 && !s.x2 && !s.x2_claim);
    ImGui::ClosePopupToLevel(0, true);
    frame();

    // Rapid Mouse5 double-click arriving in one frame batch: ImGui trickles both presses cleanly.
    io.AddMouseButtonEvent(4, true);
    io.AddMouseButtonEvent(4, false);
    io.AddMouseButtonEvent(4, true);
    io.AddMouseButtonEvent(4, false);
    int seen_x2 = 0;
    for (int i = 0; i < 6; ++i) {
        s = frame();
        if (s.x2) ++seen_x2;
    }
    CHECK(seen_x2 == 2);

    test_dpad_keys();

    ImGui::DestroyContext();
    std::printf("popup_back: %d checks, %d failed\n", g_checks, g_fail);
    return g_fail ? 1 : 0;
}

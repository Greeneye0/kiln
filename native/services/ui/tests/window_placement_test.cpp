// SPDX-License-Identifier: MIT
// Kiln.Ui must ignore the hidden measurement rect, even when Begin returns true.
// Check both the real pivot calculation and the window_state flags the managed frame consumes.
#include "../draw_slots.h"
#include <cassert>
#include <cstdio>

namespace kui {
bool in_frame() { return true; }
void style_push(uint32_t) {}
void style_pop() {}
bool style_push_font(uint32_t) { return false; }
void image_draw(KilnHandle, float, float) {}
bool image_button(const char*, KilnHandle, float, float) { return false; }
}  // namespace kui

static_assert(KILN_UI_WINDOW_STATE_HIDDEN == 8u);

int main() {
    ImGui::CreateContext();
    ImGuiIO& io = ImGui::GetIO();
    io.IniFilename = nullptr;
    io.DisplaySize = ImVec2(800, 600);
    unsigned char* pixels = nullptr;
    int width = 0, height = 0;
    io.Fonts->GetTexDataAsRGBA32(&pixels, &width, &height);
    assert(ImHashStr("Ore####kiln.w1") != ImHashStr("###kiln.w1"));
    assert(ImHashStr("Ore# ###kiln.w1") == ImHashStr("###kiln.w1"));
    int mismatches = 0;
    for (int i = 0; i < 3; ++i) {
        ImGui::NewFrame();
        ImGui::SetNextWindowPos(ImVec2(700, 500), ImGuiCond_Appearing, ImVec2(1, 1));
        const bool begun = ImGui::Begin("Shelf###kiln.w1", nullptr, ImGuiWindowFlags_AlwaysAutoResize | ImGuiWindowFlags_NoSavedSettings);
        assert(begun);
        ImGui::Dummy(ImVec2(310, 220));
        KilnUiWindowState s{};
        s.size = sizeof s;
        assert(kui_draw::t_window_state({}, &s));
        const bool hidden = ImGui::GetCurrentWindow()->Hidden;
        assert(hidden == (i == 0));
        if (((s.flags & KILN_UI_WINDOW_STATE_HIDDEN) != 0) != hidden) ++mismatches;
        if (!hidden) {
            assert(s.width >= 310 && s.height >= 220);
            assert(s.x + s.width == 700 && s.y + s.height == 500);
        }
        ImGui::End();
        ImGui::Render();
    }
    ImGui::DestroyContext();
    std::printf("window_placement_test: 3 frames, %d hidden-state mismatches\n", mismatches);
    return mismatches != 0;
}

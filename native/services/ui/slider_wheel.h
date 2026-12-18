// SPDX-License-Identifier: MIT
// A slider's mouse wheel against Dear ImGui (widgets_core.cpp's slider_impl; tests/wheel_lock_test.cpp plays it on a
// headless Dear ImGui context): the clocks the owner's rule reads (where the pointer settled, when each scroll region
// around the slider last moved, the regions that note their own scrolling, Dear ImGui's own wheel lock), the claim
// (widgets_state.h claim_wheel), the wheel keys' ownership that keeps Dear ImGui from also scrolling the page, and the
// wheel handed back to the page when the slider lets go of it mid-turn. Render thread.
//
// Dear ImGui 1.93's wheel, as this relies on it (imgui.cpp UpdateKeyboardInputs, UpdateMouseWheel):
//  - NewFrame scrolls the window under the pointer by the wheel unless another owner holds ImGuiKey_MouseWheelY that
//    frame. SetKeyOwner(key, id) in frame N makes id the owner in N and N+1, and on while the key stays down (frames in
//    a row with the wheel turning).
//  - Once NewFrame scrolled a window it locks onto it (WheelingWindow) until 0.7 s after the last notch, or until the
//    pointer moves more than MouseDragThreshold, and while locked it takes MouseWheelX and MouseWheelY for that window in
//    EVERY NewFrame. So a slider that lets go of the wheel for one frame mid-turn loses the rest of the turn to the page
//    (0.2.0-dev.33.7's lock let go when the pointer crossed the slider's edge by a pixel, or the page moved under it).
//    The lock-in holds the wheel through small movements, and a slider holding the wheel holds both wheel keys: a
//    sideways part of a touchpad's swipe would otherwise scroll a window horizontally and start Dear ImGui's lock.
#pragma once
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <unordered_map>

#include "imgui.h"
#include "imgui_internal.h"
#include "widgets_state.h"

namespace kui::slider_wheel {

// A scroll region around a slider: its last scroll position and when it last moved.
struct Seen {
    float y = 0;
    double moved = -1e9;
    int frame = 0;  // the frame it was last looked at
};

// The rule's clocks (Dear ImGui time, ms): one set for the overlay (widgets_core.cpp), one per test.
struct Clocks {
    wstate::PointerRest rest;                   // where the pointer settled
    int pointer_frame = -1;                     // the frame the pointer was last looked at
    std::unordered_map<ImGuiID, Seen> scrolls;  // each scroll region around a slider drawn
    std::unordered_map<uint32_t, double> noted; // regions that scroll themselves (widgets_note_scroll), when they last did
    double wheeling = -1e9;                     // when Dear ImGui's own wheel lock was last seen
    int scrolls_frame = -1;                     // the frame the old entries were last pruned
    ImGuiID holder = 0;                         // the slider that last took the wheel keys (take), 0: none
    int holder_seen = -1;                       // the last frame that slider was drawn (asked take)
};

inline double now_ms() { return ImGui::GetTime() * 1000.0; }  // Dear ImGui time: a test steps it too

// A region that scrolls itself (not through a Dear ImGui window's scroll) moved now.
inline void note(Clocks& c, uint32_t region) { c.noted[region] = now_ms(); }

// The clocks, before a slider asks: the pointer and Dear ImGui's wheel lock once a frame; the scroll regions from `win`
// out to its top-level window. rest_px: how far the pointer may wander and still rest (kPointerRestUnits at the scale).
inline void watch(Clocks& c, ImGuiWindow* win, float rest_px) {
    ImGuiContext& g = *GImGui;
    const double now = now_ms();
    if (c.pointer_frame != g.FrameCount) {
        const bool gap = c.pointer_frame != g.FrameCount - 1;  // frames that drew no slider since the last look
        c.pointer_frame = g.FrameCount;
        c.rest.see(ImGui::IsMousePosValid(), g.IO.MousePos.x, g.IO.MousePos.y, now, rest_px);
        // Dear ImGui's stationary clock ran in those frames (2 pixels a frame): a pointer that moved then has not rested
        if (gap) c.rest.moved = std::max(c.rest.moved, now - static_cast<double>(std::max(0.0f, g.MouseStationaryTimer)) * 1000.0);
        if (g.WheelingWindow) c.wheeling = now;  // it takes the wheel keys for its window: no slider gets them meanwhile
    }
    if (c.scrolls_frame != g.FrameCount) {  // forget what the rule no longer looks at: closed windows, old noted scrolls
        c.scrolls_frame = g.FrameCount;
        if (c.scrolls.size() > 64)
            std::erase_if(c.scrolls, [&](const auto& e) { return g.FrameCount - e.second.frame > 600; });
        std::erase_if(c.noted, [&](const auto& e) { return now - e.second > 10 * wstate::kWheelQuietMs; });
    }
    for (ImGuiWindow* w = win; w; w = w->ParentWindow) {
        Seen& s = c.scrolls[w->ID];
        s.frame = g.FrameCount;
        if (s.y != w->Scroll.y) {
            s.y = w->Scroll.y;
            s.moved = now;
        }
        if (g.WheelingWindow == w) s.moved = now;
        if (!(w->Flags & ImGuiWindowFlags_ChildWindow)) break;
    }
}

// When the page around `win` last moved: its scroll regions, a noted region, Dear ImGui's wheel lock.
inline double region_moved(const Clocks& c, ImGuiWindow* win) {
    double t = c.wheeling;
    for (ImGuiWindow* w = win; w; w = w->ParentWindow) {
        auto it = c.scrolls.find(w->ID);
        if (it != c.scrolls.end()) t = std::max(t, it->second.moved);
        if (!(w->Flags & ImGuiWindowFlags_ChildWindow)) break;
    }
    for (const auto& [id, at] : c.noted) t = std::max(t, at);
    return t;
}

// One slider, as slider_impl knows it this frame.
struct Slider {
    ImGuiID id = 0;
    ImVec2 min, max;         // its rectangle, screen pixels
    bool can_wheel = false;  // it takes the wheel now: enabled, not a specimen, not typed in or dragged, the app has focus
    bool hovered = false;    // Dear ImGui's hover of its item
    bool busy = false;       // typed in, about to be, or dragged: the wheel goes nowhere, not to the page either
    float slack_px = 0;      // kWheelSlackUnits at its scale
};

// The pointer is near the slider for a lock already in: on its rectangle, or within the slack around it over nothing
// else (no other item was under the pointer last frame), in the slider's own window.
inline bool near_slider(const Slider& s) {
    ImGuiContext& g = *GImGui;
    if (!s.can_wheel || !ImGui::IsWindowHovered()) return false;
    if (ImGui::IsMouseHoveringRect(s.min, s.max)) return true;
    const float k = s.slack_px;
    const ImGuiID other = g.HoveredIdPreviousFrame;
    return (other == 0 || other == s.id) && ImGui::IsMouseHoveringRect(ImVec2(s.min.x - k, s.min.y - k), ImVec2(s.max.x + k, s.max.y + k));
}

// This frame's wheel for the slider: whole notches (up = +1), 0 when it does not have the wheel. When it had the wheel
// last frame and lets go of it now with the wheel turning, the page scrolls as Dear ImGui would have scrolled it.
inline int take(Clocks& c, wstate::Anim& a, const Slider& s) {
    ImGuiContext& g = *GImGui;
    const double now = now_ms();
    const float delta = g.IO.MouseWheel;
    const bool raw_owned = s.id != 0 && ImGui::GetKeyOwner(ImGuiKey_MouseWheelY) == s.id;
    const bool owned = s.can_wheel && raw_owned;
    if (s.id != 0 && s.id == c.holder) c.holder_seen = g.FrameCount;
    const bool over = s.can_wheel && s.hovered && ImGui::IsMouseHoveringRect(s.min, s.max);
    const bool claim = wstate::claim_wheel(a, g.FrameCount, over, near_slider(s), owned, delta, now, c.rest.moved,
                                           region_moved(c, g.CurrentWindow));
    if (s.can_wheel && claim) {
        int n = 0;
        if (owned && std::isfinite(delta) && delta != 0) n = wstate::wheel_notches(delta, a.wheel);
        // this frame's and the next frame's wheel are the slider's, sideways too (a touchpad's swipe is never quite straight)
        ImGui::SetKeyOwner(ImGuiKey_MouseWheelY, s.id);
        ImGui::SetKeyOwner(ImGuiKey_MouseWheelX, s.id);
        c.holder = s.id, c.holder_seen = g.FrameCount;
        return n;
    }
    if (wstate::fallback_wheel_scroll(raw_owned, false, s.busy, false, false, false, g.IO.AppFocusLost, g.IO.AppAcceptingEvents,
                                      delta)) {
        // it held this frame's wheel but lets go (the pointer left, a pause, disabled): scroll what the page's wheel would
        // (Dear ImGui's choice: the hovered window, else the first parent that can scroll, by its vertical step) and start
        // that region's quiet clock even at its ends (0, ScrollMax). The scroll lands now (Begin clamps it next frame): the
        // next frame's notch is Dear ImGui's, which scrolls from Scroll, and would overwrite a SetScrollY target.
        ImGuiWindow* win = g.HoveredWindow;
        while (win && (win->ScrollMax.y == 0.0f || (win->Flags & (ImGuiWindowFlags_NoScrollWithMouse | ImGuiWindowFlags_NoMouseInputs))) &&
               (win->Flags & ImGuiWindowFlags_ChildWindow))
            win = win->ParentWindow;
        if (win && win->ScrollMax.y != 0.0f && !(win->Flags & (ImGuiWindowFlags_NoScrollWithMouse | ImGuiWindowFlags_NoMouseInputs))) {
            const float step_px = ImTrunc(ImMin(5 * win->FontRefSize, win->InnerRect.GetHeight() * 0.67f));
            win->Scroll.y = ImClamp(win->Scroll.y - delta * step_px, 0.0f, win->ScrollMax.y);
            c.scrolls[win->ID].moved = now;
        }
    }
    if (raw_owned && !s.busy) {
        // let go of the wheel keys now: while the wheel turns every frame Dear ImGui would keep them the slider's (a key's
        // owner lasts while it is down), and a slider that scrolled out of sight (not drawn, never asking) would hold the
        // page still until the wheel paused. Typed in or dragged, the wheel goes nowhere until then.
        ImGui::SetKeyOwner(ImGuiKey_MouseWheelY, ImGuiKeyOwner_NoOwner);
        ImGui::SetKeyOwner(ImGuiKey_MouseWheelX, ImGuiKeyOwner_NoOwner);
        if (c.holder == s.id) c.holder = 0;
    }
    return 0;
}

// The frame's end (widgets_frame_end, after every window): a slider that held the wheel keys and was not drawn this frame
// nor the last (its window closed, its page changed, it scrolled out of sight) lets go of them here. Dear ImGui keeps a
// key's owner while the key stays down, and a touchpad or a free-spinning wheel turns it every frame: the page under the
// pointer would stay still until the wheel paused. One frame missed keeps it (a slider drawn again next frame takes the
// wheel back under the first notch's rule, as before).
inline void frame_end(Clocks& c) {
    if (!c.holder || GImGui->FrameCount - c.holder_seen < 2) return;
    for (ImGuiKey k : {ImGuiKey_MouseWheelY, ImGuiKey_MouseWheelX})
        if (ImGui::GetKeyOwner(k) == c.holder) ImGui::SetKeyOwner(k, ImGuiKeyOwner_NoOwner);
    c.holder = 0;
}

}  // namespace kui::slider_wheel

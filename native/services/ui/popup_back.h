// SPDX-License-Identifier: MIT
// kiln.ui: one press of Esc / B, one effect, when Dear ImGui closed one of its own pop-ups with it (GitHub kiln#182).
// Dear ImGui's navigation reads Escape and the pad's B (NavGamepadCancel) inside ImGui::NewFrame (imgui.cpp
// NavUpdateCancelRequest): it leaves an active widget, a window's menu layer or a child window, closes the top non-modal
// pop-up, or clears the focus. Everything Kiln draws reads the same press after NewFrame, and the Kiln menu (Kiln.Ui's
// shell) closes on it when nothing of its own is open. A pop-up ImGui itself closed (a combo's list: UiDraw.Combo, used by
// ShroudForge's settings in the Mods page and by server windows; a game-look drop-down's list) is a level that press closed:
// build_frame locks Escape and B for the rest of that frame (ImGuiInputFlags_LockThisFrame), so key_pressed answers false
// to every reader (the shell, pages, mods' windows, a claim) and the menu stays; the next press is theirs again. The
// focus-only outcomes (the focus cleared, a child window left) lock nothing: those presses still close the menu.
// Plain functions over the ImGui context; tests/popup_back_test.cpp plays them on a headless context.
#pragma once
#include "imgui.h"
#include "imgui_internal.h"

namespace kui::back {

/** Before ImGui::NewFrame: how many pop-ups ImGui has open (modal ones too). 0 without a context. */
inline int popups_open() {
    const ImGuiContext* g = ImGui::GetCurrentContext();
    return g ? g->OpenPopupStack.Size : 0;
}

/** The owner of a lock (ImGui key ownership): the readers see no press of a locked key in that frame. */
inline ImGuiID lock_owner() { return ImHashStr("kiln.ui.popup_back"); }

/** After ImGui::NewFrame, `before` from popups_open(): when fewer pop-ups are open and Escape, the pad's B or plain
 *  Mouse4 went down this frame as navigation reads them (no owner), Back closed one with that press: Escape, B and
 *  Mouse4 are locked for the rest of this frame. Also closes the top non-modal pop-up on plain Mouse4 when no text
 *  field or active item holds input. True when it locked them. */
inline bool keep_popup_press(int before) {
    ImGuiContext* g = ImGui::GetCurrentContext();
    if (!g) return false;
    bool mouse_closed = false;
    const ImGuiIO& io = g->IO;
    if (before > 0 && g->OpenPopupStack.Size >= before && !io.WantTextInput && !io.KeyCtrl && !io.KeyShift && !io.KeyAlt &&
        g->ActiveId == 0 && g->OpenPopupStack.Size > 0 && g->OpenPopupStack.back().Window != nullptr &&
        !(g->OpenPopupStack.back().Window->Flags & ImGuiWindowFlags_Modal) &&
        ImGui::IsKeyPressed(ImGuiKey_MouseX1, ImGuiInputFlags_None, ImGuiKeyOwner_NoOwner)) {
        ImGui::ClosePopupToLevel(g->OpenPopupStack.Size - 1, true);
        mouse_closed = true;
    }
    if (g->OpenPopupStack.Size >= before) return false;
    const bool pressed = mouse_closed ||
                         ImGui::IsKeyPressed(ImGuiKey_Escape, ImGuiInputFlags_None, ImGuiKeyOwner_NoOwner) ||
                         ImGui::IsKeyPressed(ImGuiKey_GamepadFaceRight, ImGuiInputFlags_None, ImGuiKeyOwner_NoOwner);
    if (!pressed) return false;
    ImGui::SetKeyOwner(ImGuiKey_Escape, lock_owner(), ImGuiInputFlags_LockThisFrame);
    ImGui::SetKeyOwner(ImGuiKey_GamepadFaceRight, lock_owner(), ImGuiInputFlags_LockThisFrame);
    ImGui::SetKeyOwner(ImGuiKey_MouseX1, lock_owner(), ImGuiInputFlags_LockThisFrame);
    ImGui::SetKeyOwner(ImGuiKey_MouseX2, lock_owner(), ImGuiInputFlags_LockThisFrame);
    return true;
}

/** A key locked for this frame (keep_popup_press): kiln.ui's key_pressed answers false for it, also to a claim (a claim
 *  sets the key's owner, which would lift ImGui's lock). The lock ends with the frame (ImGui's UpdateKeyboardInputs). */
inline bool locked(ImGuiKey key) {
    ImGuiContext* g = ImGui::GetCurrentContext();
    if (!g || (key != ImGuiKey_Escape && key != ImGuiKey_GamepadFaceRight && key != ImGuiKey_MouseX1 &&
               key != ImGuiKey_MouseX2))
        return false;
    const ImGuiKeyOwnerData* d = ImGui::GetKeyOwnerData(g, key);
    return d->LockThisFrame && d->OwnerCurr == lock_owner();
}

}  // namespace kui::back

// SPDX-License-Identifier: MIT
// kiln.ui's image registry over ImGui's texture list (style.cpp; image_registry_core.h's Gpu). An image's texture is an
// ImTextureData registered as a user texture: ImGui's Vulkan backend creates, uploads and destroys it while it records a
// frame, and changes its Status and TexID then (vk.cpp's draw, under vk.cpp's lock; ImGui_ImplVulkan_Shutdown when the
// device goes: a live texture keeps its pixels and is created again, a retired one stays destroyed). Only the registry's
// frame_begin calls these: the render thread, before ImGui::NewFrame, under that same lock.
#pragma once
#include <cstring>
#include <vector>

#include "imgui.h"
#include "image_registry_core.h"

namespace kui::imgreg {

struct ImGuiTextures {
    using Tex = ImTextureData;
    Tex* create(const std::vector<uint8_t>& rgba, int w, int h) const {
        Tex* t = IM_NEW(ImTextureData)();
        t->Create(ImTextureFormat_RGBA32, w, h);
        std::memcpy(t->GetPixels(), rgba.data(), rgba.size());
        t->UseColors = true;
        t->SetStatus(ImTextureStatus_WantCreate);
        ImGui::RegisterUserTexture(t);
        return t;
    }
    TexState state(const Tex* t) const {
        switch (t->Status) {
            case ImTextureStatus_WantCreate: return TexState::want_create;
            case ImTextureStatus_OK: return t->TexID == ImTextureID_Invalid ? TexState::no_set : TexState::ready;
            case ImTextureStatus_Destroyed: return TexState::destroyed;
            default: return TexState::pending;
        }
    }
    // Only our UserTextures registration holds a reference. WantCreate has no
    // backend objects. Keep the pixels here while leaving a deferred request
    // out of the texture list ImGui builds at EndFrame.
    void allow_create(Tex* t, bool allow) const {
        if (allow && !t->RefCount) ImGui::RegisterUserTexture(t);
        if (!allow && t->RefCount) ImGui::UnregisterUserTexture(t);
    }
    // ImTextureDataUpdateNewFrame treats an unplanned Destroyed as device loss and asks
    // for another upload, even with no pixels. Mark this retirement as intentional,
    // including a deferred upload or a device reset that already cleared the descriptor.
    void retire(Tex* t) const {
        if (t->Status == ImTextureStatus_WantDestroy || t->Status == ImTextureStatus_Destroyed) return;
        // ImGui's NewFrame also finishes a cancelled, never uploaded request.
        if (!t->RefCount) ImGui::RegisterUserTexture(t);
        t->WantDestroyNextFrame = true;
        t->DestroyPixels();
        t->SetStatus(ImTextureStatus_WantDestroy);
    }
    // Destroyed: out of ImGui's list before the next NewFrame (which would ask for a Destroyed user texture again).
    void release(Tex* t) const {
        ImGui::UnregisterUserTexture(t);
        // Unregister only updates UserTextures. A backend shutdown before the
        // next EndFrame would still visit the previous frame's combined list.
        ImGui::GetPlatformIO().Textures.find_erase(t);
        IM_DELETE(t);
    }
};

}  // namespace kui::imgreg

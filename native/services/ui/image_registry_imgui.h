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
            case ImTextureStatus_OK: return t->TexID == ImTextureID_Invalid ? TexState::no_set : TexState::ready;
            case ImTextureStatus_Destroyed: return TexState::destroyed;
            default: return TexState::pending;
        }
    }
    // The backend destroys a WantDestroy texture once no frame in flight can use it (UnusedFrames) and marks it Destroyed;
    // its pixels go now, else ImGui would create it again from them. One never uploaded is Destroyed at the next NewFrame.
    void retire(Tex* t) const {
        if (t->Status == ImTextureStatus_WantDestroy || t->Status == ImTextureStatus_Destroyed) return;
        t->DestroyPixels();
        t->SetStatus(ImTextureStatus_WantDestroy);
    }
    // Destroyed: out of ImGui's list before the next NewFrame (which would ask for a Destroyed user texture again).
    void release(Tex* t) const {
        ImGui::UnregisterUserTexture(t);
        IM_DELETE(t);
    }
};

}  // namespace kui::imgreg

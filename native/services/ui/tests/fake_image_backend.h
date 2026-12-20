// SPDX-License-Identifier: MIT
// A fake GPU side for kiln.ui's image registry (image_registry_core.h's Gpu) in host tests: ImGui's Vulkan backend's texture
// life as imgui_impl_vulkan.cpp has it (created and uploaded while a frame is recorded, destroyed once no frame in flight
// uses it, all destroyed on a lost device and live ones created again from their pixels). Its texture fields are plain
// memory: only the render thread may touch them, and Backend counts any other thread's touch (TSan also sees them).
// image_registry_test.cpp and game_art_cache_test.cpp (its real-registry build) use it.
#pragma once
#include <algorithm>
#include <atomic>
#include <cstdint>
#include <new>
#include <thread>
#include <vector>

#include "image_registry_core.h"

namespace kui::imgreg::test {

enum class St { want_create, ok, want_destroy, destroyed };
struct FakeTex {
    int w = 0, h = 0;
    St status = St::want_create;  // plain fields: the backend writes them while it records a frame (render thread)
    bool offered = true;
    uint64_t id = 0;              // the descriptor set: 0 = none
    bool pixels = true;           // ImGui keeps a CPU copy of a live texture (re-created from it after a lost device)
    int unused = 0;               // frames since it was asked to be destroyed
    std::vector<uint8_t> rgba;
};
struct Backend {
    std::thread::id render;  // the render thread: the only one that may touch a texture
    std::atomic<size_t> foreign{0};
    std::vector<FakeTex*> live;  // registered with ImGui (render thread only)
    std::atomic<bool> no_set{false};  // the descriptor pool gives no set (a test thread may switch it)
    int throw_creates = 0;       // the next creates throw (out of memory)
    uint64_t ids = 0;
    size_t created = 0, released = 0, state_calls = 0;
    void touch() {
        if (std::this_thread::get_id() != render) ++foreign;
    }
    // What the backend does while recording a frame (vk.cpp's draw): uploads, destroys once no frame in flight uses it.
    void render_frame() {
        for (FakeTex* t : live) {
            if (t->status == St::want_create && t->offered) {
                t->id = no_set ? 0 : ++ids;
                t->status = St::ok;
            } else if (t->status == St::want_destroy && ++t->unused >= 2) {
                t->id = 0;
                t->status = St::destroyed;
            }
        }
    }
    // ImGui_ImplVulkan_Shutdown on a lost device: every texture destroyed; one with pixels is created again (SetStatus).
    void lose_device() {
        for (FakeTex* t : live) {
            t->id = 0;
            t->status = t->pixels && t->status != St::want_destroy ? St::want_create : St::destroyed;
        }
    }
};
struct FakeGpu {
    using Tex = FakeTex;
    Backend* b;
    Tex* create(const std::vector<uint8_t>& rgba, int w, int h) const {
        b->touch();
        if (b->throw_creates > 0) {
            --b->throw_creates;
            throw std::bad_alloc();
        }
        auto* t = new FakeTex;
        t->w = w, t->h = h;
        t->rgba = rgba;
        b->live.push_back(t);
        ++b->created;
        return t;
    }
    TexState state(const Tex* t) const {
        b->touch();
        ++b->state_calls;
        switch (t->status) {
            case St::want_create: return TexState::want_create;
            case St::ok: return t->id ? TexState::ready : TexState::no_set;
            case St::destroyed: return TexState::destroyed;
            default: return TexState::pending;
        }
    }
    void allow_create(Tex* t, bool allow) const {
        b->touch();
        t->offered = allow;
    }
    void retire(Tex* t) const {
        b->touch();
        if (t->status == St::want_destroy || t->status == St::destroyed) return;
        t->pixels = false;
        std::vector<uint8_t>().swap(t->rgba);
        t->status = St::want_destroy;
        t->unused = 0;
    }
    void release(Tex* t) const {
        b->touch();
        b->live.erase(std::find(b->live.begin(), b->live.end(), t));
        ++b->released;
        delete t;
    }
};

}  // namespace kui::imgreg::test

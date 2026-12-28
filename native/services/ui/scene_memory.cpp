// SPDX-License-Identifier: MIT
// The second tree's own allocator and the second try for the renderer's full memory after Town Portals 2.0.14,
// Copyright (c) 2026 GreeneyeDS.
//
// kiln.ui: memory for a second view of the world in this game (scene_memory.h holds what is decided; this file is the game's
// side of it). Nothing here runs before something is prepared for a second view (memory().hold()).
// gate: binder localRender (the render memory of a second view of the world; client only)
// gate: raw-function each wrapper calls only the continuation supplied by kiln.gate.functions wrap
#include <windows.h>

#include <cstddef>
#include <cstring>

#include "game_functions/build.g.h"
#include "game_functions/render.g.h"
#include "ui.h"
#include "view_room.h"

namespace kui::wview {
namespace {
namespace gf = kiln::gate::functions;

void* pages(size_t bytes) { return VirtualAlloc(nullptr, bytes, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE); }
void give(void* at) { VirtualFree(at, 0, MEM_RELEASE); }
// The game keeps its address in every tree made with it: never destroyed, and this module never unloaded (attach).
constinit TreeMemory g_tree(&pages, &give);

struct Wrapped {
    KilnHandle handle = 0;
    void* first = nullptr; // written once before the wrapper can be reached
    std::atomic<void*> renewed{nullptr};
};
Wrapped g_links[unsigned(MemoryLink::count)];
template <class Fn> Fn next(MemoryLink l) {
    Wrapped& link = g_links[unsigned(l)];
    void* current = link.renewed.load(std::memory_order_acquire);
    return reinterpret_cast<Fn>(current ? current : link.first);
}

using Allocate = void* (*)(void*, void*, uint64_t, uint64_t, uint8_t, uint8_t);
void* pool_allocate(void* self, void* answer, uint64_t bytes, uint64_t alignment, uint8_t flags, uint8_t extra) {
    return memory().pool_allocate(self, answer, bytes, alignment, flags, extra, next<Allocate>(MemoryLink::pool_allocate));
}
void* tree_create(void* allocator, void* description) {
    return memory().tree_create(allocator, description, next<void* (*)(void*, void*)>(MemoryLink::tree_create));
}

struct GameMemory final : MemoryHost {
    bool read(void* out, uintptr_t at, size_t bytes) override { return at > 0xffff && copy(out, reinterpret_cast<const void*>(at), bytes); }

    bool layout(MemoryLayout& out) override {
        const auto* api = gf::bound();
        if (!api || api->header.size < offsetof(KilnGateFunctionsApi, wrap) + sizeof api->wrap || !api->wrap || !api->unsubscribe) return false;
        if (!g_api->feature || !g_api->constant || !g_api->feature({"render.scene_views", 18})) return false;
        if (!gf::build::tlsfAllocate::is_resolved(api) || !gf::render::brickTreeCreate::is_resolved(api)) return false;
        bool all = true;
        auto at = [&](const char* key) {
            constexpr int64_t kObject = 1 << 20;  // kiln-game-value: not a game value: the most Kiln takes for a place
            int64_t v = -1;
            all &= g_api->constant({key, std::strlen(key)}, &v) == KILN_OK && v >= 0 && v < kObject;
            return uint32_t(v);
        };
        const uint32_t heap = at("build/tlsf.heap");
        out = {heap + at("build/heap.name_ptr"), heap + at("build/heap.name_len"), at("build/tlsf.flags"), at("views/memory.spilled"),
               at("views/scene.tree"), at("build/tlsf.spinlock"), at("build/tlsf.is_frozen")};
        const auto count = at("views/memory.count"), peak = at("views/memory.peak_count"), high = at("views/memory.peak_bytes");
        uintptr_t give = 0;
        return all && out.scene_tree && out.pool_flags && out.pool_spilled && out.pool_name != out.pool_name_length &&
               out.pool_spilled % 8 == 0 && out.pool_spilled > out.pool_flags && high == out.pool_spilled + 8 &&
               count == high + 8 && peak == count + 4 && out.spin > peak && out.spin % 4 == 0 && out.frozen > out.spin &&
               g_api->symbol && g_api->symbol({"views/GeneralTake", 17}, &out.general) == KILN_OK && out.general &&
               g_api->symbol({"views/GeneralGive", 17}, &give) == KILN_OK && out.general == give;
    }
    uint64_t left() override {
        MEMORYSTATUSEX m{};
        m.dwLength = sizeof m;
        return GlobalMemoryStatusEx(&m) ? m.ullAvailPageFile : 0;
    }
    bool attach(MemoryLink l) override {
        static const bool stays = [] {
            HMODULE self = nullptr;
            return GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_PIN | GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, reinterpret_cast<LPCWSTR>(&g_tree), &self) != 0;
        }();
        if (!stays) return false;
        const auto* api = gf::bound();
        Wrapped& link = g_links[unsigned(l)];
        KilnHookOrder order{};
        order.size = sizeof order;
        order.priority = INT32_MIN;  // innermost: what the game really answers
        auto wrap = [&](uint32_t id, auto fn) {
            // Unsubscribe does not wait. Never let a reinstall write a plain pointer while a worker reads it.
            // Each earlier continuation remains callable for the process lifetime (kiln_gate_functions.h).
            void* renewed = nullptr;
            void** target = link.first ? &renewed : &link.first;
            if (api->wrap(g_owner, id, &order, reinterpret_cast<void*>(fn), target, &link.handle) != KILN_OK) return false;
            if (renewed) link.renewed.store(renewed, std::memory_order_release);
            return true;
        };
        switch (l) {
        case MemoryLink::pool_allocate: return wrap(gf::build::tlsfAllocate::kStableId, &pool_allocate);
        case MemoryLink::tree_create: return wrap(gf::render::brickTreeCreate::kStableId, &tree_create);
        default: return false;
        }
    }
    void detach(MemoryLink l) override {
        Wrapped& link = g_links[unsigned(l)];
        if (link.handle) gf::bound()->unsubscribe(link.handle);
        link.handle = 0;  // `next` stays: a call may still be on its way through
    }
    void log(int level, const char* line) override { logf(level > 0 ? KILN_LOG_WARN : KILN_LOG_INFO, "%s", line); }
};
}  // namespace

SceneMemory& memory() {
    static SceneMemory& m = *new SceneMemory(*new GameMemory, g_tree);  // never destroyed: the game may ask while the process ends
    return m;
}

}  // namespace kui::wview

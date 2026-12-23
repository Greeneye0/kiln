// SPDX-License-Identifier: MIT
// gate: binder vfx (kiln.vfx sizes the effect texture loader's pool: reads its settings, the card's memory and the free bindless
// descriptors, and writes the pool size and slot count the loader is made with, through kiln.hooks; docs/re/vfx.md 10)
// gate: raw-function function hook on vfx/TextureLoaderCreate (the loader's constructor); the only game code it calls is that
// constructor's own continuation
#include "texture_pool_hook.h"

#include <atomic>
#include <cstddef>
#include <cstring>
#include <mutex>
#include <string>
#include <utility>

#include "core.h"  // KV_I / KV_W
#include "kiln_hook.hpp"

namespace kvx::texpool {
namespace {

constexpr char kFeature[] = "vfx.texture_pool", kMemory[] = "vfx.texture_memory", kSlots[] = "vfx.texture_slots";

KilnStr ks(const char* s) { return KilnStr{s, std::strlen(s)}; }

struct Offsets {
    int64_t pool = 0, skip = 0, slots = 0;                 // in the loader's config
    int64_t properties = 0, memory = 0;                    // device -> its properties -> graphics memory (0: not known)
    int64_t bindless = 0, head = 0, range = 0, next = 0;   // device -> descriptor ranges -> free list (0: not known)
};

// Set by start() before the game's first instruction, then only read.
const KilnHooksApi* g_hooks = nullptr;
kiln::RawHook g_hook;
uintptr_t g_return = 0;  // the return address of the effects' call
Offsets g_at;
bool g_off = false;  // this build's loader cannot be hooked

std::mutex g_mu;  // everything below, but g_warned
std::vector<Texture> g_textures;
bool g_effects = false;  // a mod's effect was served
Plan g_plan;             // what the effects' loader was made with
bool g_made = false;
std::atomic<bool> g_warned{false};

template <class T>
bool read(uintptr_t at, T* out) {
    return g_hooks && g_hooks->read(at, out, sizeof *out) == KILN_OK;
}
template <class T>
bool write(uintptr_t at, const T& value) {
    return g_hooks && g_hooks->write(at, &value, sizeof value) == KILN_OK;
}

// Whether `need` bindless descriptors are free in one piece: the device's free list, read as the game's allocator walks it. A
// free range is {u32 offset, u32 count}.
bool bindless_has(uintptr_t device, uint32_t need) {
    uintptr_t node = 0;
    if (!g_at.bindless || !read(device + g_at.bindless + g_at.head, &node)) return false;
    for (int i = 0; node && i < 4096; ++i) {
        uint64_t range = 0;
        if (!read(node + g_at.range, &range)) return false;
        if ((range >> 32) >= need) return true;
        if (!read(node + g_at.next, &node)) return false;
    }
    return false;
}

// The loader's constructor: (allocator, config) -> the loader, or null after cleaning up when its pool cannot be allocated.
void* make_loader(void* allocator, void* config) {
    if (g_hook.caller() != g_return) return g_hook.call<void*>(allocator, config);  // another loader: not the effects'
    const uintptr_t at = reinterpret_cast<uintptr_t>(config);
    Game game;
    uintptr_t device = 0;
    if (!read(at, &device) || !read(at + g_at.pool, &game.pool) || !read(at + g_at.skip, &game.skip) || !read(at + g_at.slots, &game.slots) ||
        !device || game.pool < kMiB || game.pool > (uint64_t{64} << 30) || game.skip > 16 || !game.slots || game.slots > (1u << 20)) {
        KV_W("effect textures: the loader's settings do not read as expected: Kiln leaves the pool as the game made it");
        return g_hook.call<void*>(allocator, config);
    }
    if (g_at.properties && (!read(device + g_at.properties + g_at.memory, &game.memory) || game.memory < 256 * kMiB ||
                            game.memory > (uint64_t{1} << 40)))
        game.memory = 0;

    Plan p;
    bool effects = false;
    {
        std::lock_guard lock(g_mu);
        effects = g_effects;
        p = plan(game, sum(g_textures, game.skip), effects, [&](uint32_t n) { return bindless_has(device, n); });
    }
    const auto set = [&](uint64_t pool, uint32_t slots) { return write(at + g_at.pool, pool) && write(at + g_at.slots, slots); };
    const bool changed = p.changes();
    if (changed && !set(p.pool, p.slots)) {
        set(game.pool, game.slots);
        KV_W("effect textures: the loader's settings cannot be changed: Kiln leaves the pool as the game made it");
        return g_hook.call<void*>(allocator, config);
    }
    void* loader = g_hook.call<void*>(allocator, config);
    Plan used = p;
    if (changed) {
        // A pool the game cannot allocate would leave it without any effect texture: smaller ones, down to its own.
        if (!loader)
            for (const uint64_t pool : smaller_pools(p)) {
                used = smaller(p, pool);
                if (set(used.pool, used.slots)) loader = g_hook.call<void*>(allocator, config);
                if (loader) break;
            }
        set(game.pool, game.slots);  // the caller's own values again
    }
    {
        std::lock_guard lock(g_mu);
        g_plan = used;
        g_made = loader != nullptr;
    }
    if (effects && (used.refused || used.short_bytes))
        KV_W("%s", boot_line(used).c_str());
    else if (effects)
        KV_I("%s", boot_line(used).c_str());
    return loader;
}

// The game's own line for a texture that found no room. Kiln's log thread, in batches.
void KILN_CALL on_game_log(int32_t, KilnStr text, void*) {
    Miss miss;
    if (!first_miss({text.ptr, text.len}, g_warned, &miss)) return;
    std::string line;
    {
        std::lock_guard lock(g_mu);
        if (!g_effects) return;  // no mod's effect is served (known before the game's first line): Kiln has nothing to say
        const uint32_t slots = g_made ? g_plan.slots : 0;
        line = warning(miss, g_made ? g_plan.need : sum(g_textures, 0), slots);
    }
    KV_W("%s", line.c_str());
}

}  // namespace

void start(const KilnApi* api, KilnOwner owner) {
    g_hooks = kiln::hooks_v2(api);
    if (api->size >= offsetof(KilnApi, subscribe_log) + sizeof(void*) && api->subscribe_log) {
        KilnHandle h = 0;
        if (api->subscribe_log(owner, &on_game_log, nullptr, &h) != KILN_OK)
            KV_W("effect textures: the game's log is not readable: Kiln cannot say when a texture finds no room");
    }
    uintptr_t create = 0;
    const bool resolved = g_hooks && api->feature(ks(kFeature)) && api->symbol(ks("vfx/TextureLoaderCreate"), &create) == KILN_OK &&
                          api->symbol(ks("vfx/TextureLoaderEffectsReturn"), &g_return) == KILN_OK &&
                          api->constant(ks("vfx/texture_config.pool"), &g_at.pool) == KILN_OK &&
                          api->constant(ks("vfx/texture_config.skip"), &g_at.skip) == KILN_OK &&
                          api->constant(ks("vfx/texture_config.slots"), &g_at.slots) == KILN_OK;
    if (!resolved) {
        g_off = true;
        return;  // set_mods says so when it matters
    }
    // Without the card's memory the pool grows by the small share only; without the free descriptors the slots stay.
    if (!api->feature(ks(kMemory)) || api->constant(ks("vfx/device.properties"), &g_at.properties) != KILN_OK ||
        api->constant(ks("vfx/device_properties.memory"), &g_at.memory) != KILN_OK)
        g_at.properties = g_at.memory = 0;
    if (!api->feature(ks(kSlots)) || api->constant(ks("vfx/device.bindless"), &g_at.bindless) != KILN_OK ||
        api->constant(ks("vfx/ranges.free_head"), &g_at.head) != KILN_OK ||
        api->constant(ks("vfx/range_node.range"), &g_at.range) != KILN_OK || api->constant(ks("vfx/range_node.next"), &g_at.next) != KILN_OK)
        g_at.bindless = 0;
    if (!g_hook.install(api, owner, create, reinterpret_cast<void*>(&make_loader), "vfx/TextureLoaderCreate")) {
        g_off = true;
        KV_W("effect textures: %s", g_hook.error());
    }
}

void set_mods(std::vector<Texture> textures, bool effects) {
    std::lock_guard lock(g_mu);
    g_textures = std::move(textures);
    g_effects = effects;
    if (g_off && !g_textures.empty()) KV_W("%s", off_line(sum(g_textures, 0)).c_str());
}

bool hold_textures() {
    std::lock_guard lock(g_mu);
    return g_textures.empty() || (g_made && g_plan.fits());
}

}  // namespace kvx::texpool

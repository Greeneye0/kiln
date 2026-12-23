// SPDX-License-Identifier: MIT
// gate: binder vfx (kiln.vfx sizes the effect texture loader's pool: reads its settings and the card's memory through
// kiln.hooks, and changes the pool size in its caller's frame for the length of the call; docs/re/vfx.md 10)
// gate: raw-function function hook on vfx/TextureLoaderCreate (the loader's constructor); the only game code it calls is that
// constructor's own continuation
#include "texture_pool_hook.h"

#include <atomic>
#include <cstddef>
#include <cstring>
#include <mutex>
#include <string>
#include <utility>

#include "core.h"  // KV_I / KV_W / KV_E
#include "kiln_hook.hpp"

namespace kvx::texpool {
namespace {

constexpr char kFeature[] = "vfx.texture_pool", kMemory[] = "vfx.texture_memory";

KilnStr ks(const char* s) { return KilnStr{s, std::strlen(s)}; }

struct Offsets {
    int64_t pool = 0, skip = 0, slots = 0;    // in the loader's config
    int64_t properties = 0, memory = 0;       // device -> its properties -> graphics memory (0: not known)
};

// Set by start() and the first set_mods() with textures, before the game's first instruction; then only read.
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnHooksApi* g_hooks = nullptr;
kiln::RawHook g_hook;
uintptr_t g_return = 0;  // the return address of the effects' call
Offsets g_at;
bool g_tried = false, g_on = false;  // install() ran; the loader is hooked

std::atomic<bool> g_mods{false};    // mods bring effect textures (the log callback's quick no)
std::atomic<bool> g_warned{false};  // a texture without room was answered

std::mutex g_mu;  // everything below
std::vector<Texture> g_textures;
Plan g_plan;          // what the effects' loader was made with
bool g_seen = false, g_made = false;  // the effects' call came by; it gave a loader, made as g_plan says

template <class T>
bool read(uintptr_t at, T* out) {
    return g_hooks->read(at, out, sizeof *out) == KILN_OK;
}

// The settings the effects' loader is about to be made with. false: they do not read as expected.
bool read_settings(uintptr_t config, Game* game) {
    uintptr_t device = 0;
    if (!read(config, &device) || !read(config + g_at.pool, &game->pool) || !read(config + g_at.skip, &game->skip) ||
        !read(config + g_at.slots, &game->slots) || !device || game->pool < kMiB || game->pool > (uint64_t{64} << 30) || game->skip > 16 ||
        !game->slots || game->slots > (1u << 20))
        return false;
    if (!g_at.properties || !read(device + g_at.properties + g_at.memory, &game->memory) || game->memory < 256 * kMiB ||
        game->memory > (uint64_t{1} << 40))
        game->memory = 0;  // not known: the small share
    return true;
}

// The loader's constructor: (allocator, config) -> a new loader, or null after cleaning up when the device refuses its pool. The
// config is a local of the caller, which nothing else sees (docs/re/vfx.md 10): the pool size is changed there for the length
// of the call and put back before anything else happens.
void* make_loader(void* allocator, void* config) {
    if (g_hook.caller() != g_return || !g_mods.load(std::memory_order_relaxed)) return g_hook.call<void*>(allocator, config);
    {
        std::lock_guard lock(g_mu);
        g_seen = true;
    }
    Game game;
    if (!read_settings(reinterpret_cast<uintptr_t>(config), &game)) {
        KV_W("effect textures: the loader's settings do not read as expected: Kiln leaves the pool as the game made it");
        return g_hook.call<void*>(allocator, config);
    }
    Plan p;
    {
        std::lock_guard lock(g_mu);
        p = plan(game, sum(g_textures, game.skip));
    }
    const auto set_pool = [&](uint64_t pool) { std::memcpy(static_cast<char*>(config) + g_at.pool, &pool, sizeof pool); };
    if (p.changes()) set_pool(p.pool);
    void* loader = g_hook.call<void*>(allocator, config);
    if (p.changes()) {
        set_pool(game.pool);
        if (!loader) {
            // The device has no room for the larger pool. Without a loader the game has no effects at all, so once more, now
            // exactly the game's own call: the first one gave everything back.
            p = refused(p);
            loader = g_hook.call<void*>(allocator, config);
        }
    }
    {
        std::lock_guard lock(g_mu);
        g_plan = p;
        g_made = loader != nullptr;
    }
    const std::string line = boot_line(p, loader != nullptr);
    if (!loader)
        KV_E("%s", line.c_str());
    else if (p.refused || !p.fits())
        KV_W("%s", line.c_str());
    else
        KV_I("%s", line.c_str());
    return loader;
}

// The game's own line for a texture that found no room. Kiln's log thread, in batches.
void KILN_CALL on_game_log(int32_t, KilnStr text, void*) {
    Miss miss;
    if (!g_mods.load(std::memory_order_relaxed) || !first_miss({text.ptr, text.len}, g_warned, &miss)) return;
    std::string line;
    {
        std::lock_guard lock(g_mu);
        line = warning(miss, g_made ? g_plan.need : sum(g_textures, 0), g_made ? g_plan.game.slots : 0);
    }
    KV_W("%s", line.c_str());
}

// Once, with the first textures of mods. false: the pool stays the game's.
bool install() {
    KilnHandle h = 0;
    if (g_api->size < offsetof(KilnApi, subscribe_log) + sizeof(void*) || !g_api->subscribe_log ||
        g_api->subscribe_log(g_owner, &on_game_log, nullptr, &h) != KILN_OK)
        KV_W("effect textures: the game's log is not readable: Kiln cannot say when a texture finds no room");
    g_hooks = kiln::hooks_v2(g_api);
    uintptr_t create = 0;
    if (!g_hooks || !g_api->feature(ks(kFeature)) || g_api->symbol(ks("vfx/TextureLoaderCreate"), &create) != KILN_OK ||
        g_api->symbol(ks("vfx/TextureLoaderEffectsReturn"), &g_return) != KILN_OK || !g_return ||
        g_api->constant(ks("vfx/texture_config.pool"), &g_at.pool) != KILN_OK ||
        g_api->constant(ks("vfx/texture_config.skip"), &g_at.skip) != KILN_OK ||
        g_api->constant(ks("vfx/texture_config.slots"), &g_at.slots) != KILN_OK)
        return false;
    // Without the card's memory the pool grows by the small share only.
    if (!g_api->feature(ks(kMemory)) || g_api->constant(ks("vfx/device.properties"), &g_at.properties) != KILN_OK ||
        g_api->constant(ks("vfx/device_properties.memory"), &g_at.memory) != KILN_OK)
        g_at.properties = g_at.memory = 0;
    if (g_hook.install(g_api, g_owner, create, reinterpret_cast<void*>(&make_loader), "vfx/TextureLoaderCreate")) return true;
    KV_W("effect textures: %s", g_hook.error());
    return false;
}

}  // namespace

void start(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
}

void set_mods(std::vector<Texture> textures) {
    const bool any = !textures.empty();
    Need need;
    if (any) need = sum(textures, 0);
    {
        std::lock_guard lock(g_mu);
        g_textures = std::move(textures);
    }
    g_mods.store(any, std::memory_order_relaxed);
    if (!any || !g_api) return;  // no real game (the simulated one of labs): no pool
    if (!g_tried) {
        g_tried = true;
        g_on = install();
    }
    if (!g_on) KV_W("%s", off_line(need).c_str());
}

bool hold_textures() {
    bool unseen = false, hold = false;
    {
        std::lock_guard lock(g_mu);
        if (g_textures.empty()) return true;
        hold = g_made && g_plan.fits();
        // Asked while a world runs, so the renderer is long up: its loader was made without the hook seeing it. Said once.
        unseen = g_on && !g_seen;
        g_seen = true;
    }
    if (unseen)
        KV_W("effect textures: the game made its pool without Kiln, so the mods' textures share the game's own. Some effects may be invisible");
    return hold;
}

}  // namespace kvx::texpool

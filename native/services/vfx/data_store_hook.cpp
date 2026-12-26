// SPDX-License-Identifier: MIT
// gate: binder vfx (kiln.vfx sizes the effects' data store: a size in its caller's descriptor for the length of the buffer's
// create, the same number as the argument of its allocator's init, and there the number of blocks for the larger VFX table;
// docs/re/vfx.md 11)
// gate: raw-function function hooks on vfx/GpuBufferCreate and vfx/OffsetAllocatorInit, both answered for the effect system's
// one call only; the only game code it calls is those two functions' own continuations
#include "data_store_hook.h"

#include <atomic>
#include <cstring>
#include <mutex>
#include <string>
#include <thread>
#include <utility>

#include "core.h"  // KV_I / KV_W
#include "kiln_hook.hpp"
#include "texture_pool_hook.h"

namespace kvx::datastore {
namespace {

constexpr char kFeature[] = "vfx.data_store", kUseFeature[] = "vfx.data_use";

KilnStr ks(const char* s) { return KilnStr{s, std::strlen(s)}; }

// Set by start() and the first set_mods() with effects, before the game's first instruction; then only read.
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
uint32_t (*g_places)() = nullptr;  // what the VFX table holds in this start; null: the game's own
const KilnHooksApi* g_hooks = nullptr;
kiln::RawHook g_buffer_hook, g_allocator_hook;
uintptr_t g_buffer_return = 0, g_allocator_return = 0;  // the return addresses of the effect system's two calls
bool g_tried = false, g_on = false;                     // install() ran; both functions are hooked

std::atomic<bool> g_mods{false};  // mods bring effects

std::mutex g_mu;  // everything below
std::vector<Effect> g_effects;
std::vector<Effect> g_extra_effects;  // boot-copied VfxResources notified outside boot.cpp's set_mods
Plan g_plan;          // what the store was made with
bool g_seen = false;  // the buffer's call came by
uint32_t g_made = 0;  // the size of the bigger buffer the game just got, until its allocator has it too
std::thread::id g_made_on;  // the thread that got it: the game makes the two right after each other

// Runs in the game's frames: a line that cannot be made (out of memory) costs the line only.
void say(const Plan& p) noexcept {
    try {
        const std::string line = boot_line(p);
        if (line.empty()) return;
        if (p.state == State::grown && p.need.bytes <= hold_limit(p))
            KV_I("%s", line.c_str());
        else
            KV_W("%s", line.c_str());
    } catch (...) {
    }
}

// Says g_plan, from a copy: nothing is written while the lock is held.
void say_plan() noexcept {
    try {
        say(current_plan());
    } catch (...) {
    }
}

// (device, descriptor {u64 size; ...}) -> a buffer, or null when the device refuses. The descriptor is a local of the caller,
// which nothing else sees: its size is changed there for the length of the call and put back before anything else happens.
void* make_buffer(void* device, void* desc) {
    if (g_buffer_hook.caller() != g_buffer_return) return g_buffer_hook.call<void*>(device, desc);
    const bool mods = g_mods.load(std::memory_order_relaxed);
    {
        std::lock_guard lock(g_mu);
        g_made = 0;  // whatever an earlier buffer got is not this one's size
        g_seen = mods;
        if (!mods) g_plan = Plan{};
    }
    if (!mods) return g_buffer_hook.call<void*>(device, desc);
    uint64_t size = 0;
    if (!desc || g_hooks->read(reinterpret_cast<uintptr_t>(desc), &size, sizeof size) != KILN_OK || size != kGameSize) {
        {
            std::lock_guard lock(g_mu);
            g_plan.state = State::off;
            g_plan.size = kGameSize;
            g_plan.blocks = kGameBlocks;
        }
        KV_W("effect data: the store's buffer does not read as expected: Kiln leaves the store as the game made it");
        return g_buffer_hook.call<void*>(device, desc);
    }
    const bool textures_fit = texpool::hold_textures();  // the texture pool's plan is made by now
    const uint32_t places = g_places ? g_places() : kGameBlocks;  // the table is written before the game gets here
    Plan p;
    p.state = State::off;
    try {
        std::lock_guard lock(g_mu);
        p = plan(g_plan.need, textures_fit, places);
    } catch (...) {  // out of memory: the game's own store
    }
    const auto set_size = [&](uint64_t bytes) { std::memcpy(desc, &bytes, sizeof bytes); };
    if (p.state == State::grown) set_size(p.size);
    void* buffer = g_buffer_hook.call<void*>(device, desc);
    uint32_t made = 0;
    if (p.state == State::grown) {
        set_size(kGameSize);
        if (buffer) {
            made = p.size;
        } else {
            // The device has no room for the larger buffer. The game has no effects without one, so once more, now exactly the
            // game's own call.
            p.state = State::refused;
            p.refused = p.size;
            p.size = kGameSize;
            p.blocks = kGameBlocks;
            buffer = g_buffer_hook.call<void*>(device, desc);
        }
    }
    say(p);
    std::lock_guard lock(g_mu);
    g_made = made;
    g_made_on = std::this_thread::get_id();
    g_plan = std::move(p);
    return buffer;
}

// The offset allocator's init: (self, host, size, blocks). It gets the buffer's number only when the buffer got it first, right
// before and on this thread: an allocator larger than its buffer would hand out blocks past its end. In any other case it keeps the
// game's own number, and the store counts as the game's. With the buffer's number it gets the plan's blocks: more than the game's
// only when the VFX table is the larger one.
uintptr_t init_allocator(void* self, void* host, uint32_t size, uint32_t blocks) {
    if (g_allocator_hook.caller() != g_allocator_return) return g_allocator_hook.call<uintptr_t>(self, host, size, blocks);
    uint32_t made = 0, places = blocks;
    bool off = false;
    {
        std::lock_guard lock(g_mu);
        made = std::exchange(g_made, 0);
        if (size != kGameSize || blocks != kGameBlocks || made <= size || g_made_on != std::this_thread::get_id()) made = 0;
        if (made) places = g_plan.blocks;
        if (!made && g_plan.state == State::grown) {
            g_plan.state = State::off;
            g_plan.size = kGameSize;
            g_plan.blocks = kGameBlocks;
            off = true;
        }
    }
    const uintptr_t result = g_allocator_hook.call<uintptr_t>(self, host, made ? made : size, places);
    if (off) say_plan();
    return result;
}

// Once, with the first effects of mods. false: the store stays the game's.
bool install() {
    g_hooks = kiln::hooks_v2(g_api);
    uintptr_t buffer = 0, allocator = 0;
    if (!g_hooks || !g_api->feature(ks(kFeature)) || g_api->symbol(ks("vfx/GpuBufferCreate"), &buffer) != KILN_OK ||
        g_api->symbol(ks("vfx/OffsetAllocatorInit"), &allocator) != KILN_OK ||
        g_api->symbol(ks("vfx/DataStoreBufferReturn"), &g_buffer_return) != KILN_OK || !g_buffer_return ||
        g_api->symbol(ks("vfx/DataStoreAllocatorReturn"), &g_allocator_return) != KILN_OK || !g_allocator_return)
        return false;
    // The allocator's first: a bigger buffer with the game's allocator would be harmless, the reverse is not.
    if (!g_allocator_hook.install(g_api, g_owner, allocator, reinterpret_cast<void*>(&init_allocator), "vfx/OffsetAllocatorInit")) {
        KV_W("effect data: %s", g_allocator_hook.error());
        return false;
    }
    if (!g_buffer_hook.install(g_api, g_owner, buffer, reinterpret_cast<void*>(&make_buffer), "vfx/GpuBufferCreate")) {
        KV_W("effect data: %s", g_buffer_hook.error());
        g_allocator_hook.revoke();
        return false;
    }
    if (!g_api->feature(ks(kUseFeature)))
        KV_I("effect data: the store's numbers are not readable on this game build: Kiln does not say when effects are ready, how full it is "
             "or what stays out");
    return true;
}

}  // namespace

void start(const KilnApi* api, KilnOwner owner, uint32_t (*table_places)()) {
    g_api = api;
    g_owner = owner;
    g_places = table_places;
}

void set_mods(std::vector<Effect> effects) {
    Need need;
    bool any = false;
    {
        std::lock_guard lock(g_mu);
        g_effects = std::move(effects);
        std::vector<Effect> all = g_effects;
        all.insert(all.end(), g_extra_effects.begin(), g_extra_effects.end());
        any = !all.empty();
        need = sum(all);
        if (!g_seen) g_plan = Plan{};
        g_plan.need = need;
    }
    g_mods.store(any, std::memory_order_relaxed);
    if (!any || !g_api) return;  // no real game (the simulated one of labs): no store
    if (!g_tried) {
        g_tried = true;
        g_on = install();
    }
    if (g_on) return;
    Plan off;
    off.need = std::move(need);
    off.state = State::off;
    {
        std::lock_guard lock(g_mu);
        g_plan = off;
    }
    say(off);
}

void add_effect(Effect effect) {
    if (effect.id.empty()) return;
    Need need;
    {
        std::lock_guard lock(g_mu);
        g_extra_effects.push_back(std::move(effect));
        std::vector<Effect> all = g_effects;
        all.insert(all.end(), g_extra_effects.begin(), g_extra_effects.end());
        need = sum(all);
        if (!g_seen) g_plan = Plan{};
        g_plan.need = need;
    }
    g_mods.store(true, std::memory_order_relaxed);
    if (!g_api) return;
    if (!g_tried) {
        g_tried = true;
        g_on = install();
    }
    if (g_on) return;
    Plan off;
    off.need = std::move(need);
    off.state = State::off;
    {
        std::lock_guard lock(g_mu);
        g_plan = off;
    }
    say(off);
}

uint32_t hold_limit() {
    Plan now;
    bool changed = false;
    {
        std::lock_guard lock(g_mu);
        if (g_effects.empty() && g_extra_effects.empty()) return kHoldInGameSize;
        // Asked while a world runs, so the store is long made. Either its buffer never came by the hook, or its allocator never
        // got the buffer's number: the game's own size either way. Said once.
        if (g_on && (!g_seen || g_made)) {
            g_plan.state = g_seen ? State::off : State::unseen;
            g_plan.size = kGameSize;
            g_plan.blocks = kGameBlocks;
            g_seen = true;
            g_made = 0;
            changed = true;
        }
        now = g_plan;
    }
    if (changed) say(now);
    return hold_limit(now);
}

Plan current_plan() {
    std::lock_guard lock(g_mu);
    return g_plan;
}

}  // namespace kvx::datastore

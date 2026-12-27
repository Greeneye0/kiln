// SPDX-License-Identifier: MIT
// gate: binder worldState (the game's Shroud setter around each side's own mapping update)
// gate: raw-function Only the world.shroudUpdate continuation returned as void* by the two named wrap_call sites.
// The places and update order follow Deshrouded 1.1.0 (MIT, Copyright (c) 2026 Greeneye0).
#include "internal.h"
#include "game_functions/world.g.h"
#include "seh.h"
#include "shroud_core.h"
#include <cstring>
#include <mutex>

namespace kq {
namespace {
namespace gf = kiln::gate::functions;
using namespace shroud;
struct State {
    uint32_t kind, session, count;
    Layout layout;
    Change changes[kKinds];
};
std::mutex gate;
State active{};
KilnHandle world_hook{}, client_hook{};
void *world_next{}, *client_next{};

bool measure(Layout& l) {
    auto offset = [](const char* name, size_t& value) {
        int64_t n;
        if (!g_api->constant || g_api->constant(KilnStr{name, std::strlen(name)}, &n) != KILN_OK || n < 0 || n > 127)
            return false;
        value = static_cast<size_t>(n);
        return true;
    };
    return offset("world/shroud.count", l.count) && offset("world/shroud.capacity", l.capacity) &&
           offset("world/shroud.occupied", l.occupied) && offset("world/shroud.keys", l.keys);
}

bool current(uint32_t kind, uint32_t session) {
    KilnSessionInfo s{};
    s.size = sizeof s;
    return session && g_api->session(&s) == KILN_OK && s.worlds[kind] && s.sessions[kind] == session &&
           (kind == KILN_WORLD_SERVER || !s.worlds[KILN_WORLD_SERVER]);
}

template<bool Client>
void KILN_CALL update(void* map) {
    State state;
    void* original;
    {
        std::lock_guard lock(gate);
        state = active;
        original = Client ? client_next : world_next;
    }
    auto next = [&] { reinterpret_cast<void(KILN_CALL*)(void*)>(original)(map); };
    if (!state.count || !map || (!Client && state.kind != KILN_WORLD_SERVER) || !current(state.kind, state.session))
        return next();
    auto get = [&](uint32_t id) { return contains(state.layout, reinterpret_cast<uintptr_t>(map), id, seh_copy); };
    auto set = [&](uint32_t id, bool clear) {
        return gf::world::shroudSet::call(g_owner, map, id, static_cast<uint8_t>(!clear)).ok();
    };
    apply(state.changes, state.count, get, set, next);
}

// Named-call removal does not wait. A call already inside owns its next pointer and
// its entire list. No mapping pointer or game-owned storage escapes its call.
void release() {
    active = {};
    if (world_hook) gf::bound()->unsubscribe(world_hook);
    if (client_hook) gf::bound()->unsubscribe(client_hook);
    world_hook = client_hook = 0;
}
}  // namespace

void shroud_closed(uint32_t kind, uint32_t session) {
    std::lock_guard lock(gate);
    if (active.kind == kind && active.session == session) release();
}

KilnResult KILN_CALL t_shroud_patches(uint32_t kind, uint32_t session, const uint32_t* patches,
                                     const uint8_t* cleared, uint32_t count, uint8_t* game) {
    if ((kind != KILN_WORLD_SERVER && kind != KILN_WORLD_CLIENT) || !session || count > kKinds ||
        (count && (!patches || (!game && !cleared))) || (game && kind != KILN_WORLD_SERVER))
        return KILN_ERR_INVALID_ARGUMENT;
    if (!game && !count) {
        shroud_closed(kind, session);
        return KILN_OK;
    }
    State s{kind, session, count, {}, {}};
    if (!measure(s.layout)) return KILN_ERR_UNAVAILABLE;
    if (game) {
        if (!g_api->on_world_thread(kind) || in_program()) return KILN_ERR_WRONG_THREAD;
        if (!current(kind, session) || !world_ready(now())) return KILN_ERR_NOT_FOUND;
        const uintptr_t world = g_api->world(kind);
        if (!world) return KILN_ERR_NOT_FOUND;
        uintptr_t m = g_api->singleton(world, KilnStr{"FogVoxelMapping", 15});
        if (!m) m = g_api->singleton(world, KilnStr{"keen::FogVoxelMapping", 21});
        for (uint32_t i = 0; i < count; ++i) {
            int value = contains(s.layout, m, patches[i], seh_copy);
            if (value < 0) return KILN_ERR_NOT_FOUND;
            game[i] = static_cast<uint8_t>(value);
        }
        return current(kind, session) ? KILN_OK : KILN_ERR_NOT_FOUND;
    }
    for (uint32_t i = 0; i < count; ++i) {
        if (!patches[i] || cleared[i] > 1) return KILN_ERR_INVALID_ARGUMENT;
        s.changes[i] = {patches[i], cleared[i] != 0};
    }
    std::lock_guard lock(gate);
    if (!current(kind, session)) return KILN_ERR_NOT_FOUND;
    if (active.kind != kind || active.session != session) release();
    if (!gf::world::shroudSet::is_resolved()) return KILN_ERR_UNAVAILABLE;
    if (kind == KILN_WORLD_SERVER && !world_hook &&
        gf::world::shroudStep::call_update::wrap(g_owner, nullptr, reinterpret_cast<void*>(&update<false>),
                                                 &world_next, &world_hook) != KILN_OK) return KILN_ERR_UNAVAILABLE;
    if (g_api->side() == KILN_SIDE_CLIENT && !client_hook &&
        gf::world::shroudClientStep::call_update::wrap(g_owner, nullptr, reinterpret_cast<void*>(&update<true>),
                                                      &client_next, &client_hook) != KILN_OK) {
        release();
        return KILN_ERR_UNAVAILABLE;
    }
    active = s;
    return KILN_OK;
}
}  // namespace kq

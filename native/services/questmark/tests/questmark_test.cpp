// SPDX-License-Identifier: MIT
#include "../questmark.cpp"
#include "services/kiln_players.h"
#include <cassert>
#include <string_view>

int main() {
    static KilnApi api{};
    static KilnWorldApi world{};
    static KilnPlayersApi players{};
    static KilnWorldEventFn event;
    static KilnPlayerEventFn player_event;
    static KilnPlayer player{};
    static uint8_t bytes[32]{};
    api.on_tick_thread = [] { return true; };
    api.log = [](KilnOwner, int32_t, KilnStr) {};
    api.service = [](KilnStr name, uint32_t) -> const void* {
        return std::string_view(name.ptr, name.len) == KILN_WORLD_SERVICE ? static_cast<void*>(&world) : &players;
    };
    api.subscribe_world = [](KilnOwner, KilnWorldEventFn f, void*, KilnHandle*) -> KilnResult { event = f; return KILN_OK; };
    world.header.size = sizeof world;
    world.component_hash = [](KilnStr) { return 1u; };
    world.component = [](KilnEntity, uint32_t, uint32_t* n) -> const void* { *n = sizeof bytes; return bytes; };
    world.register_program = [](KilnOwner, const KilnProgramDesc*, KilnHandle* h) -> KilnResult { *h = 1; return KILN_OK; };
    world.program_info = [](KilnHandle, KilnWorldProgramInfo* p) -> KilnResult { p->state = KILN_PROGRAM_ACTIVE; return KILN_OK; };
    world.program_slot = [](KilnHandle, int32_t, KilnStr) { return 0; };
    world.mark_written = [](KilnProgramCtx*, const uint64_t*) {};
    players.header.size = sizeof players;
    players.get = [](KilnEntity, KilnPlayer* p) -> KilnResult { *p = player; return KILN_OK; };
    players.subscribe = [](KilnOwner, KilnPlayerEventFn f, void*, KilnHandle*) -> KilnResult { player_event = f; return KILN_OK; };
    g_api = &api;
    g_owner = 2;
    on_ready(nullptr);
    player.entity = 1;
    player.state = KILN_PLAYER_IN_GAME;
    player.joined_step = 42;
    uint64_t iter = reinterpret_cast<uintptr_t>(bytes);
    assert(t_set(1, 1, 0, 0, 0) == KILN_OK);
    ++player.joined_step;
    prog_each(nullptr, &iter, 1, nullptr);
    assert(!bytes[0] && !g_count.load());
    assert(t_set(1, 1, 0, 0, 0) == KILN_OK);
    KilnPlayerEvent left{};
    left.kind = KILN_PLAYER_LEFT;
    left.player = player;
    assert(player_event);
    player_event(&left, nullptr);
    assert(!g_count.load());
    assert(t_set(1, 1, 0, 0, 0) == KILN_OK);
    KilnWorldEvent stop{};
    stop.event = KILN_WORLD_STOPPING;
    stop.kind = KILN_WORLD_CLIENT;
    assert(event);
    event(&stop, nullptr);
    prog_each(nullptr, &iter, 1, nullptr);
    assert(bytes[0] && g_written.load() == 1);
    assert(t_set(1, 0, 0, 0, 0) == KILN_OK);
    stop.kind = KILN_WORLD_SERVER;
    event(&stop, nullptr);
    assert(!g_count.load());
    std::puts("questmark: slot reuse, leave, client stop, server stop passed");
}

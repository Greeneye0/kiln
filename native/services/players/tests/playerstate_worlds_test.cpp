// SPDX-License-Identifier: MIT
// The same player lookup selects prediction for gear visibility and reports the local player. And on whom a missing
// Grounded flag says something (KILN_PLAYERSTATE_WANT_GROUND), in the server's world and in a joined client's.
#include <cassert>
#include <cstddef>
#include "services/kiln_client.h"

static KilnClientApi table{};
static const KilnClientApi* g_client = &table;
static KilnApi api{};
static const KilnApi* g_api = &api;
enum Comp : uint32_t { C_COLLIDER = 1, C_NPC = 2, C_NPC_DIALOG = 4 };
static uint32_t has = 0;          // the Comps of the one body
static uintptr_t asked_world = 0;
static const uint8_t* comp_of(uintptr_t world, Comp c, uint32_t entity) {
    static const uint8_t bytes[1] = {};
    asked_world = world;
    return entity == 7 && (has & c) ? bytes : nullptr;
}
#include "playerstate_worlds.inc"

static bool seeks(const Worlds& w, uint32_t comps) {
    has = comps;
    return seeks_ground(w, 7);
}

int main() {
    api.on_world_thread = [](uint32_t kind) { return kind == KILN_WORLD_CLIENT; };
    api.world = [](uint32_t kind) -> uintptr_t { return kind + 10; };
    table.header.size = sizeof table;
    assert(!worlds_here().local && !t_local_player());
    table.state = [](KilnClientState* out) -> KilnResult { out->local_player = 2; return KILN_OK; };
    table.header.size = offsetof(KilnClientApi, state);
    assert(!worlds_here().local && !t_local_player());
    table.header.size = sizeof table;
    assert(worlds_here().local == 2 && t_local_player() == 2);
    api.on_world_thread = [](uint32_t kind) { return kind == KILN_WORLD_SERVER; };
    const auto worlds = worlds_here();
    assert(worlds.server == 10 && !worlds.local && !worlds.prediction && !worlds.client);

    assert(seeks(worlds, C_COLLIDER) && asked_world == worlds.server);
    assert(!seeks(worlds, 0));                   // an actor without a mover: nobody looks for its ground
    assert(!seeks(worlds, C_COLLIDER | C_NPC));  // a villager who stands has no Grounded flag
    Worlds joined;
    joined.client = 11;
    joined.prediction = 12;
    assert(seeks(joined, 0) && asked_world == joined.client);  // whether a client has the collider isn't known: no word on it
    assert(!seeks(joined, C_COLLIDER | C_NPC_DIALOG));
}

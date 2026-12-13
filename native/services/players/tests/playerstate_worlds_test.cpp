// SPDX-License-Identifier: MIT
// The same player lookup selects prediction for gear visibility and reports the local player.
#include <cassert>
#include <cstddef>
#include "services/kiln_client.h"

static KilnClientApi table{};
static const KilnClientApi* g_client = &table;
static KilnApi api{};
static const KilnApi* g_api = &api;
#include "playerstate_worlds.inc"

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
}

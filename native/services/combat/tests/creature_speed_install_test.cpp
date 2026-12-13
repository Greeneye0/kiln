// SPDX-License-Identifier: MIT
// The native ABI setters over the same partial-install outcomes that the player installer can return.
#include "../creature_speed.h"
#include <cassert>

using namespace kc::speed;
namespace cs = kc::speed::creature;
static KilnApi api{};
static KilnApi* g_api = &api;
static std::mutex g_cmu;
static cs::CreatureTable g_ctable;
static cs::Records g_crec_auth, g_crec_pres;
static std::vector<cs::RowInput> g_cinputs;
static bool g_crecords_used, g_cdeps_checked;
static cs::RemoteInstances g_cremote;
static std::vector<KilnCreatureRate> g_crows;
static std::atomic<uint32_t> g_cparts{KILN_CREATURE_SPEED_AUTHORITY | KILN_CREATURE_SPEED_PRESENTATION};
static std::atomic<bool> g_active{false};
static bool g_graph_on, g_seq_on;
static bool in_program_now() { return false; }
static void creatures_refresh(bool) {
    cs::RowInput in{5000, 1, 2, {3}, true};
    g_ctable.replace(&in, static_cast<uint32_t>(g_crows.size()));
}
static KilnResult activate() {
    g_active = true;
    return g_seq_on ? KILN_OK : KILN_ERR_UNAVAILABLE;
}
#include "creature_setters.h"

int main() {
    api.on_tick_thread = [] { return true; };
    api.server_world = [] { return uintptr_t{1}; };
    KilnCreatureRate row{5000, 1, 2, 0};
    KilnCreatureInstance instance{5000, 3, 100, 2, 0};
    for (bool partial : {false, true}) {
        g_seq_on = partial;
        g_graph_on = false;
        g_active = false;
        assert(t_set_creature_rates(&row, 1) == KILN_ERR_UNAVAILABLE);
        assert(g_crows.empty() && !g_ctable.any());
        assert(t_set_remote_creature_instances(&instance, 1) == KILN_ERR_UNAVAILABLE);
        assert(!g_cremote.any());
    }
    g_graph_on = g_seq_on = true;
    api.server_world = [] { return uintptr_t{0}; };
    assert(t_set_creature_rates(&row, 1) == KILN_ERR_UNAVAILABLE && !g_ctable.any());
    api.server_world = [] { return uintptr_t{1}; };
    assert(t_set_creature_rates(&row, 1) == KILN_OK && g_ctable.any());
    assert(t_set_remote_creature_instances(&instance, 1) == KILN_OK && g_cremote.any());
    assert(t_set_creature_rates(nullptr, 0) == KILN_OK && !g_ctable.any());
    assert(t_set_remote_creature_instances(nullptr, 0) == KILN_OK && !g_cremote.any());
    // Stopping on the destroying thread need not be a server tick. STARTED is a backup after a missed stop.
    for (uint32_t kind : {KILN_WORLD_STOPPING, KILN_WORLD_STARTED}) {
        assert(t_set_creature_rates(&row, 1) == KILN_OK);
        assert(t_set_remote_creature_instances(&instance, 1) == KILN_OK);
        g_crec_auth.put(5000, cs::Records::Cache{3, 1, 0, 100, 2, true}, 1);
        api.on_tick_thread = [] { return false; };
        KilnWorldEvent event{sizeof(KilnWorldEvent), kind, KILN_WORLD_SERVER, 1, 1};
        creature_world_event(&event, nullptr);
        assert(!g_ctable.any() && g_crows.empty() && !g_crec_auth.used() && !g_cremote.any());
        api.on_tick_thread = [] { return true; };
    }
    assert(t_set_remote_creature_instances(&instance, 1) == KILN_OK);
    KilnWorldEvent client{sizeof(KilnWorldEvent), KILN_WORLD_STARTED, KILN_WORLD_CLIENT, 1, 2};
    creature_world_event(&client, nullptr);
    assert(g_cremote.any());  // pre-player snapshot on the loading screen
    client.event = KILN_WORLD_STOPPING;
    creature_world_event(&client, nullptr);
    assert(!g_cremote.any());
    std::puts("creature speed: installation and world checks passed");
}

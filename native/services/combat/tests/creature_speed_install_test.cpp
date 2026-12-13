// SPDX-License-Identifier: MIT
// The native ABI setters over the same partial-install outcomes that the player installer can return.
#include "../creature_speed.h"
#include "services/kiln_creatures.h"
#include "services/kiln_world.h"
#include <cassert>
#include <unordered_map>

using namespace kc::speed;
namespace cs = kc::speed::creature;
static KilnApi api{};
static KilnApi* g_api = &api;
static std::mutex g_cmu, g_mu;
static KilnWorldApi world{};
static const KilnWorldApi* g_world = &world;
static uint32_t wrap_state = KILN_WRAP_ACTIVE, wrap_disabled = KILN_WRAP_OK, unwraps = 0;
static std::atomic<uint32_t> g_cwraps{0};
static cs::CreatureTable g_ctable;
static cs::Records g_crec_auth, g_crec_pres;
static std::vector<cs::RowInput> g_cinputs;
static bool g_cdeps_checked, g_clayered;
static std::vector<KilnCreatureRate> g_crows;
static std::atomic<uint32_t> g_cparts{KILN_CREATURE_SPEED_AUTHORITY | KILN_CREATURE_SPEED_PRESENTATION};
static std::atomic<bool> g_active{false};
static bool g_graph_on, g_seq_on;
static bool in_program_now() { return false; }
static KilnCreaturesApi creatures{};
static const KilnCreaturesApi* g_creatures = &creatures;
static std::string g_cdetail;
static uint32_t arsenal = 1, authored = 0, descriptions = 0;
static bool empty = false;
static KilnResult activate() {
    g_active = true;
    return g_seq_on ? KILN_OK : KILN_ERR_UNAVAILABLE;
}
#include "creature_setters.h"

int main() {
    api.on_tick_thread = [] { return true; };
    api.server_world = [] { return uintptr_t{1}; };
    for (auto& w : g_wraps) w.before = 1, w.after = 2;
    world.game_program_unwrap = [](KilnHandle) -> KilnResult { ++unwraps; return KILN_OK; };
    world.game_wrap_info = [](KilnHandle h, KilnGameWrapInfo* out) -> KilnResult {
        out->state = h == 2 ? wrap_state : static_cast<uint32_t>(KILN_WRAP_ACTIVE);
        out->disabled = h == 2 ? wrap_disabled : 0;
        return KILN_OK;
    };
    creatures.status = [](KilnCreaturesStatus* s) -> KilnResult { s->arsenals = true; return KILN_OK; };
    creatures.rules_status = [](KilnRulesStatus* s) -> KilnResult {
        s->writer = s->attacks = true;
        s->arsenals = authored;
        return KILN_OK;
    };
    creatures.arsenal_of = [](KilnEntity, KilnGuid* guid, uint32_t* found) -> KilnResult {
        guid->b[0] = static_cast<uint8_t>(arsenal);
        *found = arsenal != 0;
        return KILN_OK;
    };
    creatures.arsenal_info = [](const KilnGuid*, char* buf, size_t cap, size_t* len) -> KilnResult {
        ++descriptions;
        const char* json = empty ? R"({"attacks":[]})" : R"({"attacks":[{"sequence":"12345678-1234-5678-1234-000000000001"}]})";
        *len = std::strlen(json);
        assert(*len < cap);
        std::memcpy(buf, json, *len + 1);
        return KILN_OK;
    };
    KilnCreatureRate row{5000, 1, 2, 0};
    KilnCreatureInstance instance{5000, 3, 100, 2, 0};
    for (bool partial : {false, true}) {
        g_seq_on = partial;
        g_graph_on = false;
        g_active = false;
        assert(t_set_creature_rates(&row, 1) == KILN_ERR_UNAVAILABLE);
        assert(g_crows.empty() && !g_ctable.any());
        assert(t_set_remote_creature_instances(&instance, 1) == KILN_ERR_UNAVAILABLE);
    }
    g_graph_on = g_seq_on = true;
    api.size = sizeof api;
    api.on_world_thread = [](uint32_t) { return false; };
    api.on_tick_thread = [] { return false; };
    assert(t_set_remote_creature_instances(&instance, 1) == KILN_ERR_UNAVAILABLE);
    api.on_world_thread = [](uint32_t kind) { return kind == KILN_WORLD_CLIENT; };
    assert(t_set_remote_creature_instances(&instance, 1) == KILN_ERR_UNAVAILABLE);
    api.on_world_thread = [](uint32_t) { return false; };
    assert(t_set_remote_creature_instances(nullptr, 0) == KILN_OK);
    api.on_tick_thread = [] { return true; };
    api.server_world = [] { return uintptr_t{0}; };
    assert(t_set_creature_rates(&row, 1) == KILN_ERR_UNAVAILABLE && !g_ctable.any());
    api.server_world = [] { return uintptr_t{1}; };
    assert(t_set_creature_rates(&row, 1) == KILN_OK && g_ctable.any());
    assert(g_cinputs.size() == 1 && g_cinputs[0].attacks.size() == 1);
    const auto initial = descriptions;
    creatures_server_pre(1);
    assert(descriptions == initial);  // a stable stock GUID needs no JSON rebuild
    row.rate = 3;
    assert(t_set_creature_rates(&row, 1) == KILN_OK && descriptions == initial);
    row.rate = 2;
    assert(t_set_creature_rates(&row, 1) == KILN_OK && descriptions == initial);
    arsenal = 2;
    empty = true;
    creatures_server_pre(2);
    assert(g_cinputs[0].attacks.empty());  // cached stock membership expired at the switch
    authored = 1;
    empty = false;
    creatures_server_pre(3);
    assert(g_cinputs[0].attacks.size() == 1);
    empty = true;  // same GUID edited in place
    creatures_server_pre(4);
    assert(g_cinputs[0].attacks.empty());
    authored = 0;
    empty = false;
    creatures_server_pre(5);
    assert(g_cinputs[0].attacks.size() == 1);  // last layer removed
    arsenal = 0;
    creatures_server_pre(6);
    assert(!g_cinputs[0].attacks_known && g_cinputs[0].attacks.empty());
    arsenal = 1;
    assert(t_set_remote_creature_instances(&instance, 1) == KILN_ERR_UNAVAILABLE);
    assert(t_set_creature_rates(nullptr, 0) == KILN_OK && !g_ctable.any());
    assert(t_set_remote_creature_instances(nullptr, 0) == KILN_OK);
    // Stopping on the destroying thread need not be a server tick. STARTED is a backup after a missed stop.
    for (uint32_t kind : {KILN_WORLD_STOPPING, KILN_WORLD_STARTED}) {
        assert(t_set_creature_rates(&row, 1) == KILN_OK);
        assert(t_set_remote_creature_instances(&instance, 1) == KILN_ERR_UNAVAILABLE);
        g_crec_auth.put(5000, cs::Records::Cache{3, 1, 0, 100, 2, true}, 1);
        api.on_tick_thread = [] { return false; };
        KilnWorldEvent event{sizeof(KilnWorldEvent), kind, KILN_WORLD_SERVER, 1, 1};
        creature_world_event(&event, nullptr);
        assert(!g_ctable.any() && g_crows.empty() && !g_crec_auth.used());
        api.on_tick_thread = [] { return true; };
    }
    assert(t_set_remote_creature_instances(&instance, 1) == KILN_ERR_UNAVAILABLE);
    g_crec_pres.put(5000, cs::Records::Cache{3, 1, 0, 100, 2, true}, 1);
    KilnWorldEvent client{sizeof(KilnWorldEvent), KILN_WORLD_STARTED, KILN_WORLD_CLIENT, 1, 2};
    creature_world_event(&client, nullptr);
    client.event = KILN_WORLD_STOPPING;
    creature_world_event(&client, nullptr);
    assert(!g_crec_pres.used());
    // Once a step passes without running the sequence, it cannot be a live join instance.
    assert(t_set_creature_rates(&row, 1) == KILN_OK);
    const auto seq = g_cinputs[0].attacks.front();
    g_crec_auth.put(5000, cs::Records::Cache{seq, 1, g_ctable.generation(), 100, 2, true}, 7);
    creatures_server_pre(8);
    assert(g_crec_auth.used() == 1);
    creatures_server_pre(9);
    assert(!g_crec_auth.used());
    g_crec_auth.put(5000, cs::Records::Cache{seq, 1, g_ctable.generation(), 100, 2, true}, 9);
    assert(t_set_creature_rates(nullptr, 0) == KILN_OK);
    assert(t_set_creature_rates(&row, 1) == KILN_OK && !g_crec_auth.used());
    assert(t_set_creature_rates(nullptr, 0) == KILN_OK);
    // A failure during the first server Pre must also veto an earlier setter.
    g_cdeps_checked = false;
    creatures.status = [](KilnCreaturesStatus*) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
    assert(t_set_creature_rates(&row, 1) == KILN_ERR_UNAVAILABLE);
    assert(!g_ctable.any());
    g_cparts.fetch_or(KILN_CREATURE_SPEED_AUTHORITY);
    creatures.status = [](KilnCreaturesStatus* s) -> KilnResult { s->arsenals = true; return KILN_OK; };
    // Missing directory is temporary. A populated directory without this program is a refusal.
    auto& absent = g_wraps[0];
    absent.before = absent.after = 0;
    world.game_program_find = [](uint32_t, KilnStr) -> int32_t { return -1; };
    world.game_program_info = [](uint32_t, int32_t, KilnGameProgramInfo*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    assert(t_set_creature_rates(&row, 1) == KILN_OK);
    assert(!(g_cwraps.load() & KILN_CREATURE_SPEED_AUTHORITY));
    world.game_program_info = [](uint32_t, int32_t, KilnGameProgramInfo*) -> KilnResult { return KILN_OK; };
    assert(t_set_creature_rates(&row, 1) == KILN_ERR_UNAVAILABLE && !g_ctable.any());
    g_cparts.fetch_or(KILN_CREATURE_SPEED_AUTHORITY);
    absent.before = 1, absent.after = 2, absent.refused = false;
    // The game can refuse one queued stage only after install returned success.
    wrap_state = KILN_WRAP_PENDING;
    assert(t_set_creature_rates(&row, 1) == KILN_OK);
    creatures_server_pre(8);
    assert(!(g_cwraps.load() & KILN_CREATURE_SPEED_AUTHORITY));
    wrap_state = KILN_WRAP_ACTIVE;
    creatures_server_pre(9);
    assert(g_cwraps.load() & KILN_CREATURE_SPEED_AUTHORITY);
    wrap_state = KILN_WRAP_REFUSED;
    creatures_server_pre(10);
    assert(!(g_cparts.load() & KILN_CREATURE_SPEED_AUTHORITY));
    assert(unwraps == 2 && !g_wraps[0].before && !g_wraps[0].after);
    assert(!g_ctable.any() && t_set_creature_rates(&row, 1) == KILN_ERR_UNAVAILABLE);
    assert(g_cparts.load() & KILN_CREATURE_SPEED_PRESENTATION);
    assert(t_set_creature_rates(nullptr, 0) == KILN_OK);
    assert(g_cdetail.find("actor_simulation_start") != std::string::npos);
    wrap_state = KILN_WRAP_ACTIVE;
    wrap_disabled = KILN_WRAP_BUDGET;
    assert(!creature_wraps(KILN_WORLD_CLIENT));
    assert(t_set_remote_creature_instances(&instance, 1) == KILN_ERR_UNAVAILABLE);
    assert(unwraps == 4);
    std::puts("creature speed: installation and world checks passed");
}

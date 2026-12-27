// SPDX-License-Identifier: MIT
// Host test of kiln.combat's binder glue (../gate_binder.cpp) under the real Gate core, with a fake KilnApi whose services
// appear when the test says: the binder registers creatureState at kiln.combat's load, and kiln.world may load after it
// (G8's lab r1: every creatureState ref refused "gate:no_key" for the whole session because the binder looked kiln.world
// up once, at boot). A key is resolved through kiln.world when it is there, whenever it came. Run by test-gate-binder.sh.
#include <cstring>
#include <map>
#include <string>

#include "../../../core/tests/gate_test_support.h"
#include "../../../core/src/services/gate_actions_store.h"
#include "../gate_binder.h"
#include "services/kiln_world.h"

using namespace gt;
using kiln::gate::Gate;

namespace {

Gate* g_gate = nullptr;
kiln::gate::ActionStore* g_store = nullptr;
bool g_world_up = false;   // kiln.world published yet
int g_world_asks = 0;      // kiln.world lookups the binder made
std::map<uint32_t, uint32_t> g_entities = {{16, 7}, {17, 2}};  // entity -> generation

constexpr uint32_t creature = 4711;
uint32_t client_generation = 3;
int64_t client_spawn_time = 123456;
const uint32_t network_health[] = {27, 90};
Core* peer = nullptr;

KilnResult KILN_CALL fake_entity_open(KilnOwner, uint64_t, uint32_t world, uint64_t, KilnEntity e, KilnObjectRef* out) {
    if (world == KILN_WORLD_CLIENT && peer->worlds[world] && e == creature) {
        out->entity = e;
        out->world_kind = world;
        out->generation = client_generation;
        return KILN_OK;
    }
    auto it = g_entities.find(e);
    if (world != KILN_WORLD_SERVER || !peer->worlds[world] || it == g_entities.end()) return KILN_ERR_NOT_FOUND;
    out->entity = e;
    out->generation = it->second;
    out->world_kind = world;
    return KILN_OK;
}

KilnWorldApi make_world() {
    KilnWorldApi w{};
    w.header = {sizeof(KilnWorldApi), KILN_WORLD_VERSION};
    w.entity_open = &fake_entity_open;
    w.ecs_snapshot = [](KilnOwner, const KilnObjectRef* ref, uint32_t hash, void* out,
                        uint32_t cap, uint32_t* required) -> KilnResult {
        if (ref->world_kind != KILN_WORLD_CLIENT || ref->entity != creature || ref->generation != client_generation)
            return KILN_ECS_ERR_STALE;
        if (hash != 0x216eb5f9 && hash != 0x583963a3) return KILN_ERR_NOT_FOUND;
        *required = 8;
        if (cap < *required) return KILN_ERR_BUFFER_TOO_SMALL;
        if (hash == 0x216eb5f9) std::memcpy(out, network_health, 8);
        else std::memcpy(out, &client_spawn_time, 8);
        return KILN_OK;
    };
    return w;
}
KilnWorldApi g_world = make_world();

const KilnGateActionsInternalApi kActions = {
    {sizeof(KilnGateActionsInternalApi), KILN_GATE_ACTIONS_INTERNAL_VERSION},
    sizeof(KilnGateActionDesc),
    sizeof(KilnGateActionRecord),
    [](KilnOwner s, const KilnGateKindDesc* k, uint32_t f, const KilnGateActionDesc* a, uint32_t n) -> KilnResult {
        return g_store->register_actions(s, k, f, a, n);
    },
    [](const KilnGateActionRecord* r) -> KilnResult { return g_store->record(r); },
};

KilnGateInternalApi make_internal() {
    KilnGateInternalApi t{};
    t.header = {sizeof(KilnGateInternalApi), KILN_GATE_INTERNAL_VERSION};
    t.kind_desc_size = sizeof(KilnGateKindDesc);
    t.bind_write_size = sizeof(KilnGateBindWrite);
    t.register_kind = [](KilnOwner s, const KilnGateKindDesc* d, uint32_t* k, uint32_t* f) { return g_gate->register_kind(s, d, k, f); };
    t.note = [](KilnOwner o, uint32_t f, const KilnGateKey* k, const KilnContentValue* b, const KilnContentValue* a, uint32_t kd, KilnStr s) {
        return g_gate->note(o, f, k, b, a, kd, s);
    };
    t.foreign = [](uint32_t field, const KilnGateKey* k, const KilnContentValue* value, KilnStr who) {
        return g_gate->foreign(field, k, value, who);
    };
    t.complete = [](uint64_t ticket, const KilnGateResult* r) { return g_gate->complete(ticket, r); };
    return t;
}
KilnGateInternalApi g_internal = make_internal();

std::vector<std::string> g_log;
KilnPlayer player{};
KilnPlayersApi players{};
KilnPlayerEventFn player_event = nullptr;
int sentinel = -1;

const void* KILN_CALL fake_service(KilnStr name, uint32_t) {
    const std::string n(name.ptr, name.len);
    if (n == KILN_PLAYERS_SERVICE) return &players;
    if (n == KILN_GATE_INTERNAL_SERVICE) return &g_internal;
    if (n == KILN_GATE_ACTIONS_INTERNAL_SERVICE) return &kActions;
    if (n == KILN_WORLD_SERVICE) {
        ++g_world_asks;
        return g_world_up ? &g_world : nullptr;
    }
    return nullptr;  // no kiln.gate public table, kiln.creatures or kiln.npcai here: not needed for keys
}
void KILN_CALL fake_log(KilnOwner, int32_t, KilnStr text) { g_log.emplace_back(text.ptr, text.len); }

KilnApi make_api() {
    KilnApi a{};
    a.size = sizeof(KilnApi);
    a.service = &fake_service;
    a.log = &fake_log;
    a.world = [](uint32_t wk) -> uintptr_t { return peer->worlds[wk] ? 1 : 0; };
    return a;
}

KilnResult side_health(uint32_t e, KilnHealth* out) {
    if (!g_entities.count(e)) return KILN_ERR_NOT_FOUND;
    out->current = 50;
    out->max = 100;
    return KILN_OK;
}

}  // namespace

int main() {
    Core core;
    peer = &core;
    core.any_thread = true;
    Gate gate(core.env());
    core.gate = &gate;
    g_gate = &gate;
    kiln::gate::ActionsEnv env;
    env.owner_label = [](void*, KilnOwner) { return std::string("kiln-combat"); };
    env.field_by_name = [](void*, std::string_view r, std::string_view n) { return g_gate->field_by_name(r, n); };
    env.now_us = [](void*) { return uint64_t{1000}; };
    env.log = [](void*, int, const char*) {};
    kiln::gate::ActionStore store(env);
    g_store = &store;
    const KilnOwner svc = core.make("service:kiln-combat");
    const KilnApi api = make_api();
    kc::gatebind::CombatSide side;
    side.health = &side_health;
    side.god_has = [](uint32_t) { return sentinel == 1; };
    side.god_holders = [](uint32_t) { return false; };
    side.god_gate = [](uint32_t, int state) { sentinel = state; };

    // kiln.combat loads before kiln.world: the kind registers all the same
    kc::gatebind::boot(&api, svc, side);
    check(kc::gatebind::registered(), "creatureState registers with the Gate while kiln.world is not there yet");
    KilnGateField fd{};
    fd.size = sizeof fd;
    KilnGateKey k{};
    check(gate.resolve(ks("creatureState[e:16].health"), &fd, &k) != KILN_OK, "without kiln.world no entity is known (e:16 resolves to nothing)");

    // kiln.world loads: the next resolve finds it (never the absence cached at boot)
    g_world_up = true;
    const int asks = g_world_asks;
    std::memset(&k, 0, sizeof k);
    const KilnResult rc = gate.resolve(ks("creatureState[e:16].health"), &fd, &k);
    check(rc == KILN_OK && k.a == 16, "once kiln.world is there, creatureState[e:16].health resolves (rc " + std::to_string(rc) + ")");
    check(g_world_asks > asks, "the binder asked for kiln.world again after boot");
    check(gate.resolve(ks("creatureState[e:99].health"), &fd, &k) != KILN_OK, "an id kiln.world does not know is still no key");
    const uint32_t hf = kc::gatebind::field_index("health");
    KilnContentValue v{};
    KilnGateKey vk{};
    check(kc::gatebind::value(16, hf, &vk, &v) && v.i == 50 && vk.a == 16, "the old APIs' journal finds the entity's key and value now");
    // once found, kiln.world is kept (no lookup per key)
    const int after = g_world_asks;
    for (int i = 0; i < 10; ++i) gate.resolve(ks("creatureState[e:17].health"), &fd, &k);
    check(g_world_asks == after, "kiln.world is looked up once it is there, not per key");
    players.header = {sizeof players, KILN_PLAYERS_VERSION};
    players.get = [](KilnEntity e, KilnPlayer* out) -> KilnResult {
        if (e != player.entity) return KILN_ERR_NOT_FOUND;
        *out = player;
        return KILN_OK;
    };
    players.subscribe = [](KilnOwner, KilnPlayerEventFn fn, void*, KilnHandle*) -> KilnResult {
        player_event = fn;
        return KILN_OK;
    };
    kc::gatebind::ready();
    player.entity = 16;
    player.state = KILN_PLAYER_IN_GAME;
    player.joined_step = 42;
    const auto mod = core.make("mod:pins");
    KilnGateHold pin{};
    pin.size = sizeof pin;
    pin.kind = KILN_GATE_PIN;
    pin.field = gate.field_by_name("creatureState", "invulnerable");
    pin.key = {sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, 16, 0};
    pin.lo = pin.hi = kc::cstate::v_bool(true);
    pin.cadence = KILN_GATE_CADENCE_INLINE;
    KilnHandle handle = 0;
    uint64_t pin_ticket = 0;
    // A direct key can be submitted before the world snapshot catches up to the players snapshot.
    g_entities.erase(16);
    check(gate.hold(mod, &pin, &handle, &pin_ticket) == KILN_OK && handle, "pin by field and bare player id");
    g_entities[16] = 7;
    gate.turn(KILN_WORLD_SERVER, 1);
    check(sentinel == 1 && player_event, "the inline pin armed and the binder watches player leaves");
    KilnPlayerEvent left{};
    left.kind = KILN_PLAYER_LEFT;
    left.player = player;
    ++player.joined_step;
    if (player_event) player_event(&left, nullptr);
    check(sentinel == -1, "a new player in the same slot gets no sentinel");
    gate.turn(KILN_WORLD_SERVER, 2);
    check(gate.release(mod, handle, KILN_GATE_REMOVAL_REVERT) == KILN_ERR_NOT_FOUND,
          "the player's old inline hold was dropped with the session");

    core.any_thread = false;
    core.side = KILN_SIDE_CLIENT;
    core.worlds[KILN_WORLD_SERVER] = false;
    core.worlds[KILN_WORLD_CLIENT] = true;
    core.world_thread[KILN_WORLD_CLIENT] = std::this_thread::get_id();
    const uint32_t health = gate.field_by_name("creatureState", "health");
    KilnGateKey stamped{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, creature,
                        kiln::entitystamp::spawn(true, client_spawn_time, 0)};
    // since 0.2.0-dev.32.16 the replica is read only once on_ready found the build's NetworkHealth to be Kiln's view
    KilnResult read_rc = gate.read(svc, health, &stamped, &v);
    check(read_rc != KILN_OK, "before on_ready's NetworkHealth check (or on a build where it differs) a joined client reads no "
                              "replicated health (rc " + std::to_string(read_rc) + ")");
    kc::gatebind::set_network_health(true);
    read_rc = gate.read(svc, health, &stamped, &v);
    check(read_rc == KILN_OK && v.i == 27, "joined client reads NetworkHealth for its stamped creature (rc " + std::to_string(read_rc) + ")");
    char json[32]{};
    size_t len = 0;
    check(gate.read_json(svc, ks("creatureState[e:4711].healthMax"), json, sizeof json, &len) == KILN_OK &&
              std::string(json) == "90", "joined client resolves a bare creature id and reads replicated maximum health");

    ++client_generation;
    ++client_spawn_time;
    read_rc = gate.read(svc, health, &stamped, &v);
    check(read_rc == KILN_ERR_NOT_FOUND, "joined client rejects the old spawn stamp after id reuse (rc " + std::to_string(read_rc) + ")");
    KilnGateKey generation{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, creature, client_generation - 1};
    check(gate.read(svc, health, &generation, &v) == KILN_ERR_NOT_FOUND, "joined client rejects the old world generation");
    generation.b = client_generation;
    check(gate.read(svc, health, &generation, &v) == KILN_OK && v.i == 27, "joined client accepts the replacement's generation");

    auto write = wr(health, generation, vi(12));
    uint64_t ticket = 0;
    const KilnResult write_rc = gate.write(svc, &write, &ticket);
    const auto reply = res(gate, ticket);
    check(write_rc == KILN_OK && reply.outcome == KILN_GATE_REFUSED && has(reply.reason, "gate:server_owned"),
          "joined client health writes still require the server");

    core.worlds[KILN_WORLD_SERVER] = true;
    core.world_thread[KILN_WORLD_SERVER] = std::this_thread::get_id();
    g_entities[creature] = client_generation;
    check(gate.read(svc, health, &generation, &v) == KILN_OK && v.i == 50,
          "hosting client reads authoritative health 50 on the server tick while NetworkHealth is 27");
    kc::gatebind::set_network_health(false);
    check(gate.read(svc, health, &generation, &v) == KILN_OK && v.i == 50,
          "a build whose NetworkHealth differs: the hosting client's authoritative read is unchanged");
    return finish("gate_binder_test");
}

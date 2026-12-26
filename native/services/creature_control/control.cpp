// SPDX-License-Identifier: MIT
// kiln.creature_control v1 (kiln-creature-control.dll): the service. Publishes the table, runs the layout guard against
// kiln.types, registers the broker's world program, reports the operational row creature_control, and drives the broker
// from the server world's Pre (the transition step, at a job barrier). The game side of the broker (Game) reads bodies
// through kiln.world on the tick thread and holds the broker's AI-off layer through kiln.creatures. Process-pinned:
// a service DLL is never unloaded, so a body it changed is never left without the code that restores it.
// Contract: native/core/abi/services/kiln_creature_control.h; docs/kiln/services/creature-control.md.
// gate: binder creatureState (a body's control leases: the broker's acquire and release are creatureState's
// acquireControl / releaseControl actions of the asking owner, counted in the Gate's action records)
#include <windows.h>
#include "game_functions/world.g.h"
#include <algorithm>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include "services/kiln_labbot.h"
#include "../combat/gate_note.h"
#include "flight_gate.h"
#include "ground_pivot.h"
#include "internal.h"
#include "services/kiln_caps.h"
#include "services/kiln_creatures.h"
#include "services/kiln_hooks.h"
#include "services/kiln_spawn.h"
#include "services/kiln_types.h"

namespace kcc {

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
Broker* g_broker = nullptr;
Layout g_layout{};
kc::gatenote::Notes g_gate_notes;  // the leases as creatureState actions (counted under the asking owner)

void logf(int32_t level, const char* fmt, ...) {
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n < 0) return;
    if (n >= static_cast<int>(sizeof buf)) n = sizeof buf - 1;
    if (g_api) g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(n)});
}

bool on_tick() { return g_api && g_api->on_tick_thread && g_api->on_tick_thread(); }

namespace {

constexpr char kRow[] = "creature_control";
// The reflected entity-generation member is the parent ID and explicit CreateEntity can bypass next_id: the ground
// drivers run only under kiln.world's entity lifetime ledger (kiln.internal.world.lifetime, dev.33), whose incarnation
// the broker binds, checks at every Pre and right before every write and op (Broker::set_lifetime).
const KilnWorldLifetimeInternalApi* g_lifetime = nullptr;  // set at on_ready while the ledger covers the world
std::string g_lifetime_why = "kiln.world's entity lifetime ledger was not asked";
constexpr char kFlightLedgerHold[] =
    "EntityLifetimeUnverified: flight has not been requalified under kiln.world's entity lifetime ledger";

const KilnWorldApi* W = nullptr;
const KilnCreaturesApi* C = nullptr;
const KilnSpawnApi* S = nullptr;
int64_t g_world_storage = -1, g_next_id = -1;  // the engine's entity counter (sigdb: world.storage, items/storage.next_id)
const KilnCapsApi* g_caps = nullptr;
bool g_ready = false;        // on_ready ran and everything the broker needs is there
std::string g_off = "kiln.creature_control has not started";
uint64_t g_sim_ns = 0;
bool g_abilities_ok = false;  // the layout guard matched Actor.currentAbilityMask and its flags
std::atomic<uint64_t> g_stopped{0};  // the server world session that is being destroyed (STOPPING), 0 = none
std::atomic<bool> g_program_checked{false};
bool g_lifecycle_watched = false;
void init_lab_gates(); bool flight_lab_present(); void refresh_lab_gates();
uint32_t hash(const char* name) { return W ? W->component_hash(KilnStr{name, std::strlen(name)}) : 0; }
uint32_t h_actor = 0, h_input = 0, h_steering = 0, h_dyn = 0, h_player = 0;

// A guarded copy of game memory. Nothing with a destructor lives in this frame.
bool seh_read(const void* p, void* out, size_t n) {
    if (!p) return false;
    __try {
        std::memcpy(out, p, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool seh_write(void* p, const void* in, size_t n) {
    if (!p) return false;
    __try {
        std::memcpy(p, in, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

class LiveGame final : public Game {
public:
    BodyRead read(KilnEntity e) override {
        BodyRead r;
        if (!W || !W->exists(e)) return r;
        r.exists = true;
        uint32_t na = 0, ni = 0, ns = 0, nd = 0, np = 0;
        r.player = W->component(e, h_player, &np) != nullptr;
        const auto* a = static_cast<const uint8_t*>(W->component(e, h_actor, &na));
        const auto* in = static_cast<const uint8_t*>(W->component(e, h_input, &ni));
        r.actor = a != nullptr;
        r.input = in != nullptr;
        r.steering = W->component(e, h_steering, &ns) != nullptr;
        r.enemy_ai = W->component(e, h_dyn, &nd) != nullptr;
        const Layout& L = g_layout;
        if (g_lifetime) {
            uint32_t incarnation = 0;
            const KilnResult rc = g_lifetime->current(e, &incarnation);
            r.observe_lifetime(rc, incarnation);
        }
        if (a && in && na >= L.actor_state + 8 && na > L.actor_play_state && ni >= L.input_trigger_sequence + 4) {
            uint64_t state = 0;
            uint8_t play = 0;
            uint32_t seq = 0;
            if (seh_read(a + L.actor_state, &state, 8) && seh_read(a + L.actor_play_state, &play, 1) &&
                seh_read(in + L.input_trigger_sequence, &seq, 4)) {
                r.readable = true;
                r.ready = ((state >> L.bit_ready) & 1) != 0;
                r.dead = ((state >> L.bit_dead) & 1) != 0;
                r.action_active = ((play >> L.bit_active) & 1) != 0;
                r.trigger_queued = seq != 0;
            }
        }
        return r;
    }

    bool steering_bytes(KilnEntity e, std::vector<uint8_t>* out) override {
        uint32_t n = 0;
        const void* p = W ? W->component(e, h_steering, &n) : nullptr;
        if (!p || n == 0 || n > 4096) return false;
        out->resize(n);
        if (!seh_read(p, out->data(), n)) {
            out->clear();
            return false;
        }
        return true;
    }

    // What the creature's own AI step would give it (its features, as kiln.creatures reads them), ORed into the Actor the
    // game reads while no action runs. The game copies it to NetworkActor, so players' games get it from the server.
    uint32_t give_movement(KilnEntity e) override {
        if (!g_abilities_ok || !W || !C || !C->inspect) return 0;
        KilnCreatureInfo info{};
        info.size = sizeof info;
        if (C->inspect(e, &info) != KILN_OK) return 0;
        uint32_t n = 0, mask = 0;
        auto* a = static_cast<uint8_t*>(const_cast<void*>(W->component(e, h_actor, &n)));
        const uint32_t off = g_layout.actor_abilities;
        if (!a || n < off + 4 || !seh_read(a + off, &mask, 4)) return 0;
        const uint32_t added = movement_abilities((info.flags & KILN_CREATURE_I_AI) != 0, info.features_template,
                                                  info.features_enabled, info.features_disabled) &
                               ~mask;
        if (!added) return 0;
        mask |= added;
        return seh_write(a + off, &mask, 4) ? added : 0;
    }

    KilnResult ai_layer(KilnEntity e, bool off) override {
        return C ? C->ai_switch(g_owner, e, off ? 0u : 1u) : KILN_ERR_UNAVAILABLE;
    }

    int ai_enabled(KilnEntity e) override {
        uint32_t on = 0;
        if (!C || !C->ai_switch_get || C->ai_switch_get(e, &on) != KILN_OK) return -1;
        return on ? 1 : 0;
    }

    bool destroy(KilnEntity e) override { return S && S->destroy && S->destroy(e) == KILN_OK; }

    KilnResult spawn_mover(const KilnMoverSpawnCommand& command, KilnEntity* out) override {
        if (!S || !S->spawn) return KILN_ERR_UNAVAILABLE;
        KilnSpawnRequest request{};
        request.size = KILN_SPAWN_REQUEST_V1_SIZE;
        request.flags = KILN_SPAWN_TRANSIENT | KILN_SPAWN_NO_TRACK;
        std::memcpy(request.template_guid.b, command.template_id, sizeof command.template_id);
        request.position = command.position;
        request.yaw_degrees = command.yaw_degrees;
        return S->spawn(&request, out);
    }

    bool mover_compatible(KilnEntity entity) override { return ground_shape(entity); }

    bool entity_counter(uint32_t* out) override {
        if (g_world_storage < 0 || g_next_id <= 0 || !g_api->world) return false;
        // the world's storage is embedded at world.storage; its next-id counter at items/storage.next_id (as kiln.items
        // reads it for its stamps)
        const uintptr_t world = g_api->world(KILN_WORLD_SERVER);
        if (!world) return false;
        return seh_read(reinterpret_cast<const void*>(world + static_cast<uintptr_t>(g_world_storage + g_next_id)), out, 4);
    }

    void log(int32_t level, const std::string& text) override { logf(level, "%s", text.c_str()); }

    // As the Gate names it in its reports (a revoked owner's name is still known). No lock of the broker's is held here.
    std::string owner_name(KilnOwner owner) override {
        const auto* gate = static_cast<const KilnGateInternalApi*>(
            g_api->service(KilnStr{KILN_GATE_INTERNAL_SERVICE, sizeof(KILN_GATE_INTERNAL_SERVICE) - 1}, KILN_GATE_INTERNAL_VERSION));
        KilnGateOwnerInfo info{};
        info.size = sizeof info;
        if (gate && gate->header.version == KILN_GATE_INTERNAL_VERSION &&
            gate->header.size >= offsetof(KilnGateInternalApi, owner_info) + sizeof(void*) && gate->owner_info) {
            const KilnResult rc = gate->owner_info(owner, &info);
            info.label[sizeof info.label - 1] = '\0';
            if ((rc == KILN_OK || rc == KILN_ERR_REVOKED) && info.label[0]) return info.label;
        }
        return Game::owner_name(owner);
    }
};

LiveGame g_game;

void report(bool on, uint32_t reason, const std::string& text) {
    if (!g_caps || !g_caps->report) return;
    g_caps->report(g_owner, KilnStr{kRow, sizeof kRow - 1}, on ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                   on ? KILN_CAP_REASON_NONE : reason, KilnStr{text.data(), text.size()});
}

void go_off(uint32_t reason, const std::string& why) {
    g_off = why;
    if (g_broker) g_broker->set_operational(false, why);
    report(false, reason, why);
    ground_report(reason, "creature control broker unavailable: " + why);
    jump_report(reason, "creature control broker unavailable: " + why);
    flight_report(reason, "creature control broker unavailable: " + why);
    landing_report(reason, "creature control broker unavailable: " + why);
    flight_profiles_report(reason, "creature control broker unavailable: " + why);
    ridden_report(reason, "creature control broker unavailable: " + why);
    logf(KILN_LOG_WARN, "creature_control is off: %s", why.c_str());
}

// The server world's epoch: its session number while one runs in this process (and is not being destroyed), else 0.
uint64_t current_epoch() {
    if (!g_api || g_api->size < offsetof(KilnApi, session) + sizeof(g_api->session) || !g_api->session) return 0;
    KilnSessionInfo s{};
    s.size = sizeof s;
    if (g_api->session(&s) != KILN_OK || !s.worlds[KILN_WORLD_SERVER]) return 0;
    const uint64_t epoch = s.sessions[KILN_WORLD_SERVER];
    return epoch == g_stopped.load(std::memory_order_acquire) ? 0 : epoch;
}

void KILN_CALL on_pre(const KilnTickInfo* tick, void*) {
    if (!g_broker) return;
    const uint64_t epoch = current_epoch();
    g_broker->set_world(epoch, "the server world ended");
    pets_pre(epoch, tick ? tick->step : 0);
    uint32_t broker_id = 0;
    // once a server world runs its programs, the broker's program must be in it, or nothing can be moved
    if (g_ready && epoch) {
        const uint32_t st = program_state(&broker_id);
        if (st == KILN_PROGRAM_ACTIVE) {
            if (!g_program_checked.exchange(true, std::memory_order_relaxed))
                logf(KILN_LOG_INFO, "program kiln_creature_control is active in server world %llu", static_cast<unsigned long long>(epoch));
        } else if (st != KILN_PROGRAM_PENDING) {
            broker_id = 0;
            // two-phase withdrawal: nothing can be moved or restored without the program; the row goes off now, every
            // bound body is quarantined (its leases lose authority at once) and retired from the next Pre on
            g_program_checked.store(true, std::memory_order_relaxed);
            g_ready = false;
            const std::string why = "the world program kiln_creature_control is not running (state " + std::to_string(st) +
                                    "): kiln.log says why";
            go_off(KILN_CAP_REASON_FAULTED, why);
            g_broker->withdraw(why);
        }
    }
    ground_program_update(epoch, broker_id, tick ? tick->step : 0);
    ground_jump_pre(ground_ready(epoch) ? epoch : 0, tick);
    ground_pivot_pre(ground_ready(epoch) ? epoch : 0, tick);
    const uint32_t delta = tick ? std::min<uint32_t>(tick->clock_delta, 60u) : 0;  // 60 Hz clock; one step at most 1 s
    g_sim_ns += static_cast<uint64_t>(delta) * kSecond / 60;
    std::vector<Op> ops;
    g_broker->pre(g_sim_ns, &ops);
    program_publish(std::move(ops));
    refresh_lab_gates();
    flight_pre(epoch, broker_id, tick, g_sim_ns);
}

void KILN_CALL on_world(const KilnWorldEvent* ev, void*) {
    if (!ev || ev->kind != KILN_WORLD_SERVER) return;
    // the destroying thread: only flags here; the next Pre (of the next world) ends the leases. can_drive is false from now.
    if (ev->event == KILN_WORLD_STOPPING) g_stopped.store(ev->session, std::memory_order_release);
    if (ev->event == KILN_WORLD_STARTED) g_program_checked.store(false, std::memory_order_relaxed);
}

void KILN_CALL on_owner_retiring(KilnOwner owner, void*) {
    if (g_broker) g_broker->owner_retiring(owner);  // no game calls on the revoking thread
}

// ---- the table ----

#define TICK_ONLY()                                              \
    do {                                                         \
        if (!g_broker) return KILN_ERR_UNAVAILABLE;              \
        if (auto rc = control_phase(); rc != KILN_OK) return rc; \
    } while (0)

KilnResult KILN_CALL t_bind_body(KilnOwner owner, KilnEntity entity, uint32_t kind, uint32_t retire, KilnControlBodyKey* out) {
    TICK_ONLY();
    g_broker->set_world(current_epoch(), "the server world ended");  // a stopping world binds nothing
    return g_broker->bind(owner, entity, kind, retire, out);
}
const char* lease_state_name(uint32_t s) {
    switch (s) {
        case KILN_CONTROL_PENDING: return "pending";
        case KILN_CONTROL_ACTIVE: return "active";
        case KILN_CONTROL_PREEMPTED: return "preempted";
        case KILN_CONTROL_RELEASED: return "released";
        default: return "failed";
    }
}
KilnResult KILN_CALL t_acquire(KilnOwner owner, const KilnControlRequest* request, KilnControlState* out) {
    TICK_ONLY();
    const KilnResult rc = g_broker->acquire(owner, request, out);
    if (rc == KILN_OK && request && out) {
        char args[96], receipt[128];
        std::snprintf(args, sizeof args, "{\"request\":{\"role\":%u}}", request->role);
        std::snprintf(receipt, sizeof receipt, "{\"lease\":%llu,\"state\":\"%s\"}", static_cast<unsigned long long>(out->lease),
                      lease_state_name(out->lease_state));
        g_gate_notes.noted(owner, "acquireControl", request->body.entity, args, receipt, "CreatureControl.Acquire",
                           out->lease ? KILN_GATE_APPLIED : KILN_GATE_REFUSED, out->lease ? "" : "gate:refused: the broker refused the lease");
    }
    return rc;
}
KilnResult KILN_CALL t_query(KilnOwner, KilnHandle lease, KilnControlState* out) {
    if (!g_broker) return KILN_ERR_UNAVAILABLE;
    return g_broker->query(lease, out);
}
KilnResult KILN_CALL t_can_drive(KilnOwner owner, KilnHandle lease, KilnControlBodyKey body, uint64_t seq, uint32_t* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    *out = 0;
    if (!g_broker) return KILN_ERR_UNAVAILABLE;
    if (body.world_epoch == g_stopped.load(std::memory_order_acquire)) return KILN_OK;  // that world is being destroyed
    *out = g_broker->can_drive(owner, lease, body, seq);
    return KILN_OK;
}
KilnResult KILN_CALL t_release(KilnOwner owner, KilnHandle lease) {
    TICK_ONLY();
    KilnControlState before{};
    before.size = sizeof before;
    const bool known = g_broker->query(lease, &before) == KILN_OK && before.body.entity;
    const KilnResult rc = g_broker->release(owner, lease);
    if (rc == KILN_OK && known) {
        char receipt[64];
        std::snprintf(receipt, sizeof receipt, "{\"lease\":%llu}", static_cast<unsigned long long>(lease));
        g_gate_notes.noted(owner, "releaseControl", before.body.entity, "{}", receipt, "CreatureControl.Release");
    }
    return rc;
}
KilnResult KILN_CALL t_notices(KilnOwner owner, KilnControlState* out, uint32_t capacity, uint32_t* written, uint32_t* resync) {
    TICK_ONLY();
    return g_broker->notices(owner, out, capacity, written, resync);
}
KilnResult KILN_CALL t_quarantine(KilnControlBodyKey body, uint32_t cause) {
    if (!g_broker) return KILN_ERR_UNAVAILABLE;
    return g_broker->quarantine(body, cause);  // any thread: atomics only
}
KilnResult KILN_CALL t_body_retired(KilnOwner owner, KilnControlBodyKey body) {
    TICK_ONLY();
    return g_broker->body_retired(owner, body);
}
uint32_t KILN_CALL t_root_policy(uint64_t epoch, KilnEntity root) { return g_broker ? g_broker->root_policy(epoch, root) : 0; }
KilnResult KILN_CALL t_next_request(KilnOwner owner, uint64_t* out) {
    TICK_ONLY();
    return g_broker->next_request(owner, out);
}
KilnResult KILN_CALL t_release_body(KilnOwner owner, KilnControlBodyKey body) {
    TICK_ONLY();
    return g_broker->release_body(owner, body);
}

KilnResult KILN_CALL t_drive_ground(KilnOwner owner, const KilnGroundDriveCommand* command, uint32_t* result) {
    TICK_ONLY();
    return ground_submit(owner, command, result);
}

KilnResult KILN_CALL t_spawn_mover(KilnOwner owner, const KilnMoverSpawnCommand* command, KilnControlState* out) {
    TICK_ONLY();
    if (!command) return KILN_ERR_INVALID_ARGUMENT;
    if (!ground_ready(current_epoch())) return KILN_ERR_UNAVAILABLE;
    return g_broker->spawn_mover(owner, *command, out);
}

KilnResult KILN_CALL t_retire_mover(KilnOwner owner, KilnControlBodyKey body) {
    TICK_ONLY();
    if (body.world_epoch != current_epoch()) return KILN_ERR_NOT_FOUND;
    return g_broker->retire_mover(owner, body);
}

KilnResult KILN_CALL t_start_flight(KilnOwner owner, const KilnFlightAuthority* a, const KilnFlightProfile* p, KilnFlightState* s) {
    TICK_ONLY();
    return flight_start(owner, a, p, s);
}

KilnResult KILN_CALL t_drive_flight(KilnOwner owner, const KilnFlightCommand* command, uint32_t* result) {
    TICK_ONLY();
    return flight_submit(owner, command, result);
}

KilnResult KILN_CALL t_inspect_flight(KilnOwner owner, const KilnFlightAuthority* a, KilnFlightState* s) {
    TICK_ONLY();
    return flight_inspect(owner, a, s);
}

KilnResult KILN_CALL t_land_flight(KilnOwner owner, const KilnFlightAuthority* a, const KilnVec3* site, KilnFlightState* s) {
    TICK_ONLY();
    return flight_land(owner, a, site, s);
}

// The calls of 0.2.0-dev.33.28 say no first: a refusal for the thread leaves no yes behind either.
KilnResult KILN_CALL t_take_off(KilnOwner owner, const KilnFlightAuthority* a, const KilnFlightTakeOff* t, KilnFlightState* s) {
    no_answer(s);
    TICK_ONLY();
    return flight_take_off(owner, a, t, s);
}

KilnResult KILN_CALL t_drive_flight_velocity(KilnOwner owner, const KilnFlightVelocity* v, uint32_t* result) {
    no_answer(result);
    TICK_ONLY();
    return flight_submit_velocity(owner, v, result);
}

KilnResult KILN_CALL t_read_flight(KilnOwner owner, const KilnFlightAuthority* a, KilnFlightReading* r) {
    no_answer(r);
    TICK_ONLY();
    return flight_read(owner, a, r);
}

KilnResult KILN_CALL t_check_landing(KilnOwner owner, const KilnFlightAuthority* a, const KilnFlightLanding* l, KilnLandingCheck* c) {
    no_answer(c);
    TICK_ONLY();
    return flight_check_landing(owner, a, l, c);
}

KilnResult KILN_CALL t_land(KilnOwner owner, const KilnFlightAuthority* a, const KilnFlightLanding* l, KilnLandingCheck* c) {
    no_answer(c);
    TICK_ONLY();
    return flight_land_checked(owner, a, l, c);
}

KilnResult KILN_CALL t_cancel_landing(KilnOwner owner, const KilnFlightAuthority* a, KilnFlightState* s) {
    no_answer(s);
    TICK_ONLY();
    return flight_cancel_landing(owner, a, s);
}

const KilnCreatureControlApi kTable = {
    {sizeof(KilnCreatureControlApi), KILN_CREATURE_CONTROL_VERSION},
    &t_bind_body, &t_acquire, &t_query, &t_can_drive, &t_release, &t_notices,
    &t_quarantine, &t_body_retired, &t_root_policy, &t_next_request, &t_release_body, &t_drive_ground, &t_spawn_mover, &t_retire_mover,
    &t_start_flight, &t_drive_flight, &t_inspect_flight, &t_land_flight,
    &t_take_off, &t_drive_flight_velocity, &t_read_flight, &t_check_landing, &t_land, &t_cancel_landing,
};

void KILN_CALL on_ready(void*) {
    g_caps = static_cast<const KilnCapsApi*>(g_api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, 1));
    if (g_caps && g_caps->header.size < offsetof(KilnCapsApi, report) + sizeof(g_caps->report)) g_caps = nullptr;
    // 1. the layout guard: every path the broker reads or writes, by the game's own reflection
    const auto* types = static_cast<const KilnTypesApi*>(g_api->service(KilnStr{KILN_TYPES_SERVICE, sizeof(KILN_TYPES_SERVICE) - 1}, 1));
    const GuardResult guard = run_guard(types, &g_layout);
    log_guard(g_api, g_owner, guard);
    if (!guard.broker_ok) return go_off(KILN_CAP_REASON_SYMBOL_MISSING, "layout guard: " + guard.why);
    SteeringLayout sl;
    sl.size = g_layout.steering_size;
    sl.query_id = g_layout.steering_query_id;
    sl.desired_velocity = g_layout.steering_desired_velocity;
    sl.velocity = g_layout.steering_velocity;
    g_broker->set_layout(sl);
    g_abilities_ok = guard.abilities_ok;
    if (!g_abilities_ok)
        logf(KILN_LOG_WARN, "a creature taken over keeps what its AI left of moving and turning: layout guard: %s",
             guard.abilities_why.c_str());
    // 2. kiln.world: entity reads, the program, write_other
    W = static_cast<const KilnWorldApi*>(g_api->service(KilnStr{KILN_WORLD_SERVICE, sizeof(KILN_WORLD_SERVICE) - 1}, 1));
    if (!W || W->header.size < offsetof(KilnWorldApi, capabilities) + sizeof(W->capabilities) || !W->capabilities ||
        !(W->capabilities() & KILN_WORLD_CAP_WRITE_OTHER) || !W->status || !W->exists || !W->component ||
        !W->component_hash || !W->register_program || !W->unregister_program || !W->program_slot || !W->program_info ||
        !W->write_other || !W->queue_remove || !W->queue_add) {
        W = nullptr;
        return go_off(KILN_CAP_REASON_SERVICE_MISSING, "needs kiln.world with programs and write_other");
    }
    KilnWorldStatus ws{};
    ws.size = sizeof ws;
    if (W->status(&ws) != KILN_OK || !ws.programs)
        return go_off(KILN_CAP_REASON_SERVICE_MISSING, "kiln.world cannot register programs on this build");
    h_actor = hash("Actor");
    h_input = hash("ActorInput");
    h_steering = hash("SteeringAgent");
    h_dyn = hash("DynamicEnemy01BehaviorState");
    h_player = hash("PlayerInput");
    if (!h_actor || !h_input || !h_steering || !h_dyn || !h_player)
        return go_off(KILN_CAP_REASON_SYMBOL_MISSING, "missing creature control component identity");
    // 3. kiln.creatures: the broker's own AI-off layer
    C = static_cast<const KilnCreaturesApi*>(g_api->service(KilnStr{KILN_CREATURES_SERVICE, sizeof(KILN_CREATURES_SERVICE) - 1}, 1));
    if (!C || C->header.size < offsetof(KilnCreaturesApi, ai_switch_get) + sizeof(C->ai_switch_get) ||
        !C->ai_switch || !C->ai_switch_get) {
        C = nullptr;
        return go_off(KILN_CAP_REASON_SERVICE_MISSING, "needs kiln.creatures with ai_switch");
    }
    // Retirement is part of every binding's consent and of withdrawal: do not admit bodies without its implementation.
    S = static_cast<const KilnSpawnApi*>(g_api->service(KilnStr{KILN_SPAWN_SERVICE, sizeof(KILN_SPAWN_SERVICE) - 1}, 1));
    if (S && S->header.size < offsetof(KilnSpawnApi, destroy) + sizeof(S->destroy)) S = nullptr;
    if (!S || !S->destroy)
        return go_off(KILN_CAP_REASON_SERVICE_MISSING, "needs kiln.spawn with destroy to retire bodies after a fatal failure");
    int64_t wst = -1, nid = -1;
    if (g_api->constant && g_api->constant(KilnStr{"world.storage", 13}, &wst) == KILN_OK &&
        g_api->constant(KilnStr{"items/storage.next_id", 21}, &nid) == KILN_OK &&
        wst >= 0 && nid > 0 && nid < 0x10000 && (nid & 3) == 0) {
        g_world_storage = wst;
        g_next_id = nid;
    } else {
        logf(KILN_LOG_INFO, "the entity counter is not resolved on this build: the identity check (a counter that goes down) is off");
    }
    inject_init();
    const auto* hooks = static_cast<const KilnHooksApi*>(g_api->service(KilnStr{"kiln.hooks", 10}, 2));
    KilnHandle observer = 0;
    if (!hooks || hooks->header.size < offsetof(KilnHooksApi, subscribe_owner_retiring) + sizeof(hooks->subscribe_owner_retiring) ||
        !hooks->subscribe_owner_retiring || hooks->subscribe_owner_retiring(g_owner, &on_owner_retiring, nullptr, &observer) != KILN_OK)
        return go_off(KILN_CAP_REASON_SERVICE_MISSING, "needs kiln.hooks with owner retirement notifications");
    // 4. the program
    std::string why;
    if (!program_register(W, &why)) return go_off(KILN_CAP_REASON_FAULTED, why);
    KilnBuildInfo build{};
    build.size = sizeof build;
    {
        const auto* t = static_cast<const KilnWorldLifetimeInternalApi*>(g_api->service(
            KilnStr{KILN_WORLD_LIFETIME_INTERNAL_SERVICE, sizeof(KILN_WORLD_LIFETIME_INTERNAL_SERVICE) - 1},
            KILN_WORLD_LIFETIME_INTERNAL_VERSION));
        char why[192] = "";
        if (!t || t->header.version != KILN_WORLD_LIFETIME_INTERNAL_VERSION || t->header.size < sizeof(KilnWorldLifetimeInternalApi) ||
            !t->ready || !t->current || !t->same) {
            g_lifetime_why = "kiln.world publishes no entity lifetime ledger (kiln.internal.world.lifetime)";
        } else if (t->ready(why, sizeof why) != KILN_OK) {
            g_lifetime_why = why[0] ? why : "kiln.world's entity lifetime ledger does not cover the server world";
        } else {
            g_lifetime = t;
            g_lifetime_why.clear();
            g_broker->set_lifetime(t->same);
        }
        logf(KILN_LOG_INFO, g_lifetime ? "bodies bind under kiln.world's entity lifetime ledger (incarnation checked before every write)"
                                       : "no entity lifetime ledger: %s; bodies bind as before and ground drive and flight stay off",
             g_lifetime_why.c_str());
    }
    init_lab_gates();
    if (!kiln::gate::functions::bound()) kiln::gate::functions::bind_from(g_api);
    const bool build_ok = g_api->build_info && g_api->build_info(&build) == KILN_OK && build.verified && build.hooks_enabled;
    if (!g_lifetime) {
        const std::string hold = "EntityLifetimeUnverified: " + g_lifetime_why;
        ground_report(KILN_CAP_REASON_POLICY, hold);
        jump_report(KILN_CAP_REASON_POLICY, hold);
    } else if (!g_caps || !g_caps->find || !g_caps->report) {
        ground_report(KILN_CAP_REASON_SERVICE_MISSING, "ground drive needs capability policy and reporting");
        jump_report(KILN_CAP_REASON_SERVICE_MISSING, "ground jump needs capability policy and reporting");
    } else if (!build_ok || kiln_caps_held(g_caps, KilnStr{kGroundRow, sizeof kGroundRow - 1})) {
        const char* why_off = build_ok ? "ground drive is held by capability policy" : "ground drive needs a verified build with hooks enabled";
        ground_report(KILN_CAP_REASON_POLICY, why_off);
        jump_report(KILN_CAP_REASON_POLICY, why_off);
    } else if (!g_lifecycle_watched) {
        ground_report(KILN_CAP_REASON_SERVICE_MISSING, "ground drive needs server world lifetime notifications");
        jump_report(KILN_CAP_REASON_SERVICE_MISSING, "ground drive needs server world lifetime notifications");
    } else if (g_world_storage < 0) {
        ground_report(KILN_CAP_REASON_SYMBOL_MISSING, "ground drive needs the server entity counter to verify body identity");
        jump_report(KILN_CAP_REASON_SYMBOL_MISSING, "ground jump needs the server entity counter to verify body identity");
    } else if (!guard.ground_ok) {
        ground_report(KILN_CAP_REASON_SYMBOL_MISSING, "ground drive layout guard: " + guard.ground_why);
        jump_report(KILN_CAP_REASON_SYMBOL_MISSING, "ground drive layout guard: " + guard.ground_why);
    } else if (!ground_program_register(W, &why)) {
        ground_report(KILN_CAP_REASON_FAULTED, why);
        jump_report(KILN_CAP_REASON_FAULTED, why);
    } else {
        ground_report(KILN_CAP_REASON_SESSION, "awaiting a server world with ordered creature control programs");
        ground_pivot_init(W, guard.pivot_ok);
        constexpr char jump_row[] = "creature_control.ground.jump";
        if (kiln_caps_held(g_caps, KilnStr{jump_row, sizeof jump_row - 1})) {
            jump_report(KILN_CAP_REASON_POLICY, "ground jump is held by capability policy");
        } else if (!guard.jump_ok) {
            jump_report(KILN_CAP_REASON_SYMBOL_MISSING, "ground jump layout guard: " + guard.jump_why);
        } else if (!ground_jump_init(W)) {
            jump_report(KILN_CAP_REASON_SERVICE_MISSING, "the native jump stage depends on checked kiln.world program access");
        } else {
            jump_report(KILN_CAP_REASON_SESSION, "awaiting an active server jump program");
        }
    }
    const auto flight_all_off = [](uint32_t reason, const std::string& text) {
        flight_report(reason, text);
        landing_report(reason, text);
        flight_profiles_report(reason, text);
        ridden_report(reason, text);
        flight_body_report(reason, text);
    };
    const bool flight_allowed = kFlightUnderLedger || flight_lab_present();
    if (!g_lifetime || !flight_allowed) {
        // Flight rests on the same body identity: it needs the lifetime ledger (as ground drive does). While
        // kFlightUnderLedger is false it is held in production and opens only on a disposable lab server with its
        // lab-only marker and kiln.labbot loaded (and kiln.labbot status.available checked on every Pre).
        const std::string hold = g_lifetime ? std::string(kFlightLedgerHold) : "EntityLifetimeUnverified: " + g_lifetime_why;
        flight_all_off(KILN_CAP_REASON_POLICY, hold);
    } else if (!g_caps || !g_caps->find || !g_caps->report) {
        flight_all_off(KILN_CAP_REASON_SERVICE_MISSING, "flight needs capability policy and reporting");
    } else if (kiln_caps_held(g_caps, KilnStr{"creature_control.flight", 23})) {
        flight_all_off(KILN_CAP_REASON_POLICY, "flight is held by capability policy");
    } else if (!build_ok || !g_lifecycle_watched || g_world_storage < 0) {
        flight_all_off(KILN_CAP_REASON_POLICY, "flight needs a verified build with server lifetime and body identity");
    } else if (!guard.ground_ok || !guard.flight_ok) {
        flight_all_off(KILN_CAP_REASON_SYMBOL_MISSING,
                       "flight layout guard: " + (guard.ground_ok ? guard.flight_why : guard.ground_why));
    } else if (!flight_register(W, guard.landing_ok, guard.flight_profile_ok, guard.flight_entry_ok, guard.flight_run_ok, guard.attitude_ok,
                                guard.flight_body_ok, guard.contact_ok, guard.water_ok, &why)) {
        flight_all_off(KILN_CAP_REASON_SYMBOL_MISSING, why);
    } else {
        flight_report(KILN_CAP_REASON_SESSION, "awaiting an ordered flight program in the server world");
    }
    g_ready = true;
    g_off.clear();
    g_broker->set_operational(true, "");
    report(true, KILN_CAP_REASON_NONE, "");
    logf(KILN_LOG_INFO, "kiln.creature_control v%u ready: %u bodies, %u leases, %u tombstones per world at most",
         KILN_CREATURE_CONTROL_VERSION, KILN_CONTROL_MAX_BODIES, KILN_CONTROL_MAX_LEASES, KILN_CONTROL_MAX_TOMBSTONES);
}

bool g_flight_lab_marker = false;
FlightGate g_flight_gate;

bool lab_marker_present(const wchar_t* name) {
    char utf8[1024] = {};
    size_t n = 0;
    if (!g_api || !g_api->path || g_api->path(KILN_PATH_DATA, utf8, sizeof utf8 - 1, &n) != KILN_OK || n == 0 || n >= sizeof utf8)
        return false;
    utf8[n] = 0;
    wchar_t dir[1024] = {};
    if (MultiByteToWideChar(CP_UTF8, 0, utf8, -1, dir, 1024) <= 0) return false;
    std::wstring file(dir);
    file += L"\\kiln.creature_control\\";
    file += name;
    const DWORD attrs = GetFileAttributesW(file.c_str());
    return attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_DIRECTORY) == 0;
}

const KilnLabBotApi* labbot_service() {
    if (!g_api || !g_api->service) return nullptr;
    const auto* bots = static_cast<const KilnLabBotApi*>(
        g_api->service(KilnStr{KILN_LABBOT_SERVICE, sizeof(KILN_LABBOT_SERVICE) - 1}, KILN_LABBOT_VERSION));
    return bots && bots->header.size >= offsetof(KilnLabBotApi, status) + sizeof(bots->status) && bots->status ? bots : nullptr;
}

bool lab_available() {
    const auto* bots = labbot_service();
    if (!bots) return false;
    KilnLabBotStatus status{};
    status.size = sizeof status;
    return bots->status(&status) == KILN_OK && status.available != 0;
}

void refresh_lab_gates() {
    g_flight_gate.refresh(g_lifetime, g_flight_lab_marker, &lab_available);
}

void init_lab_gates() {
    g_flight_lab_marker = lab_marker_present(L"flight-lab");
    refresh_lab_gates();
    if (!kFlightUnderLedger && g_lifetime && flight_lab_present())
        logf(KILN_LOG_WARN, "flight under lifetime ledger is armed via disposable lab switch (requires kiln.labbot)");
}

bool flight_lab_present() {
    return g_flight_lab_marker && labbot_service() != nullptr;
}

}  // namespace

bool ground_lifetime_ready() { return g_lifetime && g_lifetime->ready(nullptr, 0) == KILN_OK; }

void ground_report(uint32_t reason, const std::string& why) {
    if (g_caps && g_caps->report)
        g_caps->report(g_owner, KilnStr{kGroundRow, sizeof kGroundRow - 1},
                       reason == KILN_CAP_REASON_NONE ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                       reason, KilnStr{why.data(), why.size()});
}

void jump_report(uint32_t reason, const std::string& why) {
    constexpr char row[] = "creature_control.ground.jump";
    if (g_caps && g_caps->report)
        g_caps->report(g_owner, KilnStr{row, sizeof row - 1},
                       reason == KILN_CAP_REASON_NONE ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                       reason, KilnStr{why.data(), why.size()});
}

void flight_profiles_report(uint32_t reason, const std::string& why) {
    if (g_caps && g_caps->report) {
        constexpr char row[] = "creature_control.flight.profiles";
        g_caps->report(g_owner, KilnStr{row, sizeof row - 1},
                       reason == KILN_CAP_REASON_NONE ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                       reason, KilnStr{why.data(), why.size()});
    }
}

void landing_report(uint32_t reason, const std::string& why) {
    if (g_caps && g_caps->report) {
        constexpr char row[] = "creature_control.flight.landing";
        g_caps->report(g_owner, KilnStr{row, sizeof row - 1},
                       reason == KILN_CAP_REASON_NONE ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                       reason, KilnStr{why.data(), why.size()});
    }
}

void ridden_report(uint32_t reason, const std::string& why) {
    constexpr char row[] = "creature_control.flight.ridden";
    if (g_caps && g_caps->report)
        g_caps->report(g_owner, KilnStr{row, sizeof row - 1},
                       reason == KILN_CAP_REASON_NONE ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                       reason, KilnStr{why.data(), why.size()});
}

void flight_body_report(uint32_t reason, const std::string& why) {
    constexpr char row[] = "creature_control.flight.body";
    if (g_caps && g_caps->report)
        g_caps->report(g_owner, KilnStr{row, sizeof row - 1},
                       reason == KILN_CAP_REASON_NONE ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                       reason, KilnStr{why.data(), why.size()});
}

void flight_report(uint32_t reason, const std::string& why) {
    constexpr char row[] = "creature_control.flight";
    if (g_caps && g_caps->report)
        g_caps->report(g_owner, KilnStr{row, sizeof row - 1},
                       reason == KILN_CAP_REASON_NONE ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                       reason, KilnStr{why.data(), why.size()});
}

bool world_stopping(uint64_t epoch) { return epoch == g_stopped.load(std::memory_order_acquire); }
bool flight_runtime_allowed() { return g_flight_gate.scripted(); }

uint64_t server_epoch() { return current_epoch(); }
bool body_exists(KilnEntity e) { return W && W->exists(e); }

}  // namespace kcc

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    using namespace kcc;
    if (api->abi_version != KILN_ABI_VERSION || api->size < sizeof(KilnApi)) return KILN_ERR_UNAVAILABLE;
    g_api = api;
    g_owner = owner;
    kiln::gate::functions::bind_from(api);
    g_gate_notes.init(api, owner);
    info->id = KilnStr{KILN_CREATURE_CONTROL_SERVICE, sizeof(KILN_CREATURE_CONTROL_SERVICE) - 1};
    info->version = KilnStr{"1", 1};
    info->on_ready = &on_ready;
    static Broker broker(&g_game);  // process lifetime: the DLL stays loaded until the process ends
    g_broker = &broker;
    KilnHandle h = 0;
    if (KilnResult rc = api->subscribe_tick(owner, KILN_TICK_PRE, &on_pre, nullptr, &h); rc != KILN_OK) return rc;
    g_lifecycle_watched = api->feature && api->feature(KilnStr{"world.lifecycle", 15}) && api->subscribe_world &&
                          api->subscribe_world(owner, &on_world, nullptr, &h) == KILN_OK;
    pets_register(api, owner);  // dev.32: kiln.pets, the pets' native safety module, beside the broker
    return api->register_service(owner, KilnStr{KILN_CREATURE_CONTROL_SERVICE, sizeof(KILN_CREATURE_CONTROL_SERVICE) - 1}, &kTable);
}

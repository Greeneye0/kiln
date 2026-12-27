// SPDX-License-Identifier: MIT
// gate: binder creatureState (kiln.combat registers the kind; creature_state.h is its portable half)
//
// kiln.combat's side of the creatureState binder: the kind registered with kiln.internal.gate at load, its actions attached
// to kiln.internal.gate.actions, the Ops over kiln.combat's own health/attribute/god-mode code (handed in by combat.cpp,
// whose internals they are), kiln.creatures' Gate layer (gate_set / gate_below) and kiln.npcai's entity rows; the old
// APIs' journal (the *_by members' notes, the old hits and heals counted as noted actions) and Combat.SetInvulnerable's
// Gate hold per holder. Boot runs on the loader thread. Server callbacks run on the server tick thread, replica reads on the
// joined client's world thread, and text keys may resolve on any thread.
#include "gate_binder.h"

#include <array>
#include <atomic>
#include <cstdio>
#include <cstring>
#include <map>
#include <memory>
#include <mutex>

#include "services/kiln_creatures.h"
#include "services/kiln_npcai.h"
#include "services/kiln_world.h"

namespace kc::gatebind {
namespace {

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
CombatSide g_side;
std::unique_ptr<cstate::Binder> g_binder;
cstate::Journal g_journal;
const KilnGateApi* g_gate = nullptr;
const KilnGateInternalApi* g_internal = nullptr;
std::atomic<const KilnWorldApi*> g_world{nullptr};
const KilnCreaturesApi* g_creatures = nullptr;
const KilnNpcAiApi* g_npcai = nullptr;
uint32_t g_npcai_owner = 0;
kiln::entitystamp::Source g_stamps;  // the Kiln identity stamps of GateKey.Of(EntityRef)'s keys (kiln.players, kiln.spawn)
bool g_registered = false;
uint64_t g_step = 0;

// the Gate's npcai row of each entity (the binder's own: npcai has no row getter); KILN_REL_GAME everywhere = no row
std::map<uint32_t, std::array<uint8_t, 256>> g_rows;
// Combat.SetInvulnerable's holders as Gate holds: (owner, entity) -> the hold's handle
std::map<std::pair<KilnOwner, uint32_t>, KilnHandle> g_god_holds;

template <class T>
const T* svc(const char* name, uint32_t version) {
    return g_api ? static_cast<const T*>(g_api->service(KilnStr{name, std::strlen(name)}, version)) : nullptr;
}

const KilnCreaturesApi* creatures() {
    if (!g_creatures) {
        const auto* t = svc<KilnCreaturesApi>(KILN_CREATURES_SERVICE, KILN_CREATURES_VERSION);
        if (t && t->header.size >= offsetof(KilnCreaturesApi, gate_below) + sizeof(void*)) g_creatures = t;
    }
    return g_creatures;
}
const KilnNpcAiApi* npcai() {
    if (!g_npcai) {
        g_npcai = svc<KilnNpcAiApi>(KILN_NPCAI_SERVICE, KILN_NPCAI_VERSION);
        if (g_npcai) g_npcai_owner = g_npcai->owner_open(KilnStr{"kiln.gate", 9});
    }
    return g_npcai;
}

const KilnWorldApi* world_table() {
    const auto* w = g_world.load(std::memory_order_acquire);
    if (w) return w;
    w = svc<KilnWorldApi>(KILN_WORLD_SERVICE, KILN_WORLD_VERSION);
    if (!w || w->header.size < offsetof(KilnWorldApi, entity_open) + sizeof(void*) || !w->entity_open) return nullptr;
    g_world.store(w, std::memory_order_release);
    return w;
}

KilnResult open_entity(const KilnWorldApi* w, uint32_t world, uint32_t e, KilnObjectRef* ref) {
    ref->size = sizeof *ref;
    return w ? w->entity_open(g_owner, 1, world, 0, e, ref) : KILN_ERR_UNAVAILABLE;
}

template <typename T>
KilnResult component_snapshot(const KilnWorldApi* w, const KilnObjectRef& ref, uint32_t component, T* out) {
    uint32_t bytes = 0;
    const KilnResult rc = w->ecs_snapshot(g_owner, &ref, component, out, sizeof *out, &bytes);
    if (rc == KILN_ECS_ERR_STALE) return KILN_ERR_NOT_FOUND;
    if (rc == KILN_ERR_BUFFER_TOO_SMALL || (rc == KILN_OK && bytes != sizeof *out)) return KILN_ERR_UNAVAILABLE;
    return rc;
}

std::atomic<bool> g_network_health{false};  // set_network_health: the build's NetworkHealth is Kiln's view

// Validate identity and read NetworkHealth through the same world/session/generation-bound ref. A server tracker
// serial cannot be proved by a client's SpawnTime. Never substitute the replacement entity's health on a mismatch.
KilnResult replicated_health(void*, const KilnGateKey& key, cstate::NetworkHealth* out) {
    if (!g_network_health.load(std::memory_order_relaxed)) return KILN_ERR_UNAVAILABLE;
    if (key.kind != KILN_GATE_KEY_ENTITY || !key.a || key.a > UINT32_MAX) return KILN_ERR_NOT_FOUND;
    const auto* w = world_table();
    if (!w || w->header.size < offsetof(KilnWorldApi, ecs_snapshot) + sizeof(void*) || !w->ecs_snapshot)
        return KILN_ERR_UNAVAILABLE;
    KilnObjectRef ref{};
    if (const KilnResult rc = open_entity(w, KILN_WORLD_CLIENT, static_cast<uint32_t>(key.a), &ref); rc != KILN_OK)
        return rc == KILN_ECS_ERR_STALE ? KILN_ERR_NOT_FOUND : rc;
    constexpr uint32_t kSpawnTime = 0x583963a3u, kNetworkHealth = 0x216eb5f9u;  // FNV-1a of the keen::ecs:: names
    if (key.b > UINT32_MAX) {
        if (key.a <= kiln::entitystamp::kMaxPlayerId || kiln::entitystamp::place_of(key.b) != kiln::entitystamp::kSpawn)
            return KILN_ERR_NOT_FOUND;
        int64_t spawn_time = 0;
        if (const KilnResult rc = component_snapshot(w, ref, kSpawnTime, &spawn_time); rc != KILN_OK) return rc;
        if (key.b != kiln::entitystamp::spawn(true, spawn_time, 0)) return KILN_ERR_NOT_FOUND;
    } else if (key.b && key.b != ref.generation) {
        return KILN_ERR_NOT_FOUND;
    }
    return component_snapshot(w, ref, kNetworkHealth, out);
}

cstate::Ops make_ops() {
    cstate::Ops o;
    o.user = nullptr;
    o.generation = [](void*, uint32_t e, uint32_t* gen) {
        KilnObjectRef ref{};
        if (open_entity(world_table(), KILN_WORLD_SERVER, e, &ref) != KILN_OK) return false;
        *gen = ref.generation;
        return true;
    };
    o.joined_entity = [](void*, uint32_t e) {
        if (g_api->size < offsetof(KilnApi, world) + sizeof(void*) || !g_api->world || g_api->world(KILN_WORLD_SERVER)) return false;
        KilnObjectRef ref{};
        return open_entity(world_table(), KILN_WORLD_CLIENT, e, &ref) == KILN_OK;
    };
    o.replicated_health = &replicated_health;
    o.stamp = [](void*, uint32_t e, uint32_t place, uint64_t* out) { return g_stamps.now(e, place, out); };
    o.health = [](void*, uint32_t e, KilnHealth* out) { return g_side.health(e, out); };
    o.set_health = [](void*, uint32_t e, int32_t v) { return g_side.set_health(e, v); };
    o.attr_get = [](void*, uint32_t e, uint32_t kind, int32_t* out) { return g_side.attr_get(e, kind, out); };
    o.attr_set = [](void*, uint32_t e, uint32_t kind, int32_t v) { return g_side.attr_set(e, kind, v); };
    o.god_has = [](void*, uint32_t e) { return g_side.god_has(e); };
    o.god_holders = [](void*, uint32_t e) { return g_side.god_holders(e); };
    o.god_gate = [](void*, uint32_t e, int s) { g_side.god_gate(e, s); };
    o.old_pin = [](void*, KilnOwner owner, uint32_t e) { return g_god_holds.count({owner, e}) != 0; };  // tick thread
    o.cr_get = [](void*, uint32_t e, uint32_t f, uint32_t i, double* out) -> KilnResult {
        const auto* c = creatures();
        if (!c) return KILN_ERR_UNAVAILABLE;
        KilnCreatureValue v{};
        const KilnResult rc = c->get(e, f, i, &v);
        if (rc == KILN_OK) *out = v.number;
        return rc == KILN_ERR_UNAVAILABLE ? KILN_ERR_NOT_FOUND : rc;  // the entity lacks the component: nothing to read
    };
    o.cr_below = [](void*, uint32_t e, uint32_t f, uint32_t i, double* out) -> KilnResult {
        const auto* c = creatures();
        if (!c) return KILN_ERR_UNAVAILABLE;
        KilnCreatureValue v{};
        const KilnResult rc = c->gate_below(e, f, i, &v);
        if (rc == KILN_OK) *out = v.number;
        return rc;
    };
    o.cr_gate_set = [](void*, uint32_t e, uint32_t f, uint32_t i, double x) -> KilnResult {
        const auto* c = creatures();
        if (!c) return KILN_ERR_UNAVAILABLE;
        KilnCreatureValue v{};
        v.number = x;
        return c->gate_set(g_owner, e, f, i, &v);
    };
    o.cr_gate_clear = [](void*, uint32_t e, uint32_t f, uint32_t i) -> KilnResult {
        const auto* c = creatures();
        if (!c) return KILN_ERR_UNAVAILABLE;
        return c->gate_set(g_owner, e, f, i, nullptr);
    };
    o.rel_get = [](void*, uint32_t e, uint32_t faction, uint32_t* out) -> KilnResult {
        auto it = g_rows.find(e);
        *out = it == g_rows.end() || faction > 255 ? KILN_REL_GAME : it->second[faction];
        return KILN_OK;
    };
    o.rel_set = [](void*, uint32_t e, uint32_t faction, uint32_t rel) -> KilnResult {
        const auto* n = npcai();
        if (!n || !g_npcai_owner || faction > 255) return KILN_ERR_UNAVAILABLE;
        auto& row = g_rows[e];
        row[faction] = static_cast<uint8_t>(rel);
        bool any = false;
        for (uint8_t r : row) any |= r != KILN_REL_GAME;
        const KilnResult rc = n->entity_row(g_npcai_owner, e, any ? row.data() : nullptr);
        if (!any) g_rows.erase(e);
        return rc;
    };
    o.damage = [](void*, KilnOwner owner, const KilnDamageRequest* q, uint64_t* id) { return g_side.damage(owner, q, id); };
    o.hit_status = [](void*, uint64_t id, KilnHitStatus* out) { return g_side.hit_status(id, out); };
    o.heal = [](void*, uint32_t e, int32_t amount, int32_t* healed) { return g_side.heal(e, amount, healed); };
    return o;
}

}  // namespace

void boot(const KilnApi* api, KilnOwner owner, const CombatSide& side) {
    static constexpr char kNoGate[] = "kiln.combat: no Gate on this core: creatureState is not served (the old APIs write as before)";
    static constexpr char kRefused[] = "kiln.combat: the Gate did not take the creatureState kind (the old APIs write as before)";
    g_api = api;
    g_owner = owner;
    g_stamps.init(api);
    g_side = side;
    g_gate = svc<KilnGateApi>(KILN_GATE_SERVICE, KILN_GATE_VERSION);
    g_internal = svc<KilnGateInternalApi>(KILN_GATE_INTERNAL_SERVICE, KILN_GATE_INTERNAL_VERSION);
    world_table();
    g_binder = std::make_unique<cstate::Binder>(make_ops());
    if (!g_internal || g_internal->header.version != KILN_GATE_INTERNAL_VERSION ||
        g_internal->kind_desc_size != sizeof(KilnGateKindDesc) || g_internal->bind_write_size != sizeof(KilnGateBindWrite) ||
        g_internal->header.size < offsetof(KilnGateInternalApi, register_kind) + sizeof(void*)) {
        if (g_api) g_api->log(g_owner, KILN_LOG_INFO, KilnStr{kNoGate, sizeof kNoGate - 1});
        return;
    }
    uint32_t kind = 0, first = 0;
    if (g_internal->register_kind(owner, &g_binder->desc(), &kind, &first) != KILN_OK) {
        g_api->log(g_owner, KILN_LOG_WARN, KilnStr{kRefused, sizeof kRefused - 1});
        return;
    }
    g_registered = true;
    const auto* actions = svc<KilnGateActionsInternalApi>(KILN_GATE_ACTIONS_INTERNAL_SERVICE, KILN_GATE_ACTIONS_INTERNAL_VERSION);
    g_binder->actions().attach(actions, owner, g_binder->desc(), first);
    g_journal.binder = g_binder.get();
    g_journal.first = first;
    g_journal.user = nullptr;
    g_journal.note_fn = [](void*, KilnOwner o, uint32_t f, const KilnGateKey* k, const KilnContentValue* b, const KilnContentValue* a,
                           uint32_t kd, KilnStr src) { return g_internal->note(o, f, k, b, a, kd, src); };
    char line[160];
    const int n = std::snprintf(line, sizeof line, "creatureState is a kind of the Gate (%u fields from %u)", g_binder->desc().field_count, first);
    g_api->log(g_owner, KILN_LOG_INFO, KilnStr{line, static_cast<size_t>(n)});
}

// Invulnerability is enforced inline. There need not be another Gate turn for the old key, so release
// its sentinel (forced on or off) at the leave, and tell the Gate to forget the session's holds.
void KILN_CALL player_event(const KilnPlayerEvent* event, void*) {
    if (event->kind != KILN_PLAYER_LEFT) return;
    const auto& p = event->player;
    const KilnGateKey key{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, p.entity,
                          kiln::entitystamp::player(p.handle, p.joined_step)};
    g_side.god_gate(p.entity, -1);
    std::erase_if(g_god_holds, [&](const auto& entry) { return entry.first.second == p.entity; });
    const auto now = cstate::v_bool(false);
    if (g_internal->header.size >= offsetof(KilnGateInternalApi, foreign) + sizeof(void*) && g_internal->foreign)
        g_internal->foreign(g_journal.first + g_binder->index_of("invulnerable"), &key, &now, KilnStr{"player left", 11});
}

void ready() {
    if (!g_registered) return;
    const auto* players = svc<KilnPlayersApi>(KILN_PLAYERS_SERVICE, KILN_PLAYERS_VERSION);
    KilnHandle h = 0;
    if (players && players->header.size >= offsetof(KilnPlayersApi, subscribe) + sizeof(void*) && players->subscribe)
        players->subscribe(g_owner, &player_event, nullptr, &h);
}

bool registered() { return g_registered; }

void set_network_health(bool matches) { g_network_health.store(matches, std::memory_order_relaxed); }

void pre(uint64_t step) {
    g_step = step;
    if (g_registered && g_binder) g_binder->pump(g_internal, step);
}

void world_reset() {
    if (g_binder) g_binder->reset();
    g_rows.clear();
    g_god_holds.clear();
}

uint32_t field_index(const char* name) { return g_binder ? g_binder->index_of(name) : UINT32_MAX; }

bool value(uint32_t e, uint32_t field, KilnGateKey* key, KilnContentValue* out) {
    return g_registered && g_journal.value(e, field, key, out);
}

void note_value(KilnOwner owner, uint32_t field, const KilnGateKey& key, const KilnContentValue& before,
                const KilnContentValue& after, const char* source) {
    if (!g_registered || !owner || owner == g_owner) return;
    g_journal.note(owner, field, key, before, after, KILN_GATE_ONCE, source);
}

void note_hit(KilnOwner owner, uint64_t id, uint32_t target, bool kill, int32_t amount, const char* source) {
    if (g_registered && owner && owner != g_owner && g_binder) g_binder->note_hit(owner, id, target, kill, amount, source);
}

void note_heal(KilnOwner owner, uint32_t e, int32_t amount, int32_t healed, int32_t health, const char* source) {
    if (g_registered && owner && owner != g_owner && g_binder) g_binder->note_heal(owner, e, amount, healed, health, g_step, source);
}

void note_shroud(KilnOwner owner, uint32_t e, const KilnShroudTimeGain& gain) {
    if (g_registered && owner && owner != g_owner) g_journal.shroud_gain(owner, e, gain);
}

void note_shroud_change(KilnOwner owner, uint32_t e, int32_t before, int32_t after, const char* source) {
    if (g_registered && owner && owner != g_owner) g_journal.shroud_change(owner, e, before, after, source);
}

void god_hold(KilnOwner owner, uint32_t e, bool on) {
    if (!g_registered || !g_gate || !owner || owner == g_owner || !g_binder) return;
    const auto at = std::make_pair(owner, e);
    auto it = g_god_holds.find(at);
    if (!on) {
        if (it != g_god_holds.end()) {
            g_gate->release(owner, it->second, KILN_GATE_REMOVAL_REVERT);
            g_god_holds.erase(it);
        }
        return;
    }
    if (it != g_god_holds.end()) return;  // held already (one hold per owner per field and key)
    KilnGateKey key{};
    if (!g_binder->key_of(e, &key)) return;
    KilnGateHold h{};
    h.size = sizeof h;
    h.kind = KILN_GATE_PIN;
    h.field = g_journal.first + g_binder->index_of("invulnerable");
    h.key = key;
    h.lo = cstate::v_bool(true);
    h.hi = cstate::v_bool(true);
    h.cadence = KILN_GATE_CADENCE_INLINE;
    h.flags = KILN_GATE_SESSION;  // as before the Gate: god mode never outlives the session
    static constexpr char kSrc[] = "Combat.SetInvulnerable";
    h.source = KilnStr{kSrc, sizeof kSrc - 1};
    KilnHandle handle = 0;
    uint64_t ticket = 0;
    if (g_gate->hold(owner, &h, &handle, &ticket) == KILN_OK && handle) g_god_holds[at] = handle;
}

void owner_released(KilnOwner owner) {
    for (auto it = g_god_holds.begin(); it != g_god_holds.end();)
        it = it->first.first == owner ? g_god_holds.erase(it) : std::next(it);  // the Gate releases a revoked owner's holds itself
}

}  // namespace kc::gatebind

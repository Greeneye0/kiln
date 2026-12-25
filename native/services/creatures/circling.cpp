// SPDX-License-Identifier: MIT
// gate: binder creatureState (since 1.0: a mod's circle order on a creature, written into the enemy AI's own circling values in Pre)
// kiln.creatures: circle orders (since 1.0; Kiln.Creatures' CreatureRef.Circle; contract in kiln_creatures.h, "circle
// orders"; evidence docs/re/creatures.md "circling").
//
// The game's enemy AI (enemy01) has a Circling state that flies (or walks) a creature round
// DynamicEnemy01BehaviorState.circlingData: centre, radius, height over the centre, direction. It reads them every step,
// and a fight reads them too where the template says useOuterCircleAsCombatPosition (the Young Dragon's does). So an
// order does not take the creature over: it writes those values in Pre (no slice runs), and the game's own movement,
// animation, attacks and replication do the rest.
//
// What an order writes, and nothing else:
//  - the values it gives (the centre always; radius, height and direction only when given);
//  - with hold fire: the creature's own feature switches so that Combat is off (HandleCondition refuses state Combat
//    then), and, when it fights already, its state, once no attack of it runs;
//  - from a calm state (idle, roaming, patrol, going home ...): state Circling and circlingData.state MoveContinuously
//    (the game's own "move to my circle first" keeps a target computed once; MoveContinuously computes it every step).
// The game writes the same values too (its attack rules set radius and height per phase): what it wrote is kept, and is
// put back when the order ends.
//
// Threads: everything runs on the tick thread.
#include <algorithm>
#include <array>
#include <cmath>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <map>
#include <string>

#include "internal.h"
#include "../owner_retire.h"

namespace kcr {

namespace {

constexpr uint32_t kSteeringHash = ecs_hash("SteeringAgent");

// The game's numbers the order compares and writes are read by name from the same reflection as the fields: a game update
// renumbers enums. These are the names of keen::enemy01::State it needs; from Idle on they are the calm states, which an
// order takes a creature out of.
enum StateName : uint32_t {
    kStateInvalid, kStateStart, kStateDead, kStateSpawning, kStateCombat, kStateCircling,
    kStateIdle, kStateInvestigate, kStateReturnHome, kStateFleeHome, kStateWaitAtHome, kStateReactToNoise, kStatePatrol, kStateTurnAfterPatrol, kStateWaitAfterPatrol,
    kStateRoaming, kStateFlee, kStateWaitAfterFlee, kStateGuard,
    kStateNames
};
constexpr const char* kStateName[kStateNames] = {
    "Invalid", "Start", "Dead", "Spawning", "Combat", "Circling",
    "Idle", "Investigate", "ReturnHome", "FleeHome", "WaitAtHome", "ReactToNoise", "Patrol", "TurnAfterPatrol",
    "WaitAfterPatrol", "Roaming", "Flee", "WaitAfterFlee", "Guard"};
constexpr uint64_t kFlyingFlag = uint64_t{1} << 39;  // kiln-game-value: kept: keen::actor::StateFlag::Flying
constexpr float kOwnRadiusTried = 70.0f;  // kiln-game-value: not a game value: the widest circle of the game's own dragon fight
constexpr float kOwnHeightTried = 75.0f;  // kiln-game-value: not a game value: the highest circle of the game's own dragon fight

// DynamicEnemy01BehaviorState and Enemy01BehaviorState fields, from the game's reflection (resolved on the first order)
struct Fields {
    int64_t state = -1, combat = -1, c_state = -1, c_center = -1, c_radius = -1, c_direction = -1, c_height = -1;
    int64_t tpl_outer = -1;  // optional (read only)
    std::array<uint8_t, kStateNames> st{};                       // keen::enemy01::State, by StateName
    uint8_t attack = 0, attack_execution = 0, continuously = 0;  // CombatState (the two an attack runs in), CirclingState
    uint32_t combat_feature = 0;                                 // the bit of EnemyFeature::Combat
};
Fields g_f;
bool g_tried = false;

// One value the order writes: what the game had (the latest it wrote) and what Kiln wrote last.
template <class T>
struct Held {
    bool on = false;
    T game{}, ours{};
};

struct Order {
    KilnOwner owner = 0;
    KilnEntity entity = 0;
    uintptr_t record = 0;  // the entity's template record: a reused entity id is another creature
    KilnCreatureCircleOrder want{};
    Held<std::array<int64_t, 3>> center;
    Held<float> radius, height;
    Held<uint8_t> direction;
    Held<uint32_t> feature_on, feature_off;  // the Combat bit alone
    std::array<int64_t, 3> place{};          // where the centre is now (the target's last known position)
    bool forced = false;                     // Kiln put it into Circling
    bool target_lost = false;
    uint32_t phase = KILN_CIRCLE_PHASE_WAITING;
    const char* detail = "it starts with the next step";
};

std::map<KilnEntity, Order> g_orders;  // tick; ordered: a stable order of writes
uintptr_t g_world = 0;
bool g_warned_far = false;

bool resolve() {
    if (g_tried) return g_f.state >= 0;
    TypeInfo t;
    std::string err;
    if (!type_info("keen::ecs::DynamicEnemy01BehaviorState", &t, &err)) return false;  // asked again: the game may not be up
    g_tried = true;
    Fields f;
    struct Want {
        const char* name;
        uint32_t size;
        int64_t* off;
    };
    const Want wants[] = {{"state", 1, &f.state},
                          {"combatData.state", 1, &f.combat},
                          {"circlingData.state", 1, &f.c_state},
                          {"circlingData.centerPosition", 24, &f.c_center},
                          {"circlingData.radius", 4, &f.c_radius},
                          {"circlingData.direction", 1, &f.c_direction},
                          {"circlingData.centerHeightOffset", 4, &f.c_height}};
    for (const Want& w : wants) {
        uint32_t off = 0, size = 0;
        if (!field_layout(t, w.name, &off, &size) || size != w.size) {
            KC_W("circle: DynamicEnemy01BehaviorState.%s is not as expected on this build: circle orders are off", w.name);
            return false;
        }
        *w.off = off;
    }
    // EnemySettings.enabledFeatures is the reflected field whose enum names the feature bits
    TypeInfo settings;
    if (!type_info("keen::ecs::EnemySettings", &settings, &err)) {
        KC_W("circle: this build has no keen::ecs::EnemySettings: circle orders are off");
        return false;
    }
    auto value = [](const TypeInfo& type, const char* path, const char* name, int64_t max, int64_t* out) {
        FieldRef ref;
        std::string why;
        if (resolve_path(type, path, &ref, &why) && ref.enum_type && enum_value(ref.enum_type, name, out) && *out >= 0 &&
            *out <= max)
            return true;
        KC_W("circle: %s.%s has no value %s on this build: circle orders are off", type.qname.c_str(), path, name);
        return false;
    };
    int64_t v = 0;
    for (uint32_t i = 0; i < kStateNames; ++i) {
        if (!value(t, "state", kStateName[i], 0xff, &v)) return false;
        f.st[i] = static_cast<uint8_t>(v);
    }
    if (!value(t, "combatData.state", "Attack", 0xff, &v)) return false;
    f.attack = static_cast<uint8_t>(v);
    if (!value(t, "combatData.state", "AttackExecution", 0xff, &v)) return false;
    f.attack_execution = static_cast<uint8_t>(v);
    if (!value(t, "circlingData.state", "MoveContinuously", 0xff, &v)) return false;
    f.continuously = static_cast<uint8_t>(v);
    if (!value(settings, "enabledFeatures", "Combat", 31, &v)) return false;
    f.combat_feature = uint32_t{1} << v;
    TypeInfo tpl;
    uint32_t off = 0, size = 0;
    if (type_info("keen::ecs::Enemy01BehaviorState", &tpl, &err) &&
        field_layout(tpl, "circlingSetup.useOuterCircleAsCombatPosition", &off, &size) && size == 1)
        f.tpl_outer = off;
    g_f = f;
    return true;
}

uint8_t* dyn_of(KilnEntity e, uint32_t* n) {
    auto* d = static_cast<uint8_t*>(component(e, H::Dyn, n));
    return d;
}

bool in_dyn(int64_t off, size_t size, uint32_t n) { return off >= 0 && static_cast<uint64_t>(off) + size <= n; }

template <class T>
bool rd(const uint8_t* d, uint32_t n, int64_t off, T* out) {
    return in_dyn(off, sizeof(T), n) && seh_read(d + off, out, sizeof(T));
}
template <class T>
bool wr(uint8_t* d, uint32_t n, int64_t off, const T& v) {
    return in_dyn(off, sizeof(T), n) && seh_write(d + off, &v, sizeof(T));
}

// Writes a held value: a value that differs from what Kiln wrote last is the game's own, and is the one to put back.
template <class T>
void hold(Held<T>& h, uint8_t* d, uint32_t n, int64_t off, const T& want) {
    T cur{};
    if (!rd(d, n, off, &cur)) return;
    if (!h.on || cur != h.ours) h.game = cur;
    h.on = true;
    h.ours = want;
    if (cur != want) wr(d, n, off, want);
}

template <class T>
void let_go(Held<T>& h, uint8_t* d, uint32_t n, int64_t off) {
    if (!h.on) return;
    T cur{};
    if (rd(d, n, off, &cur) && cur == h.ours) wr(d, n, off, h.game);  // else the game wrote since: its value stays
    h.on = false;
}

// The same for one bit of a feature mask (the other bits are the game's and other layers').
void hold_bit(Held<uint32_t>& h, uint8_t* d, uint32_t n, int64_t off, uint32_t bit, bool set) {
    uint32_t cur = 0;
    if (!rd(d, n, off, &cur)) return;
    const uint32_t have = cur & bit, want = set ? bit : 0;
    if (!h.on || have != h.ours) h.game = have;
    h.on = true;
    h.ours = want;
    if (have != want) wr(d, n, off, (cur & ~bit) | want);
}
void let_go_bit(Held<uint32_t>& h, uint8_t* d, uint32_t n, int64_t off, uint32_t bit) {
    if (!h.on) return;
    uint32_t cur = 0;
    if (rd(d, n, off, &cur) && (cur & bit) == h.ours) wr(d, n, off, (cur & ~bit) | h.game);
    h.on = false;
}

bool position_fixed(KilnEntity e, std::array<int64_t, 3>* out) {
    int64_t* p = nullptr;
    if (!e || !seh_transform(world(), e, &p) || !p) return false;
    return seh_read(p, out->data(), sizeof(int64_t) * 3);
}

bool actor_bits(KilnEntity e, uint64_t* out) {
    uint32_t n = 0;
    auto* a = static_cast<uint8_t*>(component(e, H::Actor, &n));
    return a && L.actor_state >= 0 && static_cast<uint64_t>(L.actor_state) + 8 <= n && seh_read(a + L.actor_state, out, 8);
}
bool is_dead(uint64_t bits) { return L.dead_bit >= 0 && ((bits >> L.dead_bit) & 1) != 0; }

uintptr_t record_of(KilnEntity e) {
    uintptr_t r = 0;
    return seh_record_template(world(), e, &r) ? r : 0;
}
bool alive(const Order& o) { return entity_exists(o.entity) && record_of(o.entity) == o.record; }

// The creature's own values are put back (tick). The state: a creature in Circling goes to Idle, from where its own AI
// decides again (Idle's update raises the game's own "ready for circling" where the creature would circle by itself).
void restore(Order& o) {
    if (!alive(o)) return;
    uint32_t n = 0;
    uint8_t* d = dyn_of(o.entity, &n);
    if (!d) return;
    let_go(o.center, d, n, g_f.c_center);
    let_go(o.radius, d, n, g_f.c_radius);
    let_go(o.height, d, n, g_f.c_height);
    let_go(o.direction, d, n, g_f.c_direction);
    let_go_bit(o.feature_on, d, n, L.dyn_enabled, g_f.combat_feature);
    let_go_bit(o.feature_off, d, n, L.dyn_disabled, g_f.combat_feature);
    uint8_t st = 0;
    if (o.forced && rd(d, n, g_f.state, &st) && st == g_f.st[kStateCircling]) wr(d, n, g_f.state, g_f.st[kStateIdle]);
    o.forced = false;
}

bool calm(uint8_t st) {
    for (uint32_t i = kStateIdle; i < kStateNames; ++i)
        if (st == g_f.st[i]) return true;
    return false;
}

// Why the creature cannot take an order now; null when it can.
const char* refusal(KilnEntity e) {
    uint32_t n = 0;
    uint8_t* d = dyn_of(e, &n);
    void* tpl = nullptr;
    if (!d || !seh_template_component(world(), H::Tpl, e, &tpl) || !tpl)
        return "it has no enemy AI, so nothing in the game flies it round a circle (a pet, an animal, a villager without a "
               "combat body, a player or an object): fly it with CreatureControl";
    if (!resolve()) return "this game build's circling values cannot be read";
    uint64_t bits = 0;
    uint8_t st = 0;
    if ((actor_bits(e, &bits) && is_dead(bits)) || (rd(d, n, g_f.state, &st) && st == g_f.st[kStateDead])) return "it is dead";
    const int64_t on = rules_ai_switch_offset();
    uint8_t enabled = 1;
    if (on >= 0 && rd(d, n, on, &enabled) && enabled == 0)
        return "its AI is off (CreatureRef.AiEnabled, a training dummy, or a villager's brain without an order), so it does "
               "not move by itself";
    if (!component(e, kSteeringHash))
        return "something else drives its body (it has no SteeringAgent: a CreatureControl lease, or another loader)";
    return nullptr;
}

void step(Order& o) {
    uint32_t n = 0;
    uint8_t* d = dyn_of(o.entity, &n);
    auto wait = [&](const char* why) {
        o.phase = KILN_CIRCLE_PHASE_WAITING;
        o.detail = why;
    };
    if (!d) return wait("its AI is not loaded");
    uint8_t st = 0;
    if (!rd(d, n, g_f.state, &st)) return wait("its AI cannot be read");
    uint64_t bits = 0;
    const bool have_bits = actor_bits(o.entity, &bits);
    if (st == g_f.st[kStateDead] || (have_bits && is_dead(bits))) return wait("it is dead");
    if (st == g_f.st[kStateInvalid] || st == g_f.st[kStateStart] || st == g_f.st[kStateSpawning]) return wait("it is still appearing");
    // the centre: the place, or where the target is now (where it was last, once it is gone)
    if (o.want.around) {
        std::array<int64_t, 3> p{};
        o.target_lost = !position_fixed(o.want.around, &p);
        if (!o.target_lost) o.place = p;
    }
    hold(o.center, d, n, g_f.c_center, o.place);
    if (o.want.flags & KILN_CIRCLE_RADIUS) hold(o.radius, d, n, g_f.c_radius, o.want.radius);
    if (o.want.flags & KILN_CIRCLE_HEIGHT) hold(o.height, d, n, g_f.c_height, o.want.height);
    if (o.want.flags & KILN_CIRCLE_DIRECTION) hold(o.direction, d, n, g_f.c_direction, static_cast<uint8_t>(o.want.direction));
    const bool hold_fire = (o.want.flags & KILN_CIRCLE_HOLD_FIRE) != 0;
    if (hold_fire) {
        hold_bit(o.feature_on, d, n, L.dyn_enabled, g_f.combat_feature, false);
        hold_bit(o.feature_off, d, n, L.dyn_disabled, g_f.combat_feature, true);
    }
    const int64_t on = rules_ai_switch_offset();
    uint8_t enabled = 1;
    if (on >= 0 && rd(d, n, on, &enabled) && enabled == 0) return wait("its AI is off");
    if (!component(o.entity, kSteeringHash)) return wait("something else drives its body (no SteeringAgent)");
    bool take = calm(st);
    if (st == g_f.st[kStateCombat]) {
        if (!hold_fire) {
            o.phase = KILN_CIRCLE_PHASE_FIGHTING;
            o.detail = o.target_lost ? "it fights; the one it circles is gone" : "it fights";
            return;
        }
        uint8_t combat = 0;
        if (rd(d, n, g_f.combat, &combat) && (combat == g_f.attack || combat == g_f.attack_execution))
            return wait("it finishes the attack it is in, then leaves its fight");
        take = true;
    }
    if (st != g_f.st[kStateCircling] && !take) return wait("it is busy (stunned, asleep, hit, landing or the like)");
    uint8_t cs = 0;
    if (rd(d, n, g_f.c_state, &cs) && cs != g_f.continuously) wr(d, n, g_f.c_state, g_f.continuously);
    if (st != g_f.st[kStateCircling]) {
        wr(d, n, g_f.state, g_f.st[kStateCircling]);
        o.forced = true;
    }
    // the game's circling step does nothing for a flyer that is on the ground (its own AI takes off where it does)
    void* flying = nullptr;
    if (seh_template_component(world(), ecs_hash("Flying"), o.entity, &flying) && flying && have_bits && !(bits & kFlyingFlag))
        return wait("it is on the ground: it circles once it flies");
    o.phase = KILN_CIRCLE_PHASE_CIRCLING;
    o.detail = o.target_lost ? "the one it circles is gone: it circles where they were last" : "";
}

void forget_all() { g_orders.clear(); }

}  // namespace

void circling_pre() {
    const uintptr_t w = world();
    if (w != g_world) {  // another server world (or none): entity ids do not carry over
        forget_all();
        g_world = w;
        g_warned_far = false;
    }
    if (!w) return;
    for (auto it = g_orders.begin(); it != g_orders.end();) {
        if (!alive(it->second)) {
            it = g_orders.erase(it);
            continue;
        }
        step(it->second);
        ++it;
    }
}

void circling_release_owner(KilnOwner owner) {
    for (auto it = g_orders.begin(); it != g_orders.end();) {
        if (it->second.owner != owner) {
            ++it;
            continue;
        }
        restore(it->second);
        it = g_orders.erase(it);
    }
}

KilnResult KILN_CALL circle_set_api(KilnOwner owner, KilnEntity e, const KilnCreatureCircleOrder* order, KilnStr* out_reason) {
    auto refuse = [&](KilnResult rc, const char* why) {
        if (out_reason) *out_reason = kstr(why);
        return rc;
    };
    if (out_reason) *out_reason = KilnStr{nullptr, 0};
    if (!on_tick()) return refuse(KILN_ERR_WRONG_THREAD, "call it on the tick thread");
    if (!world()) return refuse(KILN_ERR_UNAVAILABLE, "no server world runs here");
    if (!owner || !e || !order || order->size < sizeof(KilnCreatureCircleOrder))
        return refuse(KILN_ERR_INVALID_ARGUMENT, "no owner, creature or order");
    if (kiln::retire::gone(owner)) return refuse(KILN_ERR_REVOKED, "the mod is unloading");
    KilnCreatureCircleOrder want = *order;
    constexpr uint32_t kKnown = KILN_CIRCLE_RADIUS | KILN_CIRCLE_HEIGHT | KILN_CIRCLE_DIRECTION | KILN_CIRCLE_HOLD_FIRE;
    if (want.flags & ~kKnown) return refuse(KILN_ERR_INVALID_ARGUMENT, "an unknown flag");
    if (!want.around) {
        for (double v : {want.center.x, want.center.y, want.center.z})
            if (!std::isfinite(v) || std::abs(v) > 2.0e9) return refuse(KILN_ERR_INVALID_ARGUMENT, "the centre is not a place");
    } else if (want.around == e) {
        return refuse(KILN_ERR_INVALID_ARGUMENT, "a creature cannot circle itself");
    }
    if ((want.flags & KILN_CIRCLE_RADIUS) && !(std::isfinite(want.radius) && want.radius >= 0))
        return refuse(KILN_ERR_INVALID_ARGUMENT, "the radius must be 0 or more");
    if ((want.flags & KILN_CIRCLE_HEIGHT) && !std::isfinite(want.height))
        return refuse(KILN_ERR_INVALID_ARGUMENT, "the height must be a number");
    if ((want.flags & KILN_CIRCLE_DIRECTION) && want.direction > 1)
        return refuse(KILN_ERR_INVALID_ARGUMENT, "the direction is 0 (left) or 1 (right)");
    if (!entity_exists(e)) return refuse(KILN_ERR_NOT_FOUND, "there is no such creature");
    if (const char* why = refusal(e)) return refuse(KILN_ERR_UNAVAILABLE, why);
    std::array<int64_t, 3> place{};
    if (want.around) {
        if (!position_fixed(want.around, &place)) return refuse(KILN_ERR_NOT_FOUND, "the one to circle is not in the world");
    } else {
        place = {m_to_fixed(want.center.x), m_to_fixed(want.center.y), m_to_fixed(want.center.z)};
    }
    if (!g_warned_far && (((want.flags & KILN_CIRCLE_RADIUS) && want.radius > kOwnRadiusTried) ||
                          ((want.flags & KILN_CIRCLE_HEIGHT) && std::abs(want.height) > kOwnHeightTried))) {
        g_warned_far = true;
        KC_W("circle: radius %.0f m, height %.0f m is beyond the game's own circles (up to %.0f m wide, %.0f m high); not tried",
             (want.flags & KILN_CIRCLE_RADIUS) ? want.radius : 0.0f, (want.flags & KILN_CIRCLE_HEIGHT) ? want.height : 0.0f,
             kOwnRadiusTried, kOwnHeightTried);
    }
    g_world = world();
    Order& o = g_orders[e];
    if (o.entity && (!alive(o) || o.owner != owner)) {
        // the newest order wins: the creature's own values come back first, so that the new one saves them
        restore(o);
        o = Order{};
    } else if (o.entity) {
        // the same owner, a new order: what it no longer gives goes back to the game's value
        uint32_t n = 0;
        if (uint8_t* d = dyn_of(e, &n)) {
            if (!(want.flags & KILN_CIRCLE_RADIUS)) let_go(o.radius, d, n, g_f.c_radius);
            if (!(want.flags & KILN_CIRCLE_HEIGHT)) let_go(o.height, d, n, g_f.c_height);
            if (!(want.flags & KILN_CIRCLE_DIRECTION)) let_go(o.direction, d, n, g_f.c_direction);
            if (!(want.flags & KILN_CIRCLE_HOLD_FIRE)) {
                let_go_bit(o.feature_on, d, n, L.dyn_enabled, g_f.combat_feature);
                let_go_bit(o.feature_off, d, n, L.dyn_disabled, g_f.combat_feature);
            }
        }
    }
    o.owner = owner;
    o.entity = e;
    o.record = record_of(e);
    o.want = want;
    o.place = place;
    o.target_lost = false;
    step(o);  // no slice runs between two Pres: the values are there before the next AI update
    return KILN_OK;
}

KilnResult KILN_CALL circle_stop_api(KilnOwner owner, KilnEntity e) {
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!world()) return KILN_ERR_UNAVAILABLE;
    if (!owner || !e) return KILN_ERR_INVALID_ARGUMENT;
    auto it = g_orders.find(e);
    if (it == g_orders.end() || it->second.owner != owner) return KILN_ERR_NOT_FOUND;
    restore(it->second);
    g_orders.erase(it);
    return KILN_OK;
}

KilnResult KILN_CALL circle_get_api(KilnEntity e, KilnCreatureCircleState* out) {
    if (!out || out->size < sizeof(KilnCreatureCircleState)) return KILN_ERR_INVALID_ARGUMENT;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!world()) return KILN_ERR_UNAVAILABLE;
    if (!entity_exists(e)) return KILN_ERR_NOT_FOUND;
    uint32_t n = 0;
    uint8_t* d = dyn_of(e, &n);
    if (!d || !resolve()) return KILN_ERR_UNAVAILABLE;
    KilnCreatureCircleState s{};
    s.size = out->size;
    std::array<int64_t, 3> c{};
    uint8_t st = 0, dir = 0;
    if (!rd(d, n, g_f.c_center, &c) || !rd(d, n, g_f.state, &st) || !rd(d, n, g_f.c_radius, &s.radius) ||
        !rd(d, n, g_f.c_height, &s.height) || !rd(d, n, g_f.c_direction, &dir))
        return KILN_ERR_UNAVAILABLE;
    s.center = KilnVec3{fixed_to_m(c[0]), fixed_to_m(c[1]), fixed_to_m(c[2])};
    s.direction = dir;
    s.ai_state = st;
    if (st == g_f.st[kStateCircling]) s.flags |= KILN_CIRCLE_I_CIRCLING;
    uint64_t bits = 0;
    if (actor_bits(e, &bits) && (bits & kFlyingFlag)) s.flags |= KILN_CIRCLE_I_FLYING;
    void* tpl = nullptr;
    uint8_t outer = 0;
    if (g_f.tpl_outer >= 0 && seh_template_component(world(), H::Tpl, e, &tpl) && tpl &&
        seh_read(static_cast<uint8_t*>(tpl) + g_f.tpl_outer, &outer, 1) && outer)
        s.flags |= KILN_CIRCLE_I_FIGHT_USES_CIRCLE;
    if (auto it = g_orders.find(e); it != g_orders.end() && alive(it->second)) {
        const Order& o = it->second;
        s.flags |= KILN_CIRCLE_I_ORDERED;
        if (o.want.flags & KILN_CIRCLE_HOLD_FIRE) s.flags |= KILN_CIRCLE_I_HOLD_FIRE;
        if (o.target_lost) s.flags |= KILN_CIRCLE_I_TARGET_LOST;
        s.owner = o.owner;
        s.around = o.want.around;
        s.phase = o.phase;
        std::snprintf(s.detail, sizeof s.detail, "%s", o.detail);
    }
    std::memcpy(out, &s, sizeof s);
    return KILN_OK;
}

}  // namespace kcr

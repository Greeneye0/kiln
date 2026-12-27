// SPDX-License-Identifier: MIT
// Host test of the creatureState binder (../creature_state.h) under the real Gate core (core/src/services/gate_core.cpp),
// over a fake game (entities with health, attribute pairs, god mode holders, kiln.creatures' layers, kiln.npcai rows).
// DESIGN 10.4's instance-lane list: write, read, hold, the game's change journaled, release, revert, stale
// key; plus the old APIs' notes (journaled under the caller, reverted on its removal), invulnerability's inline hold over the
// old holders, kiln.creatures' Gate layer above the old owner layers, the game's clamps, refusals and the key forms.
// Run by test-creature-state.sh (ASan/UBSan). CSTATE_RED=1 runs it without registering the binder (the red run).
#include <algorithm>
#include <chrono>
#include <cstdlib>
#include <map>
#include <set>

#include "../../../core/tests/gate_test_support.h"
#include "../../../core/src/entity_stamp.h"
#include "../../../core/src/services/gate_actions_store.h"
#include "../creature_state.h"

using namespace gt;
using kc::cstate::Binder;
using kc::cstate::Journal;
using kc::cstate::Ops;
using kiln::gate::Gate;

namespace {

struct Game {
    struct Ent {
        uint32_t gen = 1;
        uint64_t stamp = 0;  // the Kiln identity stamp it carries (Kiln.Api's EntityRef.Serial; 0: none)
        bool has_health = true;
        int32_t health = 100, max = 500;
        std::map<uint32_t, int32_t> attr{{KILN_ATTR_STAMINA, 50}};
        int32_t attr_max = 200;
        std::set<int> holders;                  // Combat.SetInvulnerable's old holders
        int gate = -1;                          // the Gate's god-mode state
        std::map<uint32_t, double> below;       // kiln.creatures: the value beneath the Gate's layer (old layers, original)
        std::map<uint32_t, double> gate_layer;  // kiln.creatures: the Gate's layer
        std::map<uint32_t, uint32_t> rel;       // kiln.npcai: the Gate's row
    };
    std::map<uint32_t, Ent> ents;
    // Combat.SetInvulnerable's own Gate pins (gate_binder.cpp god_hold): (holder, entity)
    std::set<std::pair<KilnOwner, uint32_t>> old_pins;
    int set_health_calls = 0, cr_sets = 0, cr_clears = 0, stamp_calls = 0;
    struct Hit {
        KilnOwner owner;
        KilnDamageRequest q;
        KilnHitStatus st;
    };
    std::map<uint64_t, Hit> hits;
    uint64_t next_hit = 1;
    // the game's next hit conclusion: every queued hit applies (an invulnerable target drops it)
    void conclude() {
        for (auto& [id, h] : hits) {
            if (h.st.state != KILN_HIT_QUEUED) continue;
            Ent* x = find(h.q.target);
            if (!x || x->gate == 1 || (x->gate == -1 && !x->holders.empty())) {
                h.st.state = KILN_HIT_DROPPED;
                continue;
            }
            h.st.health_before = x->health;
            const int32_t amount = (h.q.flags & KILN_DAMAGE_KILL) ? x->health : h.q.amount;
            x->health = std::max(0, x->health - amount);
            h.st.health_after = x->health;
            h.st.killing_blow = h.st.health_before > 0 && x->health <= 0;
            h.st.state = KILN_HIT_APPLIED;
        }
    }

    Ent* find(uint32_t e) {
        auto it = ents.find(e);
        return it == ents.end() ? nullptr : &it->second;
    }
    static Game* g(void* u) { return static_cast<Game*>(u); }
    static uint32_t ck(uint32_t f, uint32_t i) { return f << 8 | i; }
    static double orig(uint32_t f) { return f == KILN_CF_LEVEL ? 5 : f == KILN_CF_FACTION ? 5 : f == KILN_CF_LOOT_DISABLED ? 0 : 1.0; }

    Ops ops() {
        Ops o;
        o.user = this;
        o.generation = [](void* u, uint32_t e, uint32_t* gen) {
            Ent* x = g(u)->find(e);
            if (!x) return false;
            *gen = x->gen;
            return true;
        };
        o.stamp = [](void* u, uint32_t e, uint32_t place, uint64_t* out) {
            ++g(u)->stamp_calls;
            Ent* x = g(u)->find(e);
            if (!x || !x->stamp || kiln::entitystamp::place_of(x->stamp) != place) return false;
            *out = x->stamp;
            return true;
        };
        o.health = [](void* u, uint32_t e, KilnHealth* out) -> KilnResult {
            Ent* x = g(u)->find(e);
            if (!x || !x->has_health) return KILN_ERR_NOT_FOUND;
            out->current = x->health, out->max = x->max, out->dead = x->health < 1, out->has_actor = 1;
            out->invulnerable = x->gate == 1 || (x->gate == -1 && !x->holders.empty());
            return KILN_OK;
        };
        o.set_health = [](void* u, uint32_t e, int32_t v) -> KilnResult {
            Ent* x = g(u)->find(e);
            if (!x || !x->has_health) return KILN_ERR_NOT_FOUND;
            ++g(u)->set_health_calls;
            x->health = std::clamp(v, 0, x->max);  // the game's own clamp to 0..max
            return KILN_OK;
        };
        o.attr_get = [](void* u, uint32_t e, uint32_t kind, int32_t* out) -> KilnResult {
            Ent* x = g(u)->find(e);
            if (!x || !x->attr.count(kind)) return KILN_ERR_NOT_FOUND;
            *out = x->attr[kind];
            return KILN_OK;
        };
        o.attr_set = [](void* u, uint32_t e, uint32_t kind, int32_t v) -> KilnResult {
            Ent* x = g(u)->find(e);
            if (!x || !x->attr.count(kind)) return KILN_ERR_NOT_FOUND;
            x->attr[kind] = std::clamp(v, 0, x->attr_max);  // the pair's bounds
            return KILN_OK;
        };
        o.god_has = [](void* u, uint32_t e) {
            Ent* x = g(u)->find(e);
            return x && (x->gate == 1 || (x->gate == -1 && !x->holders.empty()));
        };
        o.god_holders = [](void* u, uint32_t e) {
            Ent* x = g(u)->find(e);
            return x && !x->holders.empty();
        };
        o.god_gate = [](void* u, uint32_t e, int s) {
            if (Ent* x = g(u)->find(e)) x->gate = s;
        };
        o.old_pin = [](void* u, KilnOwner owner, uint32_t e) { return g(u)->old_pins.count({owner, e}) != 0; };
        o.cr_get = [](void* u, uint32_t e, uint32_t f, uint32_t i, double* out) -> KilnResult {
            Ent* x = g(u)->find(e);
            if (!x) return KILN_ERR_NOT_FOUND;
            const uint32_t k = ck(f, i);
            *out = x->gate_layer.count(k) ? x->gate_layer[k] : x->below.count(k) ? x->below[k] : orig(f);
            return KILN_OK;
        };
        o.cr_below = [](void* u, uint32_t e, uint32_t f, uint32_t i, double* out) -> KilnResult {
            Ent* x = g(u)->find(e);
            if (!x) return KILN_ERR_NOT_FOUND;
            const uint32_t k = ck(f, i);
            *out = x->below.count(k) ? x->below[k] : orig(f);
            return KILN_OK;
        };
        o.cr_gate_set = [](void* u, uint32_t e, uint32_t f, uint32_t i, double v) -> KilnResult {
            Ent* x = g(u)->find(e);
            if (!x) return KILN_ERR_NOT_FOUND;
            ++g(u)->cr_sets;
            x->gate_layer[ck(f, i)] = f == KILN_CF_SCALE || f == KILN_CF_XP ? static_cast<float>(v) : v;  // f32 in the game
            return KILN_OK;
        };
        o.cr_gate_clear = [](void* u, uint32_t e, uint32_t f, uint32_t i) -> KilnResult {
            Ent* x = g(u)->find(e);
            if (!x) return KILN_ERR_NOT_FOUND;
            ++g(u)->cr_clears;
            x->gate_layer.erase(ck(f, i));
            return KILN_OK;
        };
        o.rel_get = [](void* u, uint32_t e, uint32_t faction, uint32_t* out) -> KilnResult {
            Ent* x = g(u)->find(e);
            if (!x) return KILN_ERR_NOT_FOUND;
            *out = x->rel.count(faction) ? x->rel[faction] : 0;
            return KILN_OK;
        };
        o.rel_set = [](void* u, uint32_t e, uint32_t faction, uint32_t r) -> KilnResult {
            Ent* x = g(u)->find(e);
            if (!x) return KILN_ERR_NOT_FOUND;
            if (r == 0) x->rel.erase(faction);
            else x->rel[faction] = r;
            return KILN_OK;
        };
        o.damage = [](void* u, KilnOwner owner, const KilnDamageRequest* q, uint64_t* id) -> KilnResult {
            if (!g(u)->find(q->target)) return KILN_ERR_NOT_FOUND;
            KilnHitStatus st{};
            st.size = sizeof st, st.state = KILN_HIT_QUEUED, st.health_before = st.health_after = -1;
            *id = g(u)->next_hit++;
            g(u)->hits[*id] = Hit{owner, *q, st};
            return KILN_OK;
        };
        o.hit_status = [](void* u, uint64_t id, KilnHitStatus* out) -> KilnResult {
            auto it = g(u)->hits.find(id);
            if (it == g(u)->hits.end()) return KILN_ERR_NOT_FOUND;
            *out = it->second.st;
            return KILN_OK;
        };
        o.heal = [](void* u, uint32_t e, int32_t amount, int32_t* healed) -> KilnResult {
            Ent* x = g(u)->find(e);
            if (!x || !x->has_health) return KILN_ERR_NOT_FOUND;
            const int32_t was = x->health;
            x->health = std::min(x->max, x->health + amount);
            *healed = x->health - was;
            return KILN_OK;
        };
        return o;
    }
};

Gate* g_gate = nullptr;
kiln::gate::ActionStore* g_store = nullptr;
const KilnGateActionsInternalApi kActionsInternal = {
    {sizeof(KilnGateActionsInternalApi), KILN_GATE_ACTIONS_INTERNAL_VERSION},
    sizeof(KilnGateActionDesc),
    sizeof(KilnGateActionRecord),
    [](KilnOwner s, const KilnGateKindDesc* k, uint32_t f, const KilnGateActionDesc* a, uint32_t n) -> KilnResult {
        return g_store->register_actions(s, k, f, a, n);
    },
    [](const KilnGateActionRecord* r) -> KilnResult { return g_store->record(r); },
};
// kiln.internal.gate as the binder's pump uses it (complete only)
KilnGateInternalApi internal_table() {
    KilnGateInternalApi t{};
    t.header = {sizeof(KilnGateInternalApi), KILN_GATE_INTERNAL_VERSION};
    t.complete = [](uint64_t ticket, const KilnGateResult* r) { return g_gate->complete(ticket, r); };
    return t;
}

struct Fixture {
    Core core;
    std::unique_ptr<Gate> g;
    Game game;
    std::unique_ptr<Binder> b;
    Journal j;
    KilnOwner svc = 0;
    uint32_t kind = 0, first = 0;
    uint64_t step = 0;
    bool registered = false;
    std::unique_ptr<kiln::gate::ActionStore> store;
    KilnGateInternalApi internal = internal_table();
    Fixture() {
        core.world_thread[0] = core.world_thread[1] = core.world_thread[2] = std::this_thread::get_id();
        g = std::make_unique<Gate>(core.env());
        core.gate = g.get();
        g_gate = g.get();
        kiln::gate::ActionsEnv env;
        env.user = this;
        env.owner_label = [](void* u, KilnOwner o) {
            auto* f = static_cast<Fixture*>(u);
            std::lock_guard l(f->core.mu);
            auto it = f->core.ids.find(o);
            return it == f->core.ids.end() ? std::string() : it->second.substr(it->second.find(':') + 1);
        };
        env.field_by_name = [](void* u, std::string_view r, std::string_view n) { return static_cast<Fixture*>(u)->g->field_by_name(r, n); };
        env.now_us = [](void*) { return uint64_t{1000}; };
        env.log = [](void*, int, const char*) {};
        store = std::make_unique<kiln::gate::ActionStore>(env);
        g_store = store.get();
        svc = core.make("service:kiln-combat");
        for (uint32_t e = 1; e <= 8; ++e) game.ents[e];
        game.ents[1000];  // a player entity (ids 1..1023 are players; the binder makes no difference)
        b = std::make_unique<Binder>(game.ops());
        if (!std::getenv("CSTATE_RED")) {
            registered = g->register_kind(svc, &b->desc(), &kind, &first) == KILN_OK;
            if (registered) b->actions().attach(&kActionsInternal, svc, b->desc(), first);
        }
        j.binder = b.get();
        j.first = registered ? first : 0;
        j.user = g.get();
        j.note_fn = [](void* u, KilnOwner o, uint32_t f, const KilnGateKey* k, const KilnContentValue* be, const KilnContentValue* af,
                       uint32_t kd, KilnStr src) { return static_cast<Gate*>(u)->note(o, f, k, be, af, kd, src); };
    }
    void turn() {
        g->turn(KILN_WORLD_SERVER, ++step);
        b->pump(&internal, step);  // kiln.combat's Pre: pending hits answered
    }
    std::string records() {
        size_t len = 0;
        store->records_json(nullptr, 0, &len);
        std::string t(len + 1, '\0');
        store->records_json(t.data(), t.size(), &len);
        t.resize(len);
        return t;
    }
    uint64_t act(KilnOwner o, const char* action, uint32_t e, const std::string& args) {
        KilnGateWrite w = wr(field(action), key(e, game.ents[e].gen), KilnContentValue{}, KILN_GATE_OP_SET, KILN_GATE_ACTION);
        w.json = ks(args);
        uint64_t t = 0;
        return g->write(o, &w, &t) == KILN_OK ? t : 0;
    }
    KilnOwner mod(const std::string& id) { return core.make("mod:" + id); }
    uint32_t field(const char* name) { return first + b->index_of(name); }
    static KilnGateKey key(uint32_t e, uint32_t gen = 1) { return KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, e, gen}; }
    uint64_t put(KilnOwner o, const char* f, uint32_t e, KilnContentValue v, uint32_t op = KILN_GATE_OP_SET, uint32_t removal = 0) {
        KilnGateWrite w = wr(field(f), key(e, game.ents[e].gen), v, op);
        w.removal = removal;
        uint64_t t = 0;
        return g->write(o, &w, &t) == KILN_OK ? t : 0;
    }
    KilnHandle hold(KilnOwner o, const char* f, uint32_t e, uint32_t kind_, KilnContentValue lo, KilnContentValue hi = KilnContentValue{}) {
        KilnGateHold h = hd(field(f), key(e, game.ents[e].gen), kind_, lo, hi);
        KilnHandle out = 0;
        return g->hold(o, &h, &out, nullptr) == KILN_OK ? out : 0;
    }
    KilnContentValue read(const char* f, uint32_t e) {
        KilnContentValue v{};
        const KilnGateKey k = key(e, game.ents[e].gen);
        g->read(svc, field(f), &k, &v);
        return v;
    }
};

void test_register_and_resolve() {
    Fixture f;
    check(f.registered, "kiln.combat's creatureState kind registers with the Gate");
    KilnGateField fd{};
    fd.size = sizeof fd;
    KilnGateKey k{};
    check(f.g->resolve(ks("creatureState[e:3.1].attributes.stamina"), &fd, &k) == KILN_OK && k.a == 3 && k.b == 1 &&
              fd.type == KILN_REGISTRY_TYPE_INT && (fd.holds & (1u << KILN_GATE_RANGE)),
          "creatureState[e:3.1].attributes.stamina resolves: entity 3, generation 1, an int with range holds");
    f.game.ents[4].gen = 7;
    check(f.g->resolve(ks("creatureState[e:4].health"), &fd, &k) == KILN_OK && k.a == 4 && k.b == 0,
          "a key without a generation is the entity with this id now (e:4: b 0, as Kiln.Gate's GateKey.Of(EntityId))");
    const uint64_t t0 = f.put(f.mod("z"), "health", 4, vi(150));
    KilnGateWrite w0 = wr(f.field("health"), Fixture::key(4, 0), vi(160));
    uint64_t t1 = 0;
    f.g->write(f.mod("z2"), &w0, &t1);
    f.turn();
    check(res(*f.g, t0).outcome == KILN_GATE_APPLIED && res(*f.g, t1).outcome == KILN_GATE_APPLIED && f.game.ents[4].health == 160,
          "a write with the generation (e:4.7) and one without (e:4) both apply");
    check(f.g->resolve(ks("creatureState[e:99].health"), &fd, &k) != KILN_OK || k.a == 0, "a key of no entity does not resolve");
    check(f.g->resolve(ks("creatureState.invulnerable"), &fd, &k) == KILN_OK && fd.cadence == KILN_GATE_CADENCE_INLINE,
          "invulnerable is held inline");
    check(f.g->resolve(ks("creatureState.health"), &fd, &k) == KILN_OK && (fd.flags & KILN_GATE_F_HOLD_STEP_LIMIT),
          "health carries holdLimit step (a min hold does not prevent death)");
}

void test_once_read_back() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    const uint64_t t = f.put(m, "health", 1, vi(250));
    const uint64_t ts = f.put(m, "attributes.stamina", 1, vi(120));
    f.turn();
    check(f.game.ents[1].health == 250 && res(*f.g, t).outcome == KILN_GATE_APPLIED && res(*f.g, t).after.i == 250,
          "a ONCE write of health applies at the turn (100 -> 250, APPLIED)");
    check(f.game.ents[1].attr[KILN_ATTR_STAMINA] == 120 && res(*f.g, ts).outcome == KILN_GATE_APPLIED, "a ONCE write of stamina applies");
    check(f.read("health", 1).i == 250 && f.read("attributes.stamina", 1).i == 120 && f.read("healthMax", 1).i == 500,
          "read back on the world thread: health 250, stamina 120, healthMax 500");
    // the game carries on from a ONCE write: a hit then is not undone
    f.game.ents[1].health = 180;
    f.turn();
    check(f.game.ents[1].health == 180, "the game carries on from a ONCE (a later hit stays)");
    // relative ops on the value at the turn
    f.put(m, "health", 1, vi(20), KILN_GATE_OP_ADD);
    f.turn();
    check(f.game.ents[1].health == 200, "an ADD computes on the value at the turn (180 + 20)");
}

void test_hold_min_health_game_journaled() {
    Fixture f;
    const KilnOwner m = f.mod("guard");
    const KilnHandle h = f.hold(m, "health", 2, KILN_GATE_MIN, vi(80));
    f.turn();
    check(h != 0 && f.game.ents[2].health == 100, "a min hold of 80 leaves 100 alone");
    for (int hit = 0; hit < 3; ++hit) {
        f.game.ents[2].health -= 40;  // a creature's hit in the step
        f.turn();
    }
    check(f.game.ents[2].health == 80, "after three hits the hold put health back to 80 at each turn");
    const std::string jr = journal(*f.g, "creatureState[e:2.1].health");
    check(has(jr, "\"game\"") && has(jr, "guard"), "the journal names the holder and the game's own changes (coalesced, not per hit)");
    const std::string rep = report(*f.g);
    check(has(rep, "\"creatureState\"") && has(rep, "\"health\""), "the report lists creatureState.health with its writer");
    // release: the game's next change stays
    f.g->release(m, h, KILN_GATE_REMOVAL_KEEP);
    f.turn();
    f.game.ents[2].health = 30;
    f.turn();
    check(f.game.ents[2].health == 30, "released: the game's change stays");
}

// Q3: a min hold is re-applied after the tick; it never undoes a death (only invulnerability prevents one)
void test_min_hold_never_prevents_death() {
    Fixture f;
    const KilnOwner m = f.mod("guard");
    const KilnHandle h = f.hold(m, "health", 4, KILN_GATE_MIN, vi(80));
    f.turn();
    f.game.ents[4].health = 0;  // a lethal hit in the step: the game's death check ran before the Gate's turn
    f.turn();
    f.turn();
    check(h != 0 && f.game.ents[4].health == 0, "a lethal hit under a min hold of 80: the entity stays dead (health " +
          std::to_string(f.game.ents[4].health) + ")");
    check(has(journal(*f.g, "creatureState[e:4.1].health"), "\"game\""), "the death is the game's change in the journal");
    f.game.ents[4].health = 100;  // a respawn: alive again, the hold is still armed
    f.turn();
    f.game.ents[4].health = 50;
    f.turn();
    check(f.game.ents[4].health == 80, "alive again, the hold restores 80 after a hit");
}

// Q3 through the turn's composition too: a min hold armed on a dead entity, or one of two holds released while it is dead,
// writes the holds' value as a hold (never a revive); the holds hold again once it lives
void test_min_hold_composed_never_revives() {
    Fixture f;
    const KilnOwner a = f.mod("a"), b = f.mod("b");
    f.game.ents[5].health = 0;  // dead before any hold
    const KilnHandle h = f.hold(a, "health", 5, KILN_GATE_MIN, vi(80));
    f.turn();
    f.turn();
    check(h != 0 && f.game.ents[5].health == 0, "a min hold of 80 armed on a dead entity does not revive it (health " +
          std::to_string(f.game.ents[5].health) + ")");
    const KilnHandle h1 = f.hold(a, "health", 6, KILN_GATE_MIN, vi(80));
    const KilnHandle h2 = f.hold(b, "health", 6, KILN_GATE_MIN, vi(60));
    f.turn();
    f.game.ents[6].health = 0;  // a lethal hit under both holds
    f.turn();
    f.g->release(a, h1, KILN_GATE_REMOVAL_REVERT);
    f.turn();
    f.turn();
    check(h1 && h2 && f.game.ents[6].health == 0, "one of two min holds released on a dead entity: it stays dead (health " +
          std::to_string(f.game.ents[6].health) + ")");
    f.game.ents[5].health = 100;  // a respawn
    f.turn();
    f.game.ents[5].health = 10;
    f.turn();
    check(f.game.ents[5].health == 80, "alive again, the hold armed while it was dead restores 80 after a hit");
}

// Combat.SetInvulnerable keeps its immediacy: its holder's own Gate pin (gate_binder.cpp god_hold) is a report of the old
// holder, which decides: SetInvulnerable(false) (or the holder's release) ends god mode at once, not at the next Gate turn
void test_old_invulnerable_immediate() {
    Fixture f;
    const KilnOwner old = f.mod("oldgod"), gen1 = f.mod("newgod");
    f.g->set_mod_order(ks(R"([{"mod":"oldgod","gate":0},{"mod":"newgod","gate":1}])"));
    auto god = [&](uint32_t e) {
        const Ops o = f.game.ops();
        return o.god_has(o.user, e);
    };
    // SetInvulnerable(true): the old holder (kiln.combat's g_god) and its Gate pin, armed at the turn
    f.game.ents[3].holders.insert(static_cast<int>(old));
    f.game.old_pins.insert({old, 3});
    const KilnHandle h = f.hold(old, "invulnerable", 3, KILN_GATE_PIN, vb(true), vb(true));
    f.turn();
    check(h != 0 && god(3) && f.read("invulnerable", 3).i == 1, "Combat.SetInvulnerable(true): god mode, its pin armed");
    // SetInvulnerable(false): the holder goes now; the pin's release reaches the Gate at its next turn
    f.game.ents[3].holders.erase(static_cast<int>(old));
    f.game.old_pins.erase({old, 3});
    check(!god(3), "Combat.SetInvulnerable(false) ends god mode at once, as before the Gate (not at the next Gate turn)");
    f.g->release(old, h, KILN_GATE_REMOVAL_REVERT);
    f.turn();
    check(!god(3) && f.game.ents[3].gate == -1, "its pin released at the turn: no Gate state is left");
    // a generation-1 pin is the Gate's own: the old holder's SetInvulnerable(false) leaves god mode on
    f.game.ents[4].holders.insert(static_cast<int>(old));
    f.game.old_pins.insert({old, 4});
    const KilnHandle ho = f.hold(old, "invulnerable", 4, KILN_GATE_PIN, vb(true), vb(true));
    const KilnHandle hn = f.hold(gen1, "invulnerable", 4, KILN_GATE_PIN, vb(true), vb(true));
    f.turn();
    f.game.ents[4].holders.erase(static_cast<int>(old));
    f.game.old_pins.erase({old, 4});
    check(ho && hn && god(4), "a generation-1 mod's pin keeps god mode on when the old holder lets go");
}

// The binder's CLAMPED answer (the game kept another value) is the write's result: CLAMPED with the value the game kept, and
// the journal and the removal see that value (G1a's core; G7's seam)
void test_binder_clamp_is_the_result() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    const uint64_t t = f.put(m, "attributes.stamina", 2, vi(900));
    f.turn();
    const KilnGateResult r = res(*f.g, t);
    check(r.outcome == KILN_GATE_CLAMPED && r.after.i == 200 && has(r.reason, "gate:range"),
          "a write past the pair's maximum: CLAMPED, after 200 (the game's clamp), with the binder's reason (outcome " +
              std::to_string(r.outcome) + ", after " + std::to_string(r.after.i) + ")");
    f.core.revoke(m);
    for (int i = 0; i < 3; ++i) f.turn();
    check(f.game.ents[2].attr[KILN_ATTR_STAMINA] == 50 && !has(report(*f.g), "drifted"),
          "the removed mod's clamped write is reverted (200 -> 50), not reported drifted (stamina " +
              std::to_string(f.game.ents[2].attr[KILN_ATTR_STAMINA]) + ")");
    // a hold the game clamps records no game change of its own each step
    Fixture h;
    h.hold(h.mod("k"), "attributes.stamina", 2, KILN_GATE_PIN, vi(900));
    for (int i = 0; i < 4; ++i) h.turn();
    const std::string jr = journal(*h.g, "creatureState[e:2.1].attributes.stamina");
    check(h.game.ents[2].attr[KILN_ATTR_STAMINA] == 200 && has(jr, "\"game\":{\"count\":0,"),
          "a pin the game clamps (900 -> 200) is no game change (" + jr.substr(0, 400) + ")");
    // a clamped ONCE is the value beneath a later hold: a max hold never raises it, even once the game's bound moves
    Fixture x;
    x.put(x.mod("w"), "attributes.stamina", 2, vi(900));
    x.turn();  // the game keeps 200
    x.hold(x.mod("cap"), "attributes.stamina", 2, KILN_GATE_MAX, vi(500));
    x.turn();
    x.game.ents[2].attr_max = 1000;  // the game raises the pair's maximum (a level up); nothing else changes
    x.turn();
    x.turn();
    check(x.game.ents[2].attr[KILN_ATTR_STAMINA] == 200,
          "a max hold of 500 over a write the game clamped to 200 never raises it (stamina " +
              std::to_string(x.game.ents[2].attr[KILN_ATTR_STAMINA]) + ")");
}

// A Gate ONCE of the value the old stack had when the Gate made its layer is that mod's value, not a revert: it stays a
// layer above the old stack (which moved on meanwhile)
void test_creatures_once_equal_old_below() {
    Fixture f;
    f.game.ents[6].below[Game::ck(KILN_CF_SCALE, 0)] = 1.5;  // an old mod's CreatureRef.Scale layer
    f.put(f.mod("m"), "scale", 6, vf(2.25));
    f.turn();
    f.game.ents[6].below[Game::ck(KILN_CF_SCALE, 0)] = 3.0;  // the old mod changes its layer (beneath the Gate's)
    const uint64_t t = f.put(f.mod("n"), "scale", 6, vf(1.5));
    f.turn();
    check(f.read("scale", 6).f == 1.5 && res(*f.g, t).outcome == KILN_GATE_APPLIED,
          "a ONCE of 1.5 (the old stack's value when the Gate's layer was made) reads 1.5, APPLIED (read " +
              std::to_string(f.read("scale", 6).f) + ")");
}

void test_revert_and_keep_on_removal() {
    Fixture f;
    const KilnOwner a = f.mod("a"), k = f.mod("k");
    f.put(a, "attributes.stamina", 3, vi(150));
    f.put(k, "health", 3, vi(400), KILN_GATE_OP_SET, KILN_GATE_REMOVAL_KEEP);
    f.turn();
    f.core.revoke(a);
    f.core.revoke(k);
    for (int i = 0; i < 3; ++i) f.turn();
    check(f.game.ents[3].attr[KILN_ATTR_STAMINA] == 50, "a removed mod's ONCE is reverted (stamina 150 -> 50, still the mod's value)");
    check(f.game.ents[3].health == 400, "a KEEP write stays as plain game data");
    // drifted: the game moved the field since the mod's write
    Fixture d;
    const KilnOwner m = d.mod("m");
    d.put(m, "attributes.stamina", 3, vi(150));
    d.turn();
    d.game.ents[3].attr[KILN_ATTR_STAMINA] = 90;  // spent by the game
    d.core.revoke(m);
    for (int i = 0; i < 3; ++i) d.turn();
    check(d.game.ents[3].attr[KILN_ATTR_STAMINA] == 90 && has(report(*d.g), "drifted"), "a drifted value is kept and reported drifted");
}

void test_stale_key() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    const uint64_t t = f.put(m, "health", 5, vi(300));
    f.game.ents[5].gen = 2;  // the entity died and its id names another one now
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_DROPPED && has(res(*f.g, t).reason, "gate:stale_key") && f.game.ents[5].health == 100,
          "a write of an entity whose generation moved on is DROPPED gate:stale_key, nothing written");
    f.game.ents.erase(6);
    KilnGateWrite w = wr(f.field("health"), Fixture::key(6), vi(1));
    uint64_t t2 = 0;
    f.g->write(m, &w, &t2);
    f.turn();
    check(res(*f.g, t2).outcome == KILN_GATE_DROPPED, "a write of a despawned entity is DROPPED");
}

// fix-entityref-key (INT3b): Kiln.Gate's GateKey.Of(EntityRef) sends the ref's serial, a Kiln identity stamp
// (core/src/entity_stamp.h), in the key's b. The binder takes it whole and checks it against the stamp the entity carries
// now: a player's is the session in its slot (a reused slot's old ref is stale even under the same generation), another
// entity's is kiln.spawn's SpawnTime (asked once per generation). A stale ref answers gate:stale_key, players and creatures
// alike; e:<id> (now) and e:<id>.<generation> are unchanged.
KilnGateKey ekey(uint32_t e, uint64_t b) { return KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, e, b}; }
uint64_t put_key(Fixture& f, KilnOwner o, const char* field, const KilnGateKey& k, int64_t v) {
    KilnGateWrite w = wr(f.field(field), k, vi(v));
    uint64_t t = 0;
    return f.g->write(o, &w, &t) == KILN_OK ? t : 0;
}
void test_entity_ref_keys() {
    namespace es = kiln::entitystamp;
    // the encodings Kiln.Players and Kiln.Spawn make (Kiln.Players.Tests pins the same value): INT3b's lab bot (slot 15,
    // handle 0x154f, joined at step 7003) carried 0x1800015400001b5b (e:16.1729383717199158107)
    check(es::player(0x154f, 7003) == 0x1800015400001b5bull && es::player(UINT32_MAX, UINT64_MAX) == UINT64_MAX >> 3,
          "a player session's stamp is Kiln.Players' (INT3b's bot: 0x1800015400001b5b; the masks' limit: 2^61 - 1)");
    check(es::spawn(true, 0x0123456789abcdefll, 0) == 0x3123456789abcdefull && es::spawn(false, 0, 42) == 0x380000000000002aull &&
              es::spawn(false, 0, 0) == 0 && es::spawn(true, 1ll << 59, 7) == 0x3800000000000007ull,
          "a spawn stamp is Kiln.Spawn's: the SpawnTime, else the tracker serial (bit 59), else none");
    check(es::place_of(3) == 0 && es::place_of(0xffffffffull) == 0 && es::place_of(0x1800015400001b5bull) == es::kPlayers &&
              es::place_of(0x3123456789abcdefull) == es::kSpawn && es::place_of(2ull << 60 | 5) == es::kItems && es::place_of(1ull << 60) == 0,
          "a stamp's place is its top 4 bits; a generation, 0 and an empty value have none");
    Fixture f;
    const KilnOwner m = f.mod("m");
    Game::Ent& wolf = f.game.ents[5000];  // a creature (ids above 1023 carry kiln.spawn's stamps)
    wolf.gen = 3, wolf.stamp = es::spawn(true, 0x0123456789abcdefll, 0);
    Game::Ent& bot = f.game.ents[16];  // the player in slot 15
    bot.stamp = es::player(0x154f, 7003);
    const uint64_t ws = wolf.stamp, bs = bot.stamp;
    KilnGateField fd{};
    fd.size = sizeof fd;
    KilnGateKey k{};
    check(f.b->key_of(16, &k) && k.b == bs, "a player key made for a hold carries the current session");
    check(f.g->resolve(ks("creatureState[e:16].invulnerable"), &fd, &k) == KILN_OK && k.b == bs,
          "a resolved player pin names the player currently in the slot");
    check(f.g->resolve(ks("creatureState[e:16.0].invulnerable"), &fd, &k) == KILN_OK && k.b == bs,
          "the explicit zero-generation spelling also resolves to the current login");
    const std::string wref = "creatureState[e:5000." + std::to_string(ws) + "].health";
    check(f.g->resolve(ks(wref), &fd, &k) == KILN_OK && k.a == 5000 && k.b == ws,
          "e:<id>.<serial> (GateKey.Of(EntityRef)'s text) resolves with the serial whole");
    check(f.g->resolve(ks("creatureState[e:5000." + std::to_string(2ull << 60 | 5) + "].health"), &fd, &k) != KILN_OK &&
              f.g->resolve(ks("creatureState[e:5000." + std::to_string(1ull << 40) + "].health"), &fd, &k) != KILN_OK &&
              f.g->resolve(ks("creatureState[e:5000.99999999999999999999].health"), &fd, &k) != KILN_OK &&
              f.g->resolve(ks("creatureState[e:5000.+3].health"), &fd, &k) != KILN_OK,
          "an item's stamp, a number no source makes, one past 64 bits or a signed one names no creature (gate:no_key)");
    // a hold through the creature's ref applies; its checks ask kiln.spawn once for this generation
    KilnGateHold h = hd(f.field("health"), ekey(5000, ws), KILN_GATE_MIN, vi(150));
    KilnHandle hh = 0;
    check(f.g->hold(m, &h, &hh, nullptr) == KILN_OK && hh, "a min hold through the creature's EntityRef key");
    f.turn();
    check(f.game.ents[5000].health == 150, "the hold through the ref applies (100 -> 150, health " + std::to_string(f.game.ents[5000].health) + ")");
    const int calls = f.game.stamp_calls;
    for (int i = 0; i < 5; ++i) {
        f.game.ents[5000].health = 120;  // hit
        f.turn();
    }
    check(f.game.ents[5000].health == 150 && f.game.stamp_calls == calls && calls >= 1,
          "held at 150 through 5 hits; the creature's stamp was asked once for its generation (" + std::to_string(f.game.stamp_calls) + " calls)");
    KilnGateWrite w = wr(0, KilnGateKey{}, vi(300));
    w.ref = ks(wref);
    uint64_t t = 0;
    f.g->write(m, &w, &t);
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_APPLIED && f.game.ents[5000].health == 300, "a write through the ref's text applies (300)");
    // the creature is gone and the game gave its id to a new spawn: the old ref is stale, its hold gone
    f.game.ents[5000] = Game::Ent{};
    f.game.ents[5000].gen = 4, f.game.ents[5000].stamp = es::spawn(true, 0x0123456789abcdf0ll, 0);
    const uint64_t t2 = put_key(f, m, "health", ekey(5000, ws), 1);
    f.turn();
    f.turn();
    // one read: the Gate keeps a final result for two reads, and check()'s arguments may be evaluated in either order
    const KilnGateResult r2 = res(*f.g, t2);
    check(r2.outcome == KILN_GATE_DROPPED && has(r2.reason, "gate:stale_key") && f.game.ents[5000].health == 100,
          std::string("the old ref of a reused id: DROPPED gate:stale_key, and neither it nor its min hold touch the new creature (") +
              r2.reason + ", health " + std::to_string(f.game.ents[5000].health) + ")");
    // the player: the ref of the session in the slot applies; once the slot's next session plays (same entity id, same
    // generation) the old ref is stale and leaves the new player alone
    const uint64_t t3 = put_key(f, m, "health", ekey(16, bs), 250);
    f.turn();
    check(res(*f.g, t3).outcome == KILN_GATE_APPLIED && f.game.ents[16].health == 250, "a write through the player's EntityRef applies (250)");
    f.game.ents[16].stamp = es::player(0x158f, 9100), f.game.ents[16].health = 100;  // left; the next connection took slot 15
    const uint64_t t4 = put_key(f, m, "health", ekey(16, bs), 1);
    const uint64_t t5 = put_key(f, m, "attributes.stamina", ekey(16, f.game.ents[16].stamp), 77);
    f.turn();
    const KilnGateResult r4 = res(*f.g, t4);
    check(r4.outcome == KILN_GATE_DROPPED && has(r4.reason, "gate:stale_key") && f.game.ents[16].health == 100,
          std::string("a reused slot's old ref: DROPPED gate:stale_key, the new player untouched (") + r4.reason + ")");
    check(res(*f.g, t5).outcome == KILN_GATE_APPLIED && f.game.ents[16].attr[KILN_ATTR_STAMINA] == 77, "the new session's ref applies (stamina 77)");
    // without a stamp source (a build whose kiln.spawn / kiln.players is not there) a stamped key names nothing: never guessed
    Fixture n;
    Ops o = n.game.ops();
    o.stamp = nullptr;
    Binder nb(o);
    n.game.ents[5000].stamp = ws;
    const KilnGateKey nk = ekey(5000, ws);
    check(nb.desc().key_alive(nb.desc().user, &nk) == 0, "no stamp source: a stamped key is GONE (stale_key), never another entity's");
}

void test_invulnerable_inline() {
    Fixture f;
    const KilnOwner a = f.mod("a"), b = f.mod("b");
    f.g->set_mod_order(ks(R"([{"mod":"a","gate":0},{"mod":"b","gate":1}])"));
    // an old holder (Combat.SetInvulnerable) holds god mode; a pin of the Gate's of the same is no state of the Gate's
    f.game.ents[4].holders.insert(1);
    const KilnHandle ha = f.hold(a, "invulnerable", 4, KILN_GATE_PIN, vb(true), vb(true));
    f.turn();
    check(ha && f.game.ents[4].gate == 1 && f.read("invulnerable", 4).i == 1, "a pin of invulnerable ARMs kiln.combat's inline hold (forced on)");
    // a generation-1 mod pins it off: above the old stack, whatever the holders say
    const KilnHandle hb = f.hold(b, "invulnerable", 4, KILN_GATE_PIN, vb(false), vb(false));
    f.turn();
    check(hb && f.game.ents[4].gate == 0 && f.read("invulnerable", 4).i == 0, "a generation-1 pin off wins over the old holders (forced off)");
    f.g->release(b, hb, 0);
    f.g->release(a, ha, 0);
    for (int i = 0; i < 2; ++i) f.turn();
    check(f.game.ents[4].gate == -1 && f.read("invulnerable", 4).i == 1, "released: DISARM, the old holders decide again (god mode on)");
    // a ONCE of the holders' own answer leaves no state behind
    f.put(a, "invulnerable", 4, vb(true));
    f.turn();
    check(f.game.ents[4].gate == -1, "a ONCE equal to the old holders' answer clears the Gate's state");
    f.put(a, "invulnerable", 5, vb(true));
    f.turn();
    check(f.game.ents[5].gate == 1, "a ONCE true on an entity nobody holds turns it on");
}

void test_creatures_layer() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    f.game.ents[6].below[Game::ck(KILN_CF_SCALE, 0)] = 1.5;  // an old mod's CreatureRef.Scale layer
    const uint64_t t = f.put(m, "scale", 6, vf(2.25));
    f.turn();
    check(f.game.ents[6].gate_layer.count(Game::ck(KILN_CF_SCALE, 0)) && f.read("scale", 6).f == 2.25 &&
              res(*f.g, t).outcome == KILN_GATE_APPLIED,
          "a Gate write of scale is the Gate's layer above the old owner layers (2.25 over 1.5), APPLIED");
    // an old mod changes its layer meanwhile: beneath the Gate's
    f.game.ents[6].below[Game::ck(KILN_CF_SCALE, 0)] = 3.0;
    check(f.read("scale", 6).f == 2.25, "an old layer set later stays beneath the Gate's (two stacks)");
    f.core.revoke(m);
    for (int i = 0; i < 3; ++i) f.turn();
    check(!f.game.ents[6].gate_layer.count(Game::ck(KILN_CF_SCALE, 0)) && f.read("scale", 6).f == 3.0,
          "removed: the revert writes the base, which is the old stack's value now: the Gate's layer goes (3.0 shows)");
    // a float as the game keeps it (f32) is not a clamp
    const uint64_t t2 = f.put(f.mod("x"), "scale", 7, vf(0.3));
    f.turn();
    check(res(*f.g, t2).outcome == KILN_GATE_APPLIED, "0.3 stored as an f32 reads back APPLIED (no false clamp)");
    // holds on a creature value
    const KilnOwner h = f.mod("h");
    f.hold(h, "level", 8, KILN_GATE_MIN, vi(20));
    f.turn();
    check(f.read("level", 8).i == 20, "a min hold of level raises it through the Gate's layer (5 -> 20)");
    f.put(f.mod("y"), "loot.disabled", 8, vb(true));
    f.put(f.mod("y"), "faction", 8, vi(12));
    f.put(f.mod("y"), "resist.fire", 8, vf(0.5));
    f.turn();
    check(f.read("loot.disabled", 8).i == 1 && f.read("faction", 8).i == 12 && f.read("resist.fire", 8).f == 0.5,
          "loot.disabled, faction (farmAnimal) and resist.fire write through the Gate's layer");
}

void test_relations_and_read_only() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    const uint64_t t = f.put(m, "relations.player", 2, vi(KILN_REL_HOSTILE));
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_APPLIED && f.game.ents[2].rel[7] == KILN_REL_HOSTILE,
          "relations.* are proven: APPLIED to the creature's npcai row");
    check(res(*f.g, t).outcome == KILN_GATE_APPLIED && f.read("relations.player", 2).i == KILN_REL_HOSTILE,
          "relations.* are proven and write through kiln.npcai's entity row");
    const uint64_t t2 = f.put(m, "dead", 2, vb(true));
    check(res(*f.g, t2).outcome == KILN_GATE_REFUSED && has(res(*f.g, t2).reason, "gate:read_only"), "dead is read only");
}

// attributes.shroudTime only reads: live on the world's thread, elsewhere the value the Gate published last. Its state blocks no
// read; it names the refusal of a write or a hold, which are refused gate:read_only once a proof maps the field.
void test_shroud_time_only_reads() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    const uint32_t field = f.field("attributes.shroudTime");
    int32_t& seconds = f.game.ents[7].attr[kc::shroud::kind];
    seconds = 55;
    auto read = [&](KilnGateKey k, KilnContentValue* v) { return f.g->read(m, field, &k, v); };
    auto off_thread = [&](KilnContentValue* v) {  // by e:7, the key combat's own changes are recorded under
        KilnResult rc = KILN_OK;
        std::thread([&] { rc = read(Fixture::key(7, 0), v); }).join();
        return rc;
    };
    auto refused = [&](const std::string& reason, const char* state) {
        const KilnGateResult w = res(*f.g, f.put(m, "attributes.shroudTime", 7, vi(10)));
        check(w.outcome == KILN_GATE_REFUSED && has(w.reason, reason), std::string(state) + ", a write: " + w.reason);
        KilnGateHold h = hd(field, Fixture::key(7), KILN_GATE_PIN, vi(10));
        KilnHandle out = 99;
        uint64_t t = 0;
        const KilnResult rc = f.g->hold(m, &h, &out, &t);
        const KilnGateResult r = res(*f.g, t);
        check(rc == KILN_ERR_UNAVAILABLE && !out && r.outcome == KILN_GATE_REFUSED && has(r.reason, reason),
              std::string(state) + ", a hold: " + r.reason);
    };

    KilnGateField fd{};
    fd.size = sizeof fd;
    KilnGateKey k{};
    check(f.g->resolve(ks("creatureState[e:7].attributes.shroudTime"), &fd, &k) == KILN_OK && fd.id == field &&
              fd.mapping == KILN_REGISTRY_UNPROVEN && (fd.flags & KILN_GATE_F_READ_ONLY) && !fd.holds && has(fd.reason, "gate:unproven"),
          "shroudTime resolves: unproven, read only, no holds");
    KilnContentValue v{};
    check(read(Fixture::key(7), &v) == KILN_OK && v.type == KILN_CV_INT && v.i == 55, "unproven, it reads: 55 whole seconds");
    seconds = 54;
    check(read(Fixture::key(7), &v) == KILN_OK && v.i == 54, "... live on the world's thread: 54");
    check(read(Fixture::key(8), &v) == KILN_ERR_NOT_FOUND && read(Fixture::key(7, 33), &v) == KILN_ERR_NOT_FOUND,
          "not found: an entity without the timer, a key of an earlier entity");
    refused("gate:unproven", "unproven");
    f.turn();
    check(seconds == 54 && off_thread(&v) == KILN_ERR_WRONG_THREAD, "nothing changed or published: another thread's read is refused");

    f.j.shroud_change(m, 7, 45, 54, "Attributes.Add");
    f.turn();
    seconds = 53;
    check(read(Fixture::key(7, 0), &v) == KILN_OK && v.i == 53, "after a recorded change the world's thread still reads live: 53");
    check(off_thread(&v) == KILN_OK && v.i == 54, "... and another thread the value published at the turn: 54");

    check(f.g->set_mapping(field, KILN_REGISTRY_MAPPED, ks("")) == KILN_OK, "a proof maps the field");
    refused("gate:read_only", "mapped");
    f.g->world_stopping(KILN_WORLD_SERVER);
    check(seconds == 53 && off_thread(&v) == KILN_ERR_WRONG_THREAD, "a stopped world's published value is gone");
}

void test_clamps_and_refusals() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    const uint64_t t = f.put(m, "attributes.stamina", 1, vi(900));
    f.turn();
    // CLAMPED with the value the game kept (test_binder_clamp_is_the_result)
    check(res(*f.g, t).outcome == KILN_GATE_CLAMPED && f.game.ents[1].attr[KILN_ATTR_STAMINA] == 200,
          "a value past the pair's maximum: the game's own clamp keeps 200 (not a refusal)");
    const uint64_t t2 = f.put(m, "attributes.mana", 1, vi(10));
    KilnGateHold hm = hd(f.field("attributes.mana"), Fixture::key(1), KILN_GATE_MIN, vi(5));
    KilnHandle hmh = 0;
    uint64_t hmt = 0;
    f.g->hold(f.mod("h"), &hm, &hmh, &hmt);
    f.turn();
    // the turn's read before the write failed: a refusal with the binder's reason, never a silent drop (G7's seam in the core).
    // Each result is read once (TM3): the core keeps a result until it is read twice, and the argument order of check() is
    // the compiler's (g++ built the message first, so the condition's second read was the third, and found nothing)
    const KilnGateResult r2 = res(*f.g, t2);
    check(r2.outcome == KILN_GATE_REFUSED && has(r2.reason, "gate:no_key"),
          "an entity without the component (no Mana): REFUSED gate:no_key, the field has no value on it (" + std::string(r2.reason) + ")");
    const KilnGateResult rh = hmt ? res(*f.g, hmt) : KilnGateResult{};
    check(hmt && rh.outcome == KILN_GATE_REFUSED && has(rh.reason, "gate:no_key"),
          "a hold of it: its first application is answered REFUSED gate:no_key (outcome " + std::to_string(rh.outcome) + ")");
    const uint64_t t3 = f.put(m, "healthMax", 1, vi(10));
    check(res(*f.g, t3).outcome == KILN_GATE_REFUSED && has(res(*f.g, t3).reason, "gate:read_only"), "healthMax is read only");
    const uint64_t t4 = f.put(m, "health", 1, vi(-5));
    check(res(*f.g, t4).outcome == KILN_GATE_REFUSED && has(res(*f.g, t4).reason, "gate:range"), "health below 0: gate:range at the call");
}

void test_old_api_notes() {
    Fixture f;
    const KilnOwner old = f.mod("oldmod");
    f.game.ents[7].attr[kc::shroud::kind] = 55;
    KilnShroudTimeGain gain{sizeof(KilnShroudTimeGain), KILN_SHROUD_APPLIED, 45, 55, 300, 10};
    f.j.shroud_gain(old, 7, gain);
    gain.outcome = KILN_SHROUD_INDETERMINATE;
    f.j.shroud_gain(old, 8, gain);
    f.game.ents[9].attr[kc::shroud::kind] = 300;
    f.j.shroud_change(old, 9, 296, 300, "Attributes.Add");
    f.j.shroud_change(old, 8, 310, 310, "Attributes.Add");
    const auto put = f.put(old, "attributes.shroudTime", 7, vi(10));
    f.turn();
    const auto pickup = journal(*f.g, "creatureState[e:7].attributes.shroudTime");
    check(has(pickup, "oldmod") && has(pickup, "Attributes.RestoreShroudTime") && has(pickup, "action"),
          "a confirmed pickup is an action under its owner's name");
    const auto change = journal(*f.g, "creatureState[e:9].attributes.shroudTime");
    check(has(change, "oldmod") && has(change, "Attributes.Add") && has(change, "action"), "a pair change is an owned action");
    check(!has(journal(*f.g, "creatureState[e:8].attributes.shroudTime"), "oldmod"), "no action for an uncertain or unchanged timer");
    check(res(*f.g, put).outcome == KILN_GATE_REFUSED && f.read("attributes.shroudTime", 7).i == 55,
          "no unchecked write through the Gate");
    // Combat.SetHealth of an old mod: written at once by kiln.combat, then journaled under the mod
    KilnGateKey k{};
    KilnContentValue before{}, after{};
    const uint32_t hf = f.b->index_of("health");
    check(f.j.value(7, hf, &k, &before) && before.i == 100, "the front-end reads the value before its write");
    f.game.ents[7].health = 300;  // the old path's own write (t_set_health)
    f.j.value(7, hf, &k, &after);
    check(f.j.note(old, hf, k, before, after, KILN_GATE_ONCE, "Combat.SetHealth") == KILN_OK, "the write is noted under the mod");
    f.turn();
    const std::string jr = journal(*f.g, "creatureState[e:7].health");
    check(has(jr, "oldmod") && has(jr, "Combat.SetHealth"), "the journal names the old mod and its API");
    check(f.game.set_health_calls == 0, "the note writes nothing (the old path already did)");
    // an old API's hit (Combat.Damage) is counted per (action, mod) when it concludes, never journaled nor reverted
    const KilnOwner hitter = f.mod("hitter");
    KilnDamageRequest q{};
    q.size = sizeof q, q.target = 8, q.amount = 40;
    uint64_t id = 0;
    f.game.ops().damage(&f.game, hitter, &q, &id);
    f.b->note_hit(hitter, id, 8, false, 40, "Combat.Damage");
    f.turn();
    check(f.b->pending_hits() == 0, "an old hit waits for its conclusion");
    f.game.conclude();
    f.turn();
    check(f.game.ents[8].health == 60 && has(f.records(), R"("action":"creatureState.damage","who":"hitter","calls":1,"noted":1)"),
          "the old hit concluded (100 -> 60) and is counted for hitter as a noted creatureState.damage");
    check(journal(*f.g, "creatureState[e:8].health").find("hitter") == std::string::npos, "an action's effect is not journaled");
    f.b->note_heal(hitter, 8, 15, 15, 75, f.step, "Combat.Heal");
    check(has(f.records(), R"("action":"creatureState.heal","who":"hitter","calls":1,"noted":1)"), "an old heal is counted (noted)");
    f.core.revoke(old);
    f.core.revoke(hitter);
    for (int i = 0; i < 3; ++i) f.turn();
    check(f.game.ents[7].health == 100, "the removed old mod's noted SetHealth is reverted (its value still held: 300 -> 100)");
    check(f.game.ents[8].health == 60, "a hit (an action) is not reverted");
    check(f.game.ents[7].attr[kc::shroud::kind] == 55 && f.game.ents[9].attr[kc::shroud::kind] == 300,
          "unload never reverts remaining seconds");
    // no Gate: nothing is journaled, nothing breaks
    Journal none;
    check(none.note(old, hf, k, before, after, KILN_GATE_ONCE, "x") == KILN_ERR_UNAVAILABLE, "without the Gate a note is a no-op");
}

void test_actions() {
    Fixture f;
    const KilnOwner m = f.mod("arena");
    const uint64_t t = f.act(m, "damage", 3, R"({"amount": 30, "attacker": "e:1000", "reaction": "heavy"})");
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_PENDING && f.b->pending_hits() == 1, "damage is a real hit queued for the game: PENDING");
    check(f.game.hits.begin()->second.owner == m && f.game.hits.begin()->second.q.attacker == 1000 &&
              f.game.hits.begin()->second.q.reaction == 4,
          "the hit carries the mod's owner, the attacker (kill credit) and the reaction");
    f.game.conclude();
    f.turn();
    const KilnGateResult r = res(*f.g, t);
    check(r.outcome == KILN_GATE_APPLIED && f.game.ents[3].health == 70, "the game applied it: APPLIED (100 -> 70)");
    check(has(f.records(), "\"healthAfter\":70"), "its receipt: health before and after");
    const uint64_t tk = f.act(m, "kill", 4, "{}");
    f.turn();
    f.game.conclude();
    f.turn();
    check(res(*f.g, tk).outcome == KILN_GATE_APPLIED && f.game.ents[4].health == 0 && has(f.records(), "\"killingBlow\":true"),
          "kill: a killing blow of exactly its health");
    f.game.ents[5].holders.insert(1);
    const uint64_t td = f.act(m, "damage", 5, R"({"amount": 10})");
    f.turn();
    f.game.conclude();
    f.turn();
    check(res(*f.g, td).outcome == KILN_GATE_DROPPED && f.game.ents[5].health == 100, "a hit on an invulnerable target: DROPPED");
    const uint64_t th = f.act(m, "heal", 3, R"({"amount": 500})");
    f.turn();
    check(res(*f.g, th).outcome == KILN_GATE_APPLIED && f.game.ents[3].health == 500 && has(f.records(), "\"healed\":430"),
          "heal: applied at the turn, up to the maximum (70 -> 500, healed 430)");
    const uint64_t tb = f.act(m, "damage", 3, R"({"amount": -4})");
    f.turn();
    check(res(*f.g, tb).outcome == KILN_GATE_REFUSED && has(res(*f.g, tb).reason, "gate:range"), "bad arguments: REFUSED gate:range");
    const uint64_t tu = f.act(m, "say", 3, R"({"tag": 7})");
    f.turn();
    check(res(*f.g, tu).outcome == KILN_GATE_REFUSED && has(res(*f.g, tu).reason, "gate:unproven"),
          "an action the Gate only counts (say): a Gate call is REFUSED gate:unproven");
    f.core.revoke(m);
    for (int i = 0; i < 3; ++i) f.turn();
    check(f.game.ents[3].health == 500, "actions are never reverted on removal");
}

// the per-step cost of creatureState's holds and the old APIs' notes (DESIGN 9.1): 2,000 entities held (min health, step
// cadence), the game changing a quarter of them each step, and 2,000 notes of old-API writes per step; reported, not asserted
// (a loaded host under ASan: the lane report quotes an -O2 run of the same)
#ifdef NDEBUG
constexpr const char* kBuild = "-O2";
#else
constexpr const char* kBuild = "ASan";
#endif
// one load: <holds> min holds (two mods, the core's budget is 1,024 holds per mod), a quarter of them hit by the game each
// step, and <notes> old-API writes (a third mod's Combat.SetHealth) noted each step; the turn's cost per step
void perf_load(uint32_t holds, uint32_t notes, const char* what) {
    Fixture f;
    const KilnOwner m = f.mod("perf"), m2 = f.mod("perf2"), writer = f.mod("perf-writer");
    const uint32_t n = std::max(holds, notes);
    for (uint32_t e = 10; e < 10 + n; ++e) f.game.ents[e];
    bool all = true;
    for (uint32_t e = 10; e < 10 + holds; ++e) all = f.hold(e < 10 + holds / 2 ? m : m2, "health", e, KILN_GATE_MIN, vi(60)) != 0 && all;
    check(all, std::string(what) + ": the min holds are placed");
    f.turn();
    const uint32_t hf = f.b->index_of("health");
    auto t0 = std::chrono::steady_clock::now();
    constexpr int kSteps = 20;
    for (int step = 0; step < kSteps; ++step) {
        for (uint32_t e = 10 + (step % 4); e < 10 + holds; e += 4) f.game.ents[e].health = 30;  // the game's hits
        for (uint32_t e = 10; e < 10 + notes; ++e) {  // the old API's writes, noted
            KilnGateKey k{};
            KilnContentValue b{}, a{};
            f.j.value(e, hf, &k, &b);
            a = b;
            a.i += 1;
            f.j.note(writer, hf, k, b, a, KILN_GATE_ONCE, "Combat.SetHealth");
        }
        f.turn();
    }
    const double us = std::chrono::duration<double, std::micro>(std::chrono::steady_clock::now() - t0).count() / kSteps;
    bool held = true;
    for (uint32_t e = 10; e < 10 + holds; ++e) held = held && f.game.ents[e].health >= 60;
    std::printf("INFO creatureState per step, %s: %u min holds (%u hit by the game) + %u old-API notes: %.0f us per turn (%s build)\n", what,
                holds, holds / 4, notes, us, kBuild);
    check(held, std::string(what) + ": every held entity is at or above its min after the steps (the game's hits and the old API's writes under the holds)");
}

void perf() {
    perf_load(200, 50, "a busy server");
    perf_load(2000, 0, "holds only");
    perf_load(0, 2000, "notes only");
    perf_load(2000, 2000, "the extreme");
}

void test_enum_by_name() {
    Fixture f;
    f.game.ents[9];
    const KilnOwner m = f.mod("m");
    auto rj = [&](const std::string& ref) {
        char buf[128] = {};
        size_t len = 0;
        const KilnResult rc = f.g->read_json(m, ks(ref), buf, sizeof buf, &len);
        return rc == KILN_OK ? std::string(buf, len) : "<rc:" + std::to_string(rc) + ">";
    };
    auto put_json = [&](KilnOwner o, const char* field, uint32_t e, const char* json) {
        KilnGateWrite w = wr(f.field(field), Fixture::key(e), KilnContentValue{});
        w.json = ks(json);
        uint64_t t = 0;
        f.g->write(o, &w, &t);
        return t;
    };
    // Initial reads through read_json return the enum name in JSON quotes (orig faction = 5 = wildlife, orig relation = 0 = game)
    check(rj("creatureState[e:9].faction") == "\"wildlife\"",
          "faction initial read_json is quoted name (got " + rj("creatureState[e:9].faction") + ")");
    check(rj("creatureState[e:9].relations.vukah") == "\"game\"",
          "relations.vukah initial read_json is quoted name (got " + rj("creatureState[e:9].relations.vukah") + ")");

    // Quoted JSON name ("\"vukah\"") and bare name ("scavenger") both resolve to their schema indices
    const uint64_t t1 = put_json(m, "faction", 9, "\"vukah\"");
    const uint64_t t2 = put_json(m, "relations.vukah", 9, "\"hostile\"");
    f.turn();
    const KilnGateResult r1 = res(*f.g, t1), r2 = res(*f.g, t2);
    check(r1.outcome == KILN_GATE_APPLIED && f.read("faction", 9).i == 3 && rj("creatureState[e:9].faction") == "\"vukah\"",
          "faction written by quoted name \"vukah\" -> 3 (outcome " + std::to_string(r1.outcome) + " " + r1.reason + ", read " +
              rj("creatureState[e:9].faction") + ")");
    check(r2.outcome == KILN_GATE_APPLIED && f.game.ents[9].rel[3] == KILN_REL_HOSTILE &&
              rj("creatureState[e:9].relations.vukah") == "\"hostile\"",
          "relations.vukah written by quoted name \"hostile\" -> 1 (outcome " + std::to_string(r2.outcome) + " " + r2.reason + ", read " +
              rj("creatureState[e:9].relations.vukah") + ")");

    const uint64_t t3 = put_json(m, "faction", 9, "scavenger");
    const uint64_t t4 = put_json(m, "relations.vukah", 9, "friendly");
    f.turn();
    check(res(*f.g, t3).outcome == KILN_GATE_APPLIED && f.read("faction", 9).i == 4 && rj("creatureState[e:9].faction") == "\"scavenger\"",
          "faction written by unquoted name scavenger -> 4");
    check(res(*f.g, t4).outcome == KILN_GATE_APPLIED && f.game.ents[9].rel[3] == KILN_REL_FRIENDLY &&
              rj("creatureState[e:9].relations.vukah") == "\"friendly\"",
          "relations.vukah written by unquoted name friendly -> 2");

    // Numeric writes keep working as before
    const uint64_t tn = f.put(m, "relations.vukah", 9, vi(KILN_REL_NEUTRAL));
    f.turn();
    check(res(*f.g, tn).outcome == KILN_GATE_APPLIED && f.game.ents[9].rel[3] == KILN_REL_NEUTRAL &&
              rj("creatureState[e:9].relations.vukah") == "\"neutral\"",
          "relations.vukah numeric write 3 still works and reads back \"neutral\"");

    // Unknown name is refused with the valid names in the reason
    const uint64_t tb1 = put_json(m, "relations.vukah", 9, "\"bogus\"");
    const uint64_t tb2 = put_json(m, "relations.vukah", 9, "bogus");
    f.turn();
    const KilnGateResult rb1 = res(*f.g, tb1), rb2 = res(*f.g, tb2);
    check(rb1.outcome == KILN_GATE_REFUSED && has(rb1.reason, "hostile") && has(rb1.reason, "neutral"),
          std::string("unknown quoted enum name refused with valid names (") + rb1.reason + ")");
    check(rb2.outcome == KILN_GATE_REFUSED && has(rb2.reason, "hostile") && has(rb2.reason, "neutral"),
          std::string("unknown bare enum name refused with valid names (") + rb2.reason + ")");

    // A numeric value with no schema name stays a number in read_json
    f.game.ents[9].below[Game::ck(KILN_CF_FACTION, 0)] = 99;
    f.game.ents[9].gate_layer.erase(Game::ck(KILN_CF_FACTION, 0));
    check(rj("creatureState[e:9].faction") == "99",
          "enum value without a schema name stays numeric in read_json (got " + rj("creatureState[e:9].faction") + ")");
}

}  // namespace

int main() {
    test_register_and_resolve();
    test_once_read_back();
    test_hold_min_health_game_journaled();
    test_min_hold_never_prevents_death();
    test_min_hold_composed_never_revives();
    test_old_invulnerable_immediate();
    test_binder_clamp_is_the_result();
    test_creatures_once_equal_old_below();
    test_revert_and_keep_on_removal();
    test_stale_key();
    test_entity_ref_keys();
    test_invulnerable_inline();
    test_creatures_layer();
    test_relations_and_read_only();
    test_enum_by_name();
    test_shroud_time_only_reads();
    test_clamps_and_refusals();
    test_old_api_notes();
    test_actions();
    perf();
    return finish("creature_state_test");
}

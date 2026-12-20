// SPDX-License-Identifier: MIT
// Host test of the playerState binder (gate_players.cpp, lane G8) on the real Gate core (core/src/services/gate_core.cpp)
// and G10's action store, over a fake game (the Backend): DESIGN 10.4's "binder fakes per registry" (write, read, hold,
// the game's change journaled, release, revert, stale key), plus the character key's text forms, list fields with each
// owner's own layer put back at its removal, Kiln's rules, actions with receipts, the old APIs' notes and the creature
// aliases. Run by native/services/players/tests/test-gate-players.sh (ASan/UBSan).
#include "../../../core/tests/gate_test_support.h"
#include "../../../core/src/entity_stamp.h"
#include "../../../core/src/services/gate_actions_store.h"
#include "../gate_players.h"
#include "../../quests/kiln_knowledge.h"
#include "services/kiln_registry.h"
#include "services/kiln_combat.h"

#include <algorithm>
#include <deque>
#include <map>
#include <set>

using namespace gt;
using kiln::gate::ActionStore;
using kiln::gate::Gate;

namespace gp = kiln::gate_players;

namespace {

// ---- the fake game ----
struct Player {
    uint64_t a = 0, b = 0, account = 0;
    uint64_t stamp = 0;  // the session's Kiln identity stamp (Kiln.Players StampOf; 0: none)
    int64_t level = 5, experience = 10, needed = 100;
    std::set<uint32_t> nodes, knowledge;
    std::map<uint32_t, uint32_t> flag_bits;  // a Flags entry's set flags (in `knowledge` while any is set)
    KilnRulesPlayer rules{};
};
struct Game {
    std::map<KilnEntity, Player> players;
    struct Req {
        KilnProgressionRequest rq;
    };
    std::deque<Req> queue;
    struct KReq {
        uint64_t id;
        KilnEntity e;
        uint32_t knowledge;
        bool revoke;
        int state = 0;
        uint32_t value = 0;  // kiln.knowledge's value as the binder passed it (grant: amount / flag; revoke: flag or ALL)
        std::string why;     // state 2: kiln.knowledge's reason
    };
    std::vector<KReq> kreqs;
    uint64_t next = 1, step = 1;
    int submits = 0, rules_sets = 0;
    uint32_t level_cap = 1000;  // the game's player level cap (SET_LEVEL keeps the level within it)
    uint32_t refuse_node = 0;  // an unlock the game refuses
    uint32_t points_left = 1000;  // unowned skill-point knowledge the game still has (GIVE_POINTS gives at most this many)
    int32_t points_given = 0;     // skill points the game gave
    bool progression_off = false;  // kiln.progression's changes are off on this build (submit: UNAVAILABLE)
    bool knowledge_off = false;    // kiln.knowledge cannot change a player's knowledge now (submit: UNAVAILABLE)
    std::set<uint32_t> know_counters;  // Counter entries: kiln.knowledge refuses a grant of 0 (INVALID_ARGUMENT)
    std::set<uint32_t> know_refused;   // entries the game's apply refuses (the request finishes refused)
    std::set<uint32_t> know_flag_ids;  // Flags entries: a grant sets flag `value`, a revoke clears flag `value` or all (ALL)
    Creatures* cr = nullptr;   // the creatures kiln.combat writes (the character's entity)

    static Game* of(void* u) { return static_cast<Game*>(u); }
    gp::Backend backend() {
        gp::Backend b;
        b.user = this;
        b.entity_of = [](void* u, uint64_t a, uint64_t bb) -> KilnEntity {
            for (auto& [e, p] : of(u)->players)
                if (p.a == a && p.b == bb) return e;
            return 0;
        };
        b.key_of = [](void* u, KilnEntity e, uint64_t* a, uint64_t* bb, uint64_t* acc) {
            auto it = of(u)->players.find(e);
            if (it == of(u)->players.end()) return false;
            *a = it->second.a, *bb = it->second.b, *acc = it->second.account;
            return true;
        };
        b.progression = [](void* u, KilnEntity e, KilnProgression* out) -> KilnResult {
            auto it = of(u)->players.find(e);
            if (it == of(u)->players.end()) return KILN_ERR_NOT_FOUND;
            out->entity = e;
            out->flags = KILN_PROG_HAS_LEVEL | KILN_PROG_HAS_POINTS | KILN_PROG_HAS_SKILLS;
            out->level = static_cast<uint32_t>(it->second.level);
            out->experience = static_cast<uint32_t>(it->second.experience);
            out->experience_needed = static_cast<uint32_t>(it->second.needed);
            out->points_total = static_cast<uint32_t>(it->second.level - 1 + of(u)->points_given);
            out->points_available = static_cast<int32_t>(out->points_total) - static_cast<int32_t>(it->second.nodes.size());
            out->nodes = static_cast<uint32_t>(it->second.nodes.size());
            return KILN_OK;
        };
        b.nodes = [](void* u, KilnEntity e, std::vector<KilnSkillNodeState>* out) -> KilnResult {
            auto it = of(u)->players.find(e);
            if (it == of(u)->players.end()) return KILN_ERR_NOT_FOUND;
            for (uint32_t n : it->second.nodes) out->push_back(KilnSkillNodeState{n, 1, 0, 1});
            return KILN_OK;
        };
        b.submit = [](void* u, const KilnProgressionRequest& rq, uint64_t* id) -> KilnResult {
            if (of(u)->progression_off) return KILN_ERR_UNAVAILABLE;  // kiln.progression: "changes are off"
            if (!of(u)->players.count(rq.entity)) return KILN_ERR_NOT_FOUND;
            of(u)->queue.push_back(Req{rq});
            ++of(u)->submits;
            *id = of(u)->next++;
            return KILN_OK;
        };
        b.knowledge = [](void* u, KilnEntity e, std::vector<uint32_t>* ids) -> KilnResult {
            auto it = of(u)->players.find(e);
            if (it == of(u)->players.end()) return KILN_ERR_NOT_FOUND;
            ids->assign(it->second.knowledge.begin(), it->second.knowledge.end());
            return KILN_OK;
        };
        // kiln.knowledge's submit checks (t_submit): no such player object NOT_FOUND; a Counter grant of 0 or a flag the
        // entry does not have (above 31) INVALID_ARGUMENT
        b.knowledge_change = [](void* u, KilnEntity e, uint32_t id, uint32_t value, bool revoke, uint64_t* req) -> KilnResult {
            if (of(u)->knowledge_off) return KILN_ERR_UNAVAILABLE;  // kiln.knowledge: no world / map not loaded / changes off
            if (id >= 900000) return KILN_ERR_NOT_FOUND;
            if (!revoke && value == 0 && of(u)->know_counters.count(id)) return KILN_ERR_INVALID_ARGUMENT;
            if (of(u)->know_flag_ids.count(id) && value != KILN_KNOW_ALL && value > 31) return KILN_ERR_INVALID_ARGUMENT;
            *req = of(u)->next++;
            KReq k{*req, e, id, revoke, 0, value, {}};
            of(u)->kreqs.push_back(k);
            return KILN_OK;
        };
        b.knowledge_done = [](void* u, uint64_t req, std::string* why) -> int {
            for (auto& k : of(u)->kreqs)
                if (k.id == req) {
                    if (k.state == 2) *why = k.why;
                    return k.state;
                }
            return 2;
        };
        b.rules_get = [](void* u, KilnEntity e, KilnRulesPlayer* out) -> KilnResult {
            auto it = of(u)->players.find(e);
            if (it == of(u)->players.end()) return KILN_ERR_NOT_FOUND;
            *out = it->second.rules;
            return KILN_OK;
        };
        b.rules_set = [](void* u, KilnEntity e, const KilnRulesPlayer& r) -> KilnResult {
            auto it = of(u)->players.find(e);
            if (it == of(u)->players.end()) return KILN_ERR_NOT_FOUND;
            it->second.rules = r;
            ++of(u)->rules_sets;
            return KILN_OK;
        };
        b.step = [](void* u) { return of(u)->step; };
        b.session_stamp = [](void* u, KilnEntity e, uint64_t* out) {
            auto it = of(u)->players.find(e);
            if (it == of(u)->players.end() || !it->second.stamp) return false;
            *out = it->second.stamp;
            return true;
        };
        b.combat_get = [](void* u, KilnEntity e, uint32_t attr, int32_t* out) -> KilnResult {
            if (!of(u)->cr || attr != KILN_ATTR_HEALTH) return KILN_ERR_UNAVAILABLE;
            std::lock_guard l(of(u)->cr->mu);
            auto it = of(u)->cr->ents.find(e);
            if (it == of(u)->cr->ents.end()) return KILN_ERR_NOT_FOUND;
            *out = static_cast<int32_t>(it->second.health);
            return KILN_OK;
        };
        b.combat_set = [](void* u, KilnEntity e, uint32_t attr, int32_t v) -> KilnResult {
            if (!of(u)->cr || attr != KILN_ATTR_HEALTH) return KILN_ERR_UNAVAILABLE;
            std::lock_guard l(of(u)->cr->mu);
            auto& ent = of(u)->cr->ents[e];
            ent.health = std::clamp<int64_t>(v, 0, ent.health_max);  // kiln.combat keeps health within 0..max
            return KILN_OK;
        };
        // kiln.world's generation of an entity (a creatureState key's b)
        b.generation = [](void* u, KilnEntity e, uint32_t* out) {
            if (!of(u)->cr) return false;
            std::lock_guard l(of(u)->cr->mu);
            auto it = of(u)->cr->ents.find(e);
            if (it == of(u)->cr->ents.end()) return false;
            *out = it->second.gen;
            return true;
        };
        return b;
    }
    // the game's step: kiln.progression's program runs the queue, its results come back (callbacks), knowledge applies
    void run() {
        auto q = std::move(queue);
        queue.clear();
        for (auto& r : q) {
            KilnProgressionResult res{};
            res.size = sizeof res;
            res.op = r.rq.op;
            res.entity = r.rq.entity;
            res.status = KILN_OK;
            auto it = players.find(r.rq.entity);
            if (it == players.end()) {  // kiln.progression's Pre: a request whose player left is finished NOT_FOUND
                res.status = KILN_ERR_NOT_FOUND;
                std::snprintf(res.reason, sizeof res.reason, "the player left before the change");
                if (r.rq.callback) r.rq.callback(&res, r.rq.user);
                continue;
            }
            Player& p = it->second;
            res.before.level = static_cast<uint32_t>(p.level);
            res.before.nodes = static_cast<uint32_t>(p.nodes.size());
            switch (r.rq.op) {
                case KILN_PROG_OP_SET_LEVEL: p.level = std::min(r.rq.value, level_cap), p.experience = 0; break;
                case KILN_PROG_OP_SET_EXPERIENCE: p.experience = r.rq.value; break;
                case KILN_PROG_OP_ADD_EXPERIENCE: p.experience += r.rq.value; break;
                case KILN_PROG_OP_UNLOCK:
                    if (r.rq.node == refuse_node) {
                        res.status = KILN_ERR_INVALID_ARGUMENT;
                        std::snprintf(res.reason, sizeof res.reason, "not linked");
                    } else if (p.nodes.count(r.rq.node)) {  // apply_skill: "already unlocked"
                        res.status = KILN_ERR_INVALID_ARGUMENT;
                        std::snprintf(res.reason, sizeof res.reason, "already unlocked");
                    } else {
                        p.nodes.insert(r.rq.node);
                        res.applied = 1;
                    }
                    break;
                case KILN_PROG_OP_LOCK:
                    if (!p.nodes.erase(r.rq.node)) {  // apply_skill: "not unlocked"
                        res.status = KILN_ERR_INVALID_ARGUMENT;
                        std::snprintf(res.reason, sizeof res.reason, "not unlocked");
                    } else {
                        res.applied = 1;
                    }
                    break;
                case KILN_PROG_OP_RESPEC: res.applied = static_cast<uint32_t>(p.nodes.size()), p.nodes.clear(); break;
                case KILN_PROG_OP_GIVE_POINTS: {  // apply_points: as many as the game has unowned rewards for
                    const uint32_t n = std::min(r.rq.value, points_left);
                    points_left -= n, points_given += static_cast<int32_t>(n), res.applied = n;
                    if (n == 0) {
                        res.status = KILN_ERR_UNAVAILABLE;
                        std::snprintf(res.reason, sizeof res.reason, "no unowned skill-point reward fits the remaining amount");
                    } else if (n < r.rq.value) {
                        std::snprintf(res.reason, sizeof res.reason, "only %u of %u: no unowned skill-point reward fits the remaining amount", n,
                                      r.rq.value);
                    }
                    break;
                }
            }
            res.after.level = static_cast<uint32_t>(p.level);
            res.after.experience = static_cast<uint32_t>(p.experience);
            res.after.nodes = static_cast<uint32_t>(p.nodes.size());
            res.after.points_available = static_cast<int32_t>(p.level - 1) + points_given - static_cast<int32_t>(p.nodes.size());
            if (r.rq.callback) r.rq.callback(&res, r.rq.user);
        }
        for (auto& k : kreqs)
            if (k.state == 0) {
                auto it = players.find(k.e);
                if (it == players.end()) {  // kiln.knowledge: the player's block is gone
                    k.state = 2, k.why = "player " + std::to_string(k.e) + " left";
                    continue;
                }
                if (know_refused.count(k.knowledge)) {
                    k.state = 2, k.why = "the game's apply refused it";
                    continue;
                }
                Player& p = it->second;
                if (know_flag_ids.count(k.knowledge)) {
                    uint32_t& bits = p.flag_bits[k.knowledge];
                    if (!k.revoke) bits |= 1u << k.value;
                    else bits = k.value == KILN_KNOW_ALL ? 0 : bits & ~(1u << k.value);
                    bits ? (void)p.knowledge.insert(k.knowledge) : (void)p.knowledge.erase(k.knowledge);
                } else {
                    k.revoke ? (void)p.knowledge.erase(k.knowledge) : (void)p.knowledge.insert(k.knowledge);
                }
                k.state = 1;
            }
        ++step;
    }
    // kiln.progression's session_end: every request still queued finishes NOT_FOUND "the world closed" (before the binder's)
    void close() {
        auto q = std::move(queue);
        queue.clear();
        for (auto& r : q) {
            KilnProgressionResult res{};
            res.size = sizeof res, res.op = r.rq.op, res.entity = r.rq.entity, res.status = KILN_ERR_NOT_FOUND;
            std::snprintf(res.reason, sizeof res.reason, "the world closed");
            if (r.rq.callback) r.rq.callback(&res, r.rq.user);
        }
    }
};

ActionStore* g_store = nullptr;
const KilnGateActionsInternalApi kActions = {
    {sizeof(KilnGateActionsInternalApi), KILN_GATE_ACTIONS_INTERNAL_VERSION},
    sizeof(KilnGateActionDesc),
    sizeof(KilnGateActionRecord),
    [](KilnOwner s, const KilnGateKindDesc* k, uint32_t f, const KilnGateActionDesc* a, uint32_t n) -> KilnResult {
        return g_store->register_actions(s, k, f, a, n);
    },
    [](const KilnGateActionRecord* r) -> KilnResult { return g_store->record(r); },
};

// the in-core table over the test's Gate (what kiln-players gets from kiln.internal.gate)
Gate* g_gate = nullptr;
KilnGateKindDesc g_players{};  // the playerState kind as the binder registered it (its answers, asked directly)
uint32_t g_players_first = 0;
KilnGateInternalApi internal_table() {
    KilnGateInternalApi t{};
    t.header = {sizeof(KilnGateInternalApi), KILN_GATE_INTERNAL_VERSION};
    t.kind_desc_size = sizeof(KilnGateKindDesc);
    t.bind_write_size = sizeof(KilnGateBindWrite);
    t.register_kind = [](KilnOwner s, const KilnGateKindDesc* d, uint32_t* k, uint32_t* f) {
        const KilnResult rc = g_gate->register_kind(s, d, k, f);
        if (rc == KILN_OK && std::string_view(d->registry.ptr, d->registry.len) == "playerState") g_players = *d, g_players_first = *f;
        return rc;
    };
    t.unregister_kind = [](KilnOwner s, uint32_t k) { return g_gate->unregister_kind(s, k); };
    t.note = [](KilnOwner o, uint32_t f, const KilnGateKey* k, const KilnContentValue* b, const KilnContentValue* a, uint32_t kind, KilnStr s) {
        return g_gate->note(o, f, k, b, a, kind, s);
    };
    t.foreign = [](uint32_t f, const KilnGateKey* k, const KilnContentValue* n, KilnStr w) { return g_gate->foreign(f, k, n, w); };
    t.owner_info = [](KilnOwner o, KilnGateOwnerInfo* out) { return g_gate->owner_info(o, out); };
    t.complete = [](uint64_t tk, const KilnGateResult* r) { return g_gate->complete(tk, r); };
    t.run_holds = [](uint32_t k, uint64_t s) { return g_gate->run_holds(k, s); };
    t.set_mod_order = [](KilnStr j) { return g_gate->set_mod_order(j); };
    t.set_mapping = [](uint32_t f, uint32_t m, KilnStr r) { return g_gate->set_mapping(f, m, r); };
    t.register_raw = [](KilnOwner s, const KilnGateRawBackend* b) { return g_gate->register_raw(s, b); };
    t.register_frame = [](KilnOwner s, const KilnGateFrameBackend* b) { return g_gate->register_frame(s, b); };
    t.mod_reload = [](KilnStr m, uint32_t p) { return g_gate->mod_reload(m, p); };
    t.register_alias = [](KilnOwner s, uint32_t f, KilnStr t2, KilnGateAliasKeyFn m, void* u) { return g_gate->register_alias(s, f, t2, m, u); };
    t.register_claim = [](KilnOwner s, KilnStr c, uint32_t f, KilnGateAliasKeyFn m, void* u) { return g_gate->register_claim(s, c, f, m, u); };
    return t;
}

const uint8_t kId1[16] = {0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0a, 0x0b, 0x0c, 0x0d, 0x0e, 0x0f};
const char* kText1 = "c:0110000100abcdef.0302010005040706" "08090a0b0c0d0e0f";

struct Fixture {
    Core core;
    std::unique_ptr<Gate> g;
    std::unique_ptr<ActionStore> store;
    KilnGateInternalApi table{};
    Game game;
    Creatures cr;  // creatureState (G7's lane): the target of the creature aliases
    KilnOwner svc = 0, combat = 0;
    uint64_t step = 0;
    // lab_mapped false: the fields and actions keep the schema's own state (unproven: the Gate refuses their writes and calls)
    explicit Fixture(bool creatures = true, bool lab_mapped = true) {
        core.world_thread[0] = core.world_thread[1] = core.world_thread[2] = std::this_thread::get_id();
        g = std::make_unique<Gate>(core.env(), kiln::gate::Config());
        core.gate = g.get();
        g_gate = g.get();
        kiln::gate::ActionsEnv env;
        env.user = this;
        env.owner_label = [](void* u, KilnOwner o) {
            KilnGateOwnerInfo info{};
            info.size = sizeof info;
            const KilnResult rc = static_cast<Fixture*>(u)->g->owner_info(o, &info);
            return rc == KILN_OK || rc == KILN_ERR_REVOKED ? std::string(info.label) : std::string();
        };
        env.field_by_name = [](void* u, std::string_view r, std::string_view f) { return static_cast<Fixture*>(u)->g->field_by_name(r, f); };
        env.now_us = [](void*) -> uint64_t { return 1000; };
        env.log = [](void*, int, const char*) {};
        store = std::make_unique<ActionStore>(env);
        g_store = store.get();
        table = internal_table();
        svc = core.make("service:kiln-players");
        combat = core.make("service:kiln-combat");
        if (creatures) {
            // creatureState as the alias needs it: "e:<id>" names the entity alive now (Kiln.Gate's GateKey.Of(EntityId))
            cr.build();
            cr.kind.resolve_key = [](void*, KilnStr t, KilnGateKey* out) -> KilnResult {
                unsigned long long a = 0, b = 1;
                const std::string s(t.ptr, t.len);
                if (std::sscanf(s.c_str(), "e:%llu.%llu", &a, &b) < 1) return KILN_ERR_NOT_FOUND;
                *out = KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, a, b};
                return KILN_OK;
            };
            g->register_kind(combat, &cr.kind, &cr.kind_id, &cr.first);
            cr.spawn(1);
        }
        Player p;
        gp::words_of(kId1, &p.a, &p.b);
        p.account = 0x0110000100abcdefull;
        p.rules.size = sizeof(KilnRulesPlayer);
        p.rules.build_cost = 1, p.rules.build_refund = 1, p.rules.dig_damage = 1;
        game.players[1] = p;
        game.cr = &cr;
        std::string why;
        check(gp::start(&table, &kActions, svc, game.backend(), &why), "the binder registers playerState (" + why + ")");
        // the schema ships the fields unproven until the lab: the test proves the binder's mapping
        for (const char* n : {"level", "experience", "nodes", "knowledge", "rules.flight", "rules.buildCost", "addExperience", "unlock",
                              "grantKnowledge", "respec", "giveSkillPoints", "lock", "revokeKnowledge"})
            if (lab_mapped) g->set_mapping(gp::field(n), KILN_REGISTRY_MAPPED, ks(""));
    }
    // A ticket's result as the tests see it. The Gate keeps a final result for two public reads (Gate::result), and these
    // checks read it more often (once in the condition, again for the message), so a final answer is kept here after the first
    std::map<uint64_t, KilnGateResult> finals;
    KilnGateResult out(uint64_t t) {
        if (const auto it = finals.find(t); it != finals.end()) return it->second;
        const KilnGateResult r = res(*g, t);
        if (r.outcome == KILN_GATE_APPLIED || r.outcome == KILN_GATE_CLAMPED || r.outcome == KILN_GATE_REFUSED || r.outcome == KILN_GATE_DROPPED)
            finals[t] = r;
        return r;
    }
    std::string receipt(uint64_t t) {
        char buf[512] = {};
        size_t len = 0;
        return store->receipt_json(t, buf, sizeof buf, &len) == KILN_OK ? std::string(buf, len) : "<none>";
    }
    ~Fixture() { gp::stop(); }
    void turn() { g->turn(KILN_WORLD_SERVER, ++step); }
    void tick() {  // a server step: the Gate's turn, then the game's step, then the binder's pump (next Pre)
        turn();
        game.run();
        gp::pump();
    }
    KilnOwner mod(const std::string& id) { return core.make("mod:" + id); }
    uint64_t put(KilnOwner o, const std::string& ref, KilnContentValue v, const char* json = nullptr) {
        KilnGateWrite w = wr(0, KilnGateKey{}, v);
        w.ref = ks(ref);
        if (json) w.json = ks(json);
        uint64_t t = 0;
        return g->write(o, &w, &t) == KILN_OK ? t : 0;
    }
    uint64_t act(KilnOwner o, const std::string& ref, const std::string& args) {
        KilnGateWrite w = wr(0, KilnGateKey{}, KilnContentValue{}, KILN_GATE_OP_SET, KILN_GATE_ACTION);
        w.ref = ks(ref);
        w.json = ks(args);
        uint64_t t = 0;
        return g->write(o, &w, &t) == KILN_OK ? t : 0;
    }
    std::string json_of(const std::string& ref) {
        char buf[512] = {};
        size_t len = 0;
        return g->read_json(svc, ks(ref), buf, sizeof buf, &len) == KILN_OK ? std::string(buf, len) : "<err>";
    }
    std::string records() {
        size_t len = 0;
        store->records_json(nullptr, 0, &len);
        std::string s(len + 1, '\0');
        store->records_json(s.data(), s.size(), &len);
        s.resize(len);
        return s;
    }
};

std::string ref(const char* field) { return std::string("playerState[") + kText1 + "]." + field; }

void test_keys() {
    check(gp::guid_n(kId1) == "0302010005040706" "08090a0b0c0d0e0f", "a GUID's text is .NET's Guid N (Data1-3 little endian)");
    gp::CharKey k;
    check(gp::parse_char(std::string(kText1).substr(2), &k) && k.account == 0x0110000100abcdefull, "Kiln.Saves' CharacterKey text parses");
    uint64_t a = 0, b = 0;
    gp::words_of(kId1, &a, &b);
    check(k.a == a && k.b == b, "the key words are the GUID's two little-endian halves (G1b)");
    check(gp::format_char(k.a, k.b, k.account) == kText1, "and format back to the same text");
    check(gp::parse_char("00000000deadbeef.account", &k) && k.a == 0xdeadbeefull && k.b == 0, "an account-only key: (account, 0)");
    check(gp::format_char(0xdeadbeefull, 0, 0) == "c:00000000deadbeef.account", "an account-only key's text");
    check(gp::parse_char("0000000000000007.42", &k) && k.a == 7 && k.b == 42, "Kiln.Gate's GateKey.Character(a, b) text: the words as they are");
    check(!gp::parse_char("zz.account", &k) && !gp::parse_char("0000000000000000.account", &k) && !gp::parse_char("nodot", &k) &&
              !gp::parse_char("1.0123456789abcdef0123456789abcdeg", &k),
          "malformed keys are refused");
    uint8_t back[16];
    gp::id_of(a, b, back);
    check(std::memcmp(back, kId1, 16) == 0, "words and bytes round trip");
    std::vector<uint32_t> add, rem;
    std::string why;
    check(gp::list_op("[1,2,3]", {2, 9}, &add, &rem, &why) && add == std::vector<uint32_t>{1, 3} && rem == std::vector<uint32_t>{9},
          "a list write is the list it must be: add 1, 3; remove 9");
    check(gp::list_op(R"({"add":[4,2],"remove":[9,7]})", {2, 9}, &add, &rem, &why) && add == std::vector<uint32_t>{4} &&
              rem == std::vector<uint32_t>{9},
          "add / remove ops: only what changes");
    check(!gp::list_op(R"({"put":[1]})", {}, &add, &rem, &why) && has(why, "gate:range"), "an unknown list op: gate:range");
    check(!gp::list_op("[0]", {}, &add, &rem, &why), "id 0 is refused");
}

void test_values() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    KilnGateField fd{};
    fd.size = sizeof fd;
    KilnGateKey key{};
    check(f.g->resolve(ks(ref("level")), &fd, &key) == KILN_OK && key.kind == KILN_GATE_KEY_CHARACTER && key.a == f.game.players[1].a,
          "playerState[c:<account>.<guid>].level resolves to the character's key");
    check(has(journal(*f.g, ref("level")), std::string("\"ref\":\"") + ref("level") + "\""), "the journal's ref is the key's own text (c:<account>.<guid>)");
    KilnContentValue v{};
    check(f.g->read(m, fd.id, &key, &v) == KILN_OK && v.i == 5, "a read on the world thread: the character's level (5)");
    // a once write: kiln.progression's request, PENDING, then the game's step answers it
    const uint64_t t = f.put(m, ref("level"), vi(20));
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_PENDING && f.game.submits == 1, "a level write is a kiln.progression request: PENDING");
    f.game.run();
    const KilnGateResult r = res(*f.g, t);
    check(r.outcome == KILN_GATE_APPLIED && r.after.i == 20 && f.game.players[1].level == 20, "the game's step ran it: APPLIED, level 20");
    // a min hold: the game lowers it, the turn puts it back once (a request in flight is not sent again)
    KilnGateHold h = hd(0, KilnGateKey{}, KILN_GATE_MIN, vi(15));
    const std::string lr = ref("level");
    h.ref = ks(lr);
    KilnHandle hh = 0;
    check(f.g->hold(m, &h, &hh, nullptr) == KILN_OK && hh, "a min hold of the level");
    f.tick();
    f.game.players[1].level = 3;  // the game (an admin command) lowers it
    const int before = f.game.submits;
    f.turn();
    f.turn();  // the request is still on its way: not sent again
    check(f.game.submits == before + 1, "the hold sends one request while it is on its way (" + std::to_string(f.game.submits - before) + ")");
    f.game.run();
    check(f.game.players[1].level == 15, "the min hold put the level back (15)");
    check(has(journal(*f.g, ref("level")), "\"game\""), "the game's own change is in the journal (coalesced)");
    // a key whose character is not in game
    f.game.players.erase(1);
    const uint64_t ta = f.put(m, ref("level"), vi(30));
    f.turn();
    const KilnGateResult ra = res(*f.g, ta);
    check((ra.outcome == KILN_GATE_DROPPED || ra.outcome == KILN_GATE_REFUSED) && (has(ra.reason, "gate:stale_key") || has(ra.reason, "gate:no_key")),
          std::string("a character not in game: not written (") + ra.reason + ")");
}

void test_lists_and_revert() {
    Fixture f;
    const KilnOwner a = f.mod("a"), b = f.mod("b");
    f.game.players[1].nodes = {5};
    const uint64_t ta = f.put(a, ref("nodes"), KilnContentValue{}, R"({"add":[11,12]})");
    const uint64_t tb = f.put(b, ref("nodes"), KilnContentValue{}, R"({"add":[13]})");
    f.tick();
    check(res(*f.g, ta).outcome == KILN_GATE_APPLIED && res(*f.g, tb).outcome == KILN_GATE_APPLIED, "two owners' unlocks: APPLIED when the game ran them");
    check(f.json_of(ref("nodes")) == "[5,11,12,13]", "the nodes list reads [5,11,12,13]: " + f.json_of(ref("nodes")));
    // a refused unlock refuses the ticket with the game's reason
    f.game.refuse_node = 99;
    const uint64_t tr = f.put(a, ref("nodes"), KilnContentValue{}, R"({"add":[99]})");
    f.tick();
    const KilnGateResult rr = res(*f.g, tr);
    check(rr.outcome == KILN_GATE_REFUSED && has(rr.reason, "not linked"), std::string("the game's refusal reaches the ticket: ") + rr.reason);
    // mod a goes: its own unlocks are put back, b's and the game's stay
    f.core.revoke(a);
    f.tick();
    f.tick();
    f.tick();
    check(f.json_of(ref("nodes")) == "[5,13]", "a's removal locks a's own nodes only: " + f.json_of(ref("nodes")));
    // knowledge: grant through kiln.knowledge, polled until done
    const uint64_t tk = f.put(b, ref("knowledge"), KilnContentValue{}, R"({"add":[700]})");
    f.turn();
    check(res(*f.g, tk).outcome == KILN_GATE_PENDING, "a knowledge grant is PENDING until kiln.knowledge ran it");
    f.game.run();
    gp::pump();
    check(res(*f.g, tk).outcome == KILN_GATE_APPLIED && f.json_of(ref("knowledge")) == "[700]", "then APPLIED: [700]");
    const KilnGateResult rk = res(*f.g, f.put(b, ref("knowledge"), KilnContentValue{}, R"({"add":[900001]})"));
    (void)rk;
}

void test_rules_and_actions() {
    Fixture f;
    const KilnOwner m = f.mod("m"), old = f.mod("old");
    const uint64_t t = f.put(m, ref("rules.flight"), vb(true));
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_APPLIED && (f.game.players[1].rules.flags & KILN_RULES_CHARACTER_FLIGHT), "a rule is set at once (flight)");
    // a pin: another writer (Kiln.Rules' own recompute) clears it, the next turn sets it again
    KilnGateHold h = hd(0, KilnGateKey{}, KILN_GATE_PIN, vb(true));
    const std::string r = ref("rules.flight");
    h.ref = ks(r);
    KilnHandle hh = 0;
    f.g->hold(m, &h, &hh, nullptr);
    f.turn();
    f.game.players[1].rules.flags = 0;
    f.turn();
    check((f.game.players[1].rules.flags & KILN_RULES_CHARACTER_FLIGHT) != 0, "the pinned rule is set again after another writer cleared it");
    // the old kiln.rules set of a mod: note()d per changed rule
    KilnRulesPlayer b4 = f.game.players[1].rules, aft = b4;
    aft.build_cost = 0;
    gp::rules_set(old, 1, b4, aft);
    f.turn();
    check(has(journal(*f.g, ref("rules.buildCost")), "\"who\":\"old\""), "an old rules set is in the journal under its mod");
    // EMBER #12 (0.2.0-dev.32.2): the five more build-cursor waivers are playerState fields too, noted the same way
    {
        KilnRulesPlayer more = aft;
        more.flags |= KILN_RULES_IGNORE_TOO_FAR | KILN_RULES_IGNORE_OCCUPIED | KILN_RULES_IGNORE_SURFACE_ANGLE |
                      KILN_RULES_IGNORE_TERRAIN_MATERIAL | KILN_RULES_IGNORE_WATER;
        gp::rules_set(old, 1, aft, more);
        f.turn();
        for (const char* n : {"rules.ignoreTooFar", "rules.ignoreOccupied", "rules.ignoreSurfaceAngle", "rules.ignoreTerrainMaterial",
                              "rules.ignoreWater"})
            check(has(journal(*f.g, ref(n)), "\"who\":\"old\""), std::string("an old rules set's ") + n + " is in the journal under its mod");
        f.game.players[1].rules = aft;
    }
    // 0.2.0-dev.32.12: NoGlider is a playerState field too, noted the same way
    {
        KilnRulesPlayer ng = aft;
        ng.flags |= KILN_RULES_NO_GLIDER;
        gp::rules_set(old, 1, aft, ng);
        f.turn();
        check(has(journal(*f.g, ref("rules.noGlider")), "\"who\":\"old\""), "an old rules set's rules.noGlider is in the journal under its mod");
        f.game.players[1].rules = aft;
    }
    gp::rules_set(f.svc, 1, b4, aft);  // the binder's own (kiln-players') writes are not noted again
    // actions: addExperience PENDING then the receipt
    const uint64_t ta = f.act(m, ref("addExperience"), R"({"amount":40})");
    f.tick();
    check(res(*f.g, ta).outcome == KILN_GATE_APPLIED && f.game.players[1].experience == 50, "addExperience: APPLIED when the game ran it (10 + 40)");
    char buf[256] = {};
    size_t len = 0;
    check(f.store->receipt_json(ta, buf, sizeof buf, &len) == KILN_OK && has(std::string(buf, len), "\"experience\":50"),
          "its receipt says what the game did: " + std::string(buf, len));
    const uint64_t t0 = f.act(m, ref("addExperience"), R"({"amount":0})");
    f.turn();
    check(res(*f.g, t0).outcome == KILN_GATE_REFUSED, "an argument out of range: refused (gate:range)");
    // the old API: kiln.progression's request of a mod built before the Gate, noted
    KilnProgressionRequest rq{};
    rq.size = sizeof rq, rq.op = KILN_PROG_OP_UNLOCK, rq.entity = 1, rq.node = 77;
    KilnProgressionResult pr{};
    pr.size = sizeof pr, pr.status = KILN_OK;
    gp::progression_done(old, rq, pr);
    check(has(f.records(), "\"action\":\"playerState.unlock\",\"who\":\"old\"") && has(f.records(), "\"noted\":1"),
          "an old Progression.Unlock is a noted action under its mod");
    rq.op = KILN_PROG_OP_SET_LEVEL, rq.value = 9;
    pr.before.level = 5, pr.after.level = 9;
    f.game.players[1].level = 9;
    gp::progression_done(old, rq, pr);
    f.turn();
    check(has(journal(*f.g, ref("level")), "\"who\":\"old\""), "an old Progression.SetLevel is a journaled ONCE of its mod");
    // its removal reverts the level (compare-before-write: still 9) through a request
    f.core.revoke(old);
    f.tick();
    f.tick();
    f.tick();
    check(f.game.players[1].level == 5, "the old mod's removal put the level back (5): " + std::to_string(f.game.players[1].level));
}

void test_claim() {
    Fixture f;
    const KilnOwner a = f.mod("a"), b = f.mod("b");
    f.g->set_mod_order(ks(R"([{"mod":"a","gate":1},{"mod":"b","gate":1}])"));
    f.g->set_mapping(gp::field("health"), KILN_REGISTRY_MAPPED, ks(""));
    KilnGateHold h = hd(0, KilnGateKey{}, KILN_GATE_PIN, vi(400));
    const std::string r = ref("health");
    h.ref = ks(r);
    KilnHandle hh = 0;
    check(f.g->hold(a, &h, &hh, nullptr) == KILN_OK && hh, "a pin of playerState[c:..].health");
    KilnGateHold h2 = hd(0, KilnGateKey{}, KILN_GATE_MIN, vi(450));
    h2.ref = ks("creatureState[e:1.1].health");
    KilnHandle h2h = 0;
    f.g->hold(b, &h2, &h2h, nullptr);
    f.turn();
    check(f.cr.get(1).health == 450, "creatureState of the character's entity is the character's cell: one stack, pin 400 then min 450");
    check(journal(*f.g, "creatureState[e:1.1].health") == journal(*f.g, r) && has(journal(*f.g, r), "\"who\":\"b\""),
          "both refs' journal is the character cell's");
    f.g->release(b, h2h, 0);
    f.turn();
    check(f.cr.get(1).health == 400, "b released: a's pin stays (400)");
    // the character leaves: its key is AWAY (G1b d292de09): the hold is kept, unchecked, and saved
    Player was = f.game.players[1];
    f.game.players.erase(1);
    f.turn();
    f.turn();
    bool kept = false;
    f.g->for_each_record(KILN_WORLD_SERVER, true, [&](const kiln::gate::Record& rec) {
        kept |= rec.registry == "playerState" && rec.field_name == "health" && rec.hold;
    });
    check(kept, "a character that left: its pin is kept (AWAY) and in the saved records");
    // it rejoins on a new entity id: the hold applies there
    f.cr.spawn(4);
    f.cr.set_health(4, 90);
    f.game.players[4] = was;
    f.turn();
    check(f.cr.get(4).health == 400, "after a rejoin on entity 4 the character's pin applies there (400)");
    bool ply = false, cre = false;
    f.g->for_each_record(KILN_WORLD_SERVER, false, [&](const kiln::gate::Record& rec) {
        ply |= rec.registry == "playerState" && rec.field_name == "health";
        cre |= rec.registry == "creatureState";
    });
    check(ply && !cre, "the hold is saved by character (playerState), not by the old entity");
    // a creature that is no player keeps creatureState's own cell
    f.cr.spawn(3);
    const uint64_t t = f.put(a, "creatureState[e:3.1].health", vi(77));
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_APPLIED && f.cr.get(3).health == 77, "a creature that is no player: creatureState's own cell (77)");
    f.game.players.clear();
    const uint64_t t2 = f.put(a, ref("health"), vi(1));
    f.turn();
    const KilnGateResult r2 = res(*f.g, t2);
    check(r2.outcome != KILN_GATE_APPLIED, std::string("a character not in game: not written (") + r2.reason + ")");
}

// review of G8: playerState's creature values are creatureState's of the character's entity (the claim), so they answer as
// creatureState's binder does: a value the game keeps within its bounds is CLAMPED with the kept value (kiln.combat keeps
// health within 0..max), and a hold never revives a dead character (Q3: gate:dead; a mod's ONCE write may)
void test_creature_values_like_creature_state() {
    Fixture f;
    const KilnOwner a = f.mod("a");
    f.g->set_mapping(gp::field("health"), KILN_REGISTRY_MAPPED, ks(""));
    const KilnGateKey key{sizeof(KilnGateKey), KILN_GATE_KEY_CHARACTER, f.game.players[1].a, f.game.players[1].b};
    KilnGateBindWrite bw{};
    bw.size = sizeof bw, bw.bind = KILN_GATE_BIND_ONCE, bw.field = gp::field("health") - g_players_first, bw.op = KILN_GATE_OP_SET;
    bw.value = bw.hi = vi(900);
    KilnGateResult out{};
    out.size = sizeof out;
    g_players.write(g_players.user, &key, &bw, &out);
    check(out.outcome == KILN_GATE_CLAMPED && out.after.i == 500 && f.cr.get(1).health == 500,
          "health 900 past its maximum (500): CLAMPED with the kept value 500 (outcome " + std::to_string(out.outcome) + ", after " +
              std::to_string(out.after.i) + ")");
    KilnGateHold h = hd(0, KilnGateKey{}, KILN_GATE_MIN, vi(400));
    const std::string r = ref("health");
    h.ref = ks(r);
    KilnHandle hh = 0;
    f.g->hold(a, &h, &hh, nullptr);
    f.cr.set_health(1, 100);
    f.turn();
    check(f.cr.get(1).health == 400, "a min hold of the character's health (400)");
    f.cr.set_health(1, 0);  // the character died
    f.turn();
    f.turn();
    check(f.cr.get(1).health == 0, "Q3: the min hold does not revive the dead character (health " + std::to_string(f.cr.get(1).health) + ")");
    const uint64_t t = f.put(a, r, vi(300));
    f.turn();
    check(res(*f.g, t).outcome != KILN_GATE_REFUSED && f.cr.get(1).health == 400, "a mod's ONCE write may revive it (300, held at min 400)");
    f.g->release(a, hh, 0);
}

// review of G8: a creatureState ref of a player's entity with a generation is the character's only while that generation is
// the entity alive now; a ref of an earlier one (the slot's player before, a stale EntityRef) is creatureState's own stale key,
// never the character playing that entity id now
void test_claim_generation() {
    Fixture f;
    const KilnOwner a = f.mod("a");
    f.g->set_mapping(gp::field("health"), KILN_REGISTRY_MAPPED, ks(""));
    f.cr.set_health(1, 100);
    const uint64_t t = f.put(a, "creatureState[e:1.2].health", vi(300));  // entity 1 is generation 1 now
    f.turn();
    const KilnGateResult r = res(*f.g, t);
    check(f.cr.get(1).health == 100 && r.outcome != KILN_GATE_APPLIED,
          std::string("a stale generation's ref is not the character playing entity 1 now (") + r.reason + ")");
    const uint64_t t2 = f.put(a, "creatureState[e:1.1].health", vi(300));
    f.turn();
    check(res(*f.g, t2).outcome == KILN_GATE_APPLIED && f.cr.get(1).health == 300 && has(journal(*f.g, "creatureState[e:1.1].health"), "playerState[c:"),
          "the ref of the generation alive now is the character's cell (300)");
}

// fix-entityref-key (INT3b): GateKey.Of(EntityRef) of a player's entity sends the session's Kiln identity stamp (Kiln.Players
// StampOf, core/src/entity_stamp.h) in the key's b, not a kiln.world generation. The claim takes it while that session plays
// the entity (the character's cell: one stack with playerState); once the slot's next session plays it (the same entity id
// and generation), the old ref stays creatureState's own key, stale, never the new player's character
void test_claim_entity_ref() {
    namespace es = kiln::entitystamp;
    Fixture f;
    const KilnOwner a = f.mod("a");
    f.g->set_mapping(gp::field("health"), KILN_REGISTRY_MAPPED, ks(""));
    f.cr.set_health(1, 100);
    f.game.players[1].stamp = es::player(0x40, 120);  // slot 0, handle generation 1, joined at step 120
    const uint64_t s1 = f.game.players[1].stamp;
    const std::string old_ref = "creatureState[e:1." + std::to_string(s1) + "].health";
    KilnGateHold h = hd(0, KilnGateKey{}, KILN_GATE_MIN, vi(300));
    h.ref = ks(old_ref);
    KilnHandle hh = 0;
    check(f.g->hold(a, &h, &hh, nullptr) == KILN_OK && hh, "a min hold through the player's EntityRef (e:1.<session stamp>)");
    f.turn();
    check(f.cr.get(1).health == 300 && has(journal(*f.g, old_ref), "playerState[c:"),
          "the player's EntityRef is the character's cell: the hold applies (health " + std::to_string(f.cr.get(1).health) + ")");
    KilnGateWrite w = wr(f.cr.first, KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, 1, s1}, vi(350));  // the binary key
    uint64_t t = 0;
    f.g->write(a, &w, &t);
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_APPLIED && f.cr.get(1).health == 350,
          std::string("a write by handle through the same key applies there too (350, ") + res(*f.g, t).reason + ")");
    // the player left; another connection plays slot 0 now (entity 1, generation 1 again) with another character
    static const uint8_t kId2[16] = {0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18, 0x19, 0x1a, 0x1b, 0x1c, 0x1d, 0x1e, 0x1f};
    Player p2;
    gp::words_of(kId2, &p2.a, &p2.b);
    p2.account = 0x0110000100abcd00ull;
    p2.rules = f.game.players[1].rules;
    p2.stamp = es::player(0x80, 900);
    f.game.players[1] = p2;
    f.cr.set_health(1, 100);
    const uint64_t t2 = f.put(a, old_ref, vi(450));
    f.turn();
    const KilnGateResult r2 = res(*f.g, t2);
    check(r2.outcome == KILN_GATE_DROPPED && has(r2.reason, "gate:stale_key") && f.cr.get(1).health == 100,
          std::string("a reused slot's old ref is creatureState's own stale key: DROPPED, the new player untouched (") + r2.reason +
              ", health " + std::to_string(f.cr.get(1).health) + ")");
    const uint64_t t3 = f.put(a, "creatureState[e:1." + std::to_string(p2.stamp) + "].health", vi(260));
    f.turn();
    check(res(*f.g, t3).outcome == KILN_GATE_APPLIED && f.cr.get(1).health == 260 &&
              has(journal(*f.g, "creatureState[e:1." + std::to_string(p2.stamp) + "].health"), "playerState[c:"),
          "the new session's ref is the new character's cell (260)");
    // a stamp of another place (kiln.spawn's) on a player's entity is never the character's
    const uint64_t t4 = f.put(a, "creatureState[e:1." + std::to_string(es::spawn(true, 77, 0)) + "].health", vi(5));
    f.turn();
    check(res(*f.g, t4).outcome != KILN_GATE_APPLIED && f.cr.get(1).health == 260, "a kiln.spawn stamp on a player's entity is not claimed");
    f.g->release(a, hh, 0);
}

// review of G8: a request the game ran with another value than the one asked (SET_LEVEL keeps the level within the cap)
// completes CLAMPED with the kept value, not APPLIED
void test_completion_kept_value() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    f.game.level_cap = 45;
    const uint64_t t = f.put(m, ref("level"), vi(60));
    f.turn();
    f.game.run();
    const KilnGateResult r = res(*f.g, t);
    check(r.outcome == KILN_GATE_CLAMPED && r.after.i == 45 && f.game.players[1].level == 45,
          "level 60 past the cap (45): CLAMPED with the kept level 45 (outcome " + std::to_string(r.outcome) + ")");
}

// review of G8: a held level above the game's cap is not sent again while the game keeps the capped level: every SET_LEVEL
// request zeroes the experience into the level, so each re-send (the hold check sees 45, not 60) took the player's earned
// experience away, every step or two; the binder answers CLAMPED with the kept value instead
void test_hold_over_cap() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    f.game.level_cap = 45;
    KilnGateHold h = hd(0, KilnGateKey{}, KILN_GATE_PIN, vi(60));
    const std::string r = ref("level");
    h.ref = ks(r);
    KilnHandle hh = 0;
    f.g->hold(m, &h, &hh, nullptr);
    f.tick();
    check(f.game.players[1].level == 45, "a pin of level 60: the game keeps its cap (45)");
    f.game.players[1].experience = 30;  // the player earns experience
    const int before = f.game.submits;
    f.tick();
    f.tick();
    f.tick();
    check(f.game.submits == before && f.game.players[1].experience == 30,
          "the pin is not sent again while the game keeps 45 (" + std::to_string(f.game.submits - before) + " sent, experience " +
              std::to_string(f.game.players[1].experience) + ")");
    f.game.players[1].level = 40;  // the game (an admin command) lowers it: the pin applies again
    f.tick();
    check(f.game.players[1].level == 45, "a game change below the kept value is held again (45)");
    f.g->release(m, hh, 0);
}

// ---- v1-gate-players: the six unproven actions and the two list fields, through the Gate and the binder ----

// the action store's count row of (playerState.<action>, who) as it is now
bool count_row(const std::string& recs, const char* action, const char* who, int calls, int noted, int refused, int pending) {
    return has(recs, std::string("{\"action\":\"playerState.") + action + "\",\"who\":\"" + who + "\",\"calls\":" + std::to_string(calls) +
                         ",\"noted\":" + std::to_string(noted) + ",\"refused\":" + std::to_string(refused) +
                         ",\"pending\":" + std::to_string(pending) + ",");
}
size_t count_of(const std::string& hay, const std::string& needle) {
    size_t n = 0;
    for (size_t at = hay.find(needle); at != std::string::npos; at = hay.find(needle, at + 1)) ++n;
    return n;
}
// a separate read of an int field of the character (playerState's own read, not the action's answer)
int64_t read_int(Fixture& f, const char* field) {
    KilnGateField fd{};
    fd.size = sizeof fd;
    KilnGateKey key{};
    const std::string r = ref(field);
    if (f.g->resolve(ks(r), &fd, &key) != KILN_OK) return INT64_MIN;
    KilnContentValue v{};
    return f.g->read(f.svc, fd.id, &key, &v) == KILN_OK ? v.i : INT64_MIN;
}
std::string why_of(Fixture& f, uint64_t t) { return f.out(t).reason; }

// Each action a true success: PENDING at the Gate's turn with one request to the game's own service and nothing applied yet,
// APPLIED when the game's step ran it, its receipt what the game did, the effect seen by a separate read, one record per
// request under the asking mod (never noted again as an old API call)
void test_actions_true_success() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    f.game.players[1].level = 10, f.game.players[1].nodes = {5};
    const int64_t points0 = read_int(f, "skillPoints"), total0 = read_int(f, "skillPointsTotal");
    check(points0 == 8 && total0 == 9, "the character's points before: 8 of 9 (" + std::to_string(points0) + ")");

    int sub = f.game.submits;
    const uint64_t tg = f.act(m, ref("giveSkillPoints"), R"({"points":3})");
    f.turn();
    check(f.out(tg).outcome == KILN_GATE_PENDING && f.game.submits == sub + 1 && f.game.points_given == 0,
          "giveSkillPoints: PENDING at the turn, one kiln.progression request, nothing given yet");
    f.game.run();
    check(f.out(tg).outcome == KILN_GATE_APPLIED && f.game.points_given == 3 && has(f.receipt(tg), "\"given\":3"),
          "giveSkillPoints: APPLIED when the game ran it, receipt given 3: " + f.receipt(tg));
    check(read_int(f, "skillPoints") == points0 + 3 && read_int(f, "skillPointsTotal") == total0 + 3,
          "a separate read: 3 more skill points (" + std::to_string(read_int(f, "skillPoints")) + ")");

    sub = f.game.submits;
    const uint64_t tu = f.act(m, ref("unlock"), R"({"node":21})");
    f.turn();
    check(f.out(tu).outcome == KILN_GATE_PENDING && f.game.submits == sub + 1 && f.json_of(ref("nodes")) == "[5]",
          "unlock: PENDING, one request, the node not unlocked yet");
    f.game.run();
    check(f.out(tu).outcome == KILN_GATE_APPLIED && has(f.receipt(tu), "\"nodes\":2") && f.json_of(ref("nodes")) == "[5,21]",
          "unlock: APPLIED, receipt nodes 2, nodes read [5,21]: " + f.receipt(tu));

    const uint64_t tl = f.act(m, ref("lock"), R"({"node":21})");
    f.tick();
    check(f.out(tl).outcome == KILN_GATE_APPLIED && has(f.receipt(tl), "\"nodes\":1") && f.json_of(ref("nodes")) == "[5]",
          "lock: APPLIED, receipt nodes 1, nodes read [5]: " + f.receipt(tl));

    const uint64_t tr = f.act(m, ref("respec"), "{}");
    f.tick();
    check(f.out(tr).outcome == KILN_GATE_APPLIED && has(f.receipt(tr), "\"nodes\":0") && f.json_of(ref("nodes")) == "[]" &&
              read_int(f, "skillPoints") == read_int(f, "skillPointsTotal"),
          "respec: APPLIED, receipt nodes 0, nothing unlocked, every point back: " + f.receipt(tr));

    const size_t kq = f.game.kreqs.size();
    const uint64_t tk = f.act(m, ref("grantKnowledge"), R"({"id":700})");
    f.turn();
    f.game.run();
    check(f.out(tk).outcome == KILN_GATE_PENDING && f.game.kreqs.size() == kq + 1,
          "grantKnowledge: one kiln.knowledge request, PENDING until the binder saw it finish");
    gp::pump();
    check(f.out(tk).outcome == KILN_GATE_APPLIED && has(f.receipt(tk), "\"status\":\"done\"") && f.json_of(ref("knowledge")) == "[700]" &&
              !f.game.kreqs.back().revoke && f.game.kreqs.back().value == 1,
          "grantKnowledge: APPLIED, receipt done, knowledge read [700] (value 1 when left out)");

    const uint64_t tv = f.act(m, ref("revokeKnowledge"), R"({"id":700})");
    f.tick();
    check(f.out(tv).outcome == KILN_GATE_APPLIED && f.json_of(ref("knowledge")) == "[]" && f.game.kreqs.back().revoke,
          "revokeKnowledge: APPLIED, knowledge read []");

    const std::string recs = f.records();
    for (const char* a : {"giveSkillPoints", "unlock", "lock", "respec", "grantKnowledge", "revokeKnowledge"})
        check(count_row(recs, a, "m", 1, 0, 0, 0), std::string("one record of ") + a + " under m, answered, none noted again");
}

// Failures: the game's own refusals reach the ticket with their reason and change nothing; arguments the schema refuses never
// reach the game; kiln.knowledge's submit refusals name their cause; a partial skill-point give says what the game gave
void test_actions_refused() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    f.game.players[1].level = 10, f.game.players[1].nodes = {5};
    f.game.refuse_node = 99;
    const uint64_t tu = f.act(m, ref("unlock"), R"({"node":99})");
    f.tick();
    check(f.out(tu).outcome == KILN_GATE_REFUSED && has(why_of(f, tu), "gate:refused: not linked") && f.json_of(ref("nodes")) == "[5]" &&
              f.receipt(tu) == "<none>",
          "unlock the game refuses: REFUSED with its reason, nodes unchanged, no receipt (" + why_of(f, tu) + ")");
    const uint64_t tl = f.act(m, ref("lock"), R"({"node":42})");
    f.tick();
    check(f.out(tl).outcome == KILN_GATE_REFUSED && has(why_of(f, tl), "not unlocked") && f.json_of(ref("nodes")) == "[5]",
          "lock of a node the character does not have: REFUSED (" + why_of(f, tl) + ")");

    // the game had 2 of the 5 points asked: APPLIED with what it gave (the receipt said 1, the request count, before)
    const int64_t points0 = read_int(f, "skillPoints");
    f.game.points_left = 2;
    const uint64_t tp = f.act(m, ref("giveSkillPoints"), R"({"points":5})");
    f.tick();
    check(f.out(tp).outcome == KILN_GATE_APPLIED && has(f.receipt(tp), "\"given\":2") && read_int(f, "skillPoints") == points0 + 2,
          "giveSkillPoints 5 with 2 left: APPLIED, receipt given 2, 2 more points read: " + f.receipt(tp));
    const uint64_t tn = f.act(m, ref("giveSkillPoints"), R"({"points":1})");
    f.tick();
    check(f.out(tn).outcome == KILN_GATE_REFUSED && has(why_of(f, tn), "no unowned skill-point reward") && f.game.points_given == 2,
          "giveSkillPoints with none left: REFUSED, nothing given (" + why_of(f, tn) + ")");

    const int sub = f.game.submits;
    const size_t kq = f.game.kreqs.size();
    const std::pair<const char*, const char*> bad[] = {{"giveSkillPoints", R"({"points":0})"}, {"giveSkillPoints", R"({"points":1001})"},
                                                       {"unlock", R"({"node":0})"},           {"lock", "{}"},
                                                       {"respec", R"({"node":1})"},           {"grantKnowledge", R"({"value":1})"},
                                                       {"revokeKnowledge", R"({"id":1,"value":1})"}};
    for (const auto& [a, args] : bad) {
        const uint64_t t = f.act(m, ref(a), args);
        f.turn();
        check(f.out(t).outcome == KILN_GATE_REFUSED && has(why_of(f, t), "gate:range"),
              std::string(a) + " " + args + ": refused by the schema (" + why_of(f, t) + ")");
    }
    check(f.game.submits == sub && f.game.kreqs.size() == kq, "refused arguments never reached the game");

    f.game.know_counters = {710};
    const uint64_t k1 = f.act(m, ref("grantKnowledge"), R"({"id":900001})");
    const uint64_t k2 = f.act(m, ref("grantKnowledge"), R"({"id":710,"value":0})");
    f.turn();
    check(f.out(k1).outcome == KILN_GATE_REFUSED && has(why_of(f, k1), "gate:range: no knowledge entry 900001"),
          "grantKnowledge of no such entry: gate:range (" + why_of(f, k1) + ")");
    check(f.out(k2).outcome == KILN_GATE_REFUSED && has(why_of(f, k2), "gate:range: kiln.knowledge refused the value"),
          "grantKnowledge 0 of a Counter: kiln.knowledge's INVALID_ARGUMENT is gate:range, not gate:unmapped (" + why_of(f, k2) + ")");
    f.game.knowledge_off = true;
    const uint64_t k3 = f.act(m, ref("grantKnowledge"), R"({"id":711})");
    f.turn();
    f.game.knowledge_off = false;
    check(f.out(k3).outcome == KILN_GATE_REFUSED && has(why_of(f, k3), "gate:unmapped"), "kiln.knowledge unavailable: gate:unmapped");
    f.game.progression_off = true;
    const uint64_t k4 = f.act(m, ref("respec"), "{}");
    f.turn();
    f.game.progression_off = false;
    check(f.out(k4).outcome == KILN_GATE_REFUSED && has(why_of(f, k4), "gate:unmapped"), "kiln.progression's changes off: gate:unmapped");
    check(f.game.kreqs.size() == kq && f.game.submits == sub, "submit refusals sent nothing");

    f.game.know_refused = {720};
    const uint64_t k5 = f.act(m, ref("grantKnowledge"), R"({"id":720})");
    f.tick();
    check(f.out(k5).outcome == KILN_GATE_REFUSED && has(why_of(f, k5), "gate:refused: the game's apply refused it") &&
              f.json_of(ref("knowledge")) == "[]",
          "grantKnowledge the game's apply refuses: REFUSED with its reason, nothing known (" + why_of(f, k5) + ")");
    check(!has(f.records(), "\"pending\":1"), "no record stays pending");
}

// grantKnowledge passes its value as asked (left out: 1), as Knowledge.Grant(id, value) does (a Flags entry's flag 0 is flag
// 0; the live backend made an explicit 0 into 1 before). revokeKnowledge and a knowledge list's remove take the whole entry
// (KILN_KNOW_ALL), as Knowledge.Revoke(id) does (the live backend revoked flag 0 only before: a Flags entry stayed known)
void test_knowledge_values() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    f.game.know_flag_ids = {730};
    const uint64_t t0 = f.act(m, ref("grantKnowledge"), R"({"id":730,"value":0})");
    f.tick();
    check(f.out(t0).outcome == KILN_GATE_APPLIED && f.game.kreqs.back().value == 0 && f.game.players[1].flag_bits[730] == 1u,
          "grantKnowledge value 0 of a Flags entry: kiln.knowledge gets 0 (flag 0)");
    const uint64_t t3 = f.act(m, ref("grantKnowledge"), R"({"id":730,"value":3})");
    f.tick();
    check(f.out(t3).outcome == KILN_GATE_APPLIED && f.game.players[1].flag_bits[730] == 9u && f.json_of(ref("knowledge")) == "[730]",
          "and value 3: flag 3 too");
    const uint64_t tr = f.act(m, ref("revokeKnowledge"), R"({"id":730})");
    f.tick();
    check(f.out(tr).outcome == KILN_GATE_APPLIED && f.game.kreqs.back().value == KILN_KNOW_ALL && f.game.players[1].flag_bits[730] == 0u &&
              f.json_of(ref("knowledge")) == "[]",
          "revokeKnowledge: the whole entry (KILN_KNOW_ALL), no flag left, not known");
    f.game.players[1].flag_bits[730] = 6u;
    f.game.players[1].knowledge.insert(730);
    const uint64_t tl = f.put(m, ref("knowledge"), KilnContentValue{}, R"({"remove":[730]})");
    f.tick();
    check(f.out(tl).outcome == KILN_GATE_APPLIED && f.game.kreqs.back().revoke && f.game.kreqs.back().value == KILN_KNOW_ALL &&
              f.json_of(ref("knowledge")) == "[]",
          "a knowledge list's remove: the whole entry too");
    const uint64_t ta = f.put(m, ref("knowledge"), KilnContentValue{}, R"({"add":[731]})");
    f.tick();
    check(f.out(ta).outcome == KILN_GATE_APPLIED && !f.game.kreqs.back().revoke && f.game.kreqs.back().value == 1 &&
              f.json_of(ref("knowledge")) == "[731]",
          "a knowledge list's add: a grant of 1 (Knowledge.Grant(id))");
}

// An owner's list layer holds only what the game applied for it. A refused unlock or grant was its layer before, so the
// owner's removal later locked or revoked the same id after the player had unlocked or learnt it themselves
void test_list_layer_only_applied() {
    Fixture f;
    const KilnOwner a = f.mod("a"), b = f.mod("b");
    f.game.players[1].nodes = {5};
    f.game.refuse_node = 99;
    const uint64_t t = f.put(a, ref("nodes"), KilnContentValue{}, R"({"add":[99]})");
    f.game.know_refused = {800};
    const uint64_t tk = f.put(a, ref("knowledge"), KilnContentValue{}, R"({"add":[800]})");
    f.tick();
    check(f.out(t).outcome == KILN_GATE_REFUSED && f.out(tk).outcome == KILN_GATE_REFUSED, "a's unlock of 99 and grant of 800: refused by the game");
    f.game.refuse_node = 0, f.game.know_refused.clear();
    f.game.players[1].nodes.insert(99);        // the player unlocks 99 themselves later
    f.game.players[1].knowledge.insert(800);   // and learns 800
    const uint64_t tb = f.put(b, ref("nodes"), KilnContentValue{}, "[11,99]");  // lock the player's 5, unlock 11
    f.tick();
    check(f.out(tb).outcome == KILN_GATE_APPLIED && f.json_of(ref("nodes")) == "[11,99]", "b's list [11,99]: 5 locked, 11 unlocked");
    f.core.revoke(a);
    f.tick();
    f.tick();
    f.tick();
    check(f.json_of(ref("nodes")) == "[11,99]" && f.json_of(ref("knowledge")) == "[800]",
          "a's removal takes nothing: none of its changes applied (99 and 800 stay the player's): " + f.json_of(ref("nodes")) + " " +
              f.json_of(ref("knowledge")));
    f.core.revoke(b);
    f.tick();
    f.tick();
    f.tick();
    check(f.json_of(ref("nodes")) == "[5,99]", "b's removal puts back both its applied changes (11 locked, 5 unlocked): " + f.json_of(ref("nodes")));
}

// Stale and teardown: a character that leaves before the game's step gets nothing applied (its requests finish refused with
// the services' reasons) and its key re-targets after a rejoin; the session's end answers every ticket once (kiln.progression
// its own, the binder its knowledge polls), the actions' records too, and forgets the session's layers
void test_stale_and_teardown() {
    {
        Fixture f;
        const KilnOwner m = f.mod("m");
        const Player was = f.game.players[1];
        const uint64_t tu = f.act(m, ref("unlock"), R"({"node":21})");
        const uint64_t tg = f.act(m, ref("grantKnowledge"), R"({"id":700})");
        f.turn();
        check(f.out(tu).outcome == KILN_GATE_PENDING && f.out(tg).outcome == KILN_GATE_PENDING, "unlock and grantKnowledge PENDING");
        f.game.players.erase(1);  // the character leaves before the game's step
        f.game.run();
        gp::pump();
        check(f.out(tu).outcome == KILN_GATE_REFUSED && has(why_of(f, tu), "the player left before the change") && f.receipt(tu) == "<none>",
              "a request whose character left: REFUSED (" + why_of(f, tu) + ")");
        check(f.out(tg).outcome == KILN_GATE_REFUSED && has(why_of(f, tg), "player 1 left"), "and its knowledge request (" + why_of(f, tg) + ")");
        f.game.players[4] = was;  // it rejoins on entity 4
        check(f.game.players[4].nodes.empty() && f.game.players[4].knowledge.empty(), "nothing of the stale requests applied anywhere");
        const uint64_t t2 = f.act(m, ref("unlock"), R"({"node":21})");
        f.tick();
        check(f.out(t2).outcome == KILN_GATE_APPLIED && f.game.players[4].nodes == std::set<uint32_t>{21},
              "after the rejoin the same key's unlock applies on entity 4");
        check(!has(f.records(), "\"pending\":1"), "no record stays pending");
    }
    {
        Fixture f;
        const KilnOwner m = f.mod("m");
        const uint64_t tu = f.act(m, ref("unlock"), R"({"node":21})");
        const uint64_t tg = f.act(m, ref("grantKnowledge"), R"({"id":700})");
        const uint64_t tn = f.put(m, ref("nodes"), KilnContentValue{}, R"({"add":[22]})");
        const uint64_t tk = f.put(m, ref("knowledge"), KilnContentValue{}, R"({"add":[701,702]})");
        f.turn();
        check(f.out(tu).outcome == KILN_GATE_PENDING && f.out(tg).outcome == KILN_GATE_PENDING && f.out(tn).outcome == KILN_GATE_PENDING &&
                  f.out(tk).outcome == KILN_GATE_PENDING,
              "four requests in flight");
        f.game.close();     // kiln.progression's session_end (players.cpp runs it before the binder's)
        gp::session_end();
        check(f.out(tu).outcome == KILN_GATE_REFUSED && has(why_of(f, tu), "the world closed") && f.out(tn).outcome == KILN_GATE_REFUSED,
              "kiln.progression's requests: REFUSED, the world closed (" + why_of(f, tu) + ")");
        check(f.out(tg).outcome == KILN_GATE_DROPPED && has(why_of(f, tg), "gate:stale_key") && f.out(tk).outcome == KILN_GATE_DROPPED,
              "the knowledge requests: DROPPED gate:stale_key (" + why_of(f, tg) + ")");
        const std::string recs = f.records(), rep = report(*f.g);
        check(count_row(recs, "grantKnowledge", "m", 1, 0, 1, 0) && count_row(recs, "unlock", "m", 1, 0, 1, 0) && !has(recs, "\"pending\":1"),
              "the actions' records are answered (grantKnowledge's stayed pending in kiln.gate.actions before)");
        for (auto& k : f.game.kreqs) k.state = 1;  // the game's answers arrive after the session ended
        f.game.run();
        gp::pump();
        check(f.records() == recs && report(*f.g) == rep, "nothing answers them again later: no record or Gate count changes");
        const int sub = f.game.submits;
        const size_t kq = f.game.kreqs.size();
        f.core.revoke(m);
        f.tick();
        f.tick();
        check(f.game.submits == sub && f.game.kreqs.size() == kq, "the session's layers are forgotten: m's removal sends nothing");
    }
}

// The schema's own state (unproven until a lab proves it): the Gate refuses the six actions and both list writes with the
// schema's reason before the binder, so nothing reaches the game, while reads still answer. The old APIs stay independent:
// each is one noted record under its mod (GiveSkillPoints' receipt the points the game gave), the binder's own never
void test_unproven_and_old_apis() {
    Fixture f(true, false);
    const KilnOwner m = f.mod("m"), old = f.mod("old");
    f.game.players[1].nodes = {5};
    f.game.players[1].knowledge = {700};
    const std::pair<const char*, const char*> calls[] = {{"giveSkillPoints", R"({"points":1})"}, {"respec", "{}"},
                                                         {"unlock", R"({"node":21})"},          {"lock", R"({"node":5})"},
                                                         {"grantKnowledge", R"({"id":701})"},   {"revokeKnowledge", R"({"id":700})"}};
    for (const auto& [a, args] : calls) {
        const uint64_t t = f.act(m, ref(a), args);
        f.turn();
        check(f.out(t).outcome == KILN_GATE_REFUSED && has(why_of(f, t), "gate:unproven: no lab proof of this action"),
              std::string(a) + " while unproven: refused with the schema's reason (" + why_of(f, t) + ")");
    }
    for (const char* field : {"nodes", "knowledge"}) {
        const uint64_t t = f.put(m, ref(field), KilnContentValue{}, R"({"add":[702]})");
        f.turn();
        check(f.out(t).outcome == KILN_GATE_REFUSED && has(why_of(f, t), "gate:unproven: no lab proof of this field"),
              std::string(field) + " write while unproven: refused (" + why_of(f, t) + ")");
    }
    check(f.game.submits == 0 && f.game.kreqs.empty(), "nothing reached the game");
    check(f.json_of(ref("nodes")) == "[5]" && f.json_of(ref("knowledge")) == "[700]", "reads answer while unproven");

    KilnProgressionRequest rq{};
    rq.size = sizeof rq, rq.op = KILN_PROG_OP_GIVE_POINTS, rq.entity = 1, rq.value = 5;
    KilnProgressionResult pr{};
    pr.size = sizeof pr, pr.status = KILN_OK, pr.applied = 2, pr.after.nodes = 1;
    gp::progression_done(old, rq, pr);
    rq.op = KILN_PROG_OP_RESPEC, rq.value = 0;
    gp::progression_done(old, rq, pr);
    gp::progression_done(f.svc, rq, pr);  // the binder's own request: never noted
    gp::knowledge_done(old, 1, 700, 1, false, true, "");
    gp::knowledge_done(old, 1, 701, 0, true, false, "not known");
    gp::knowledge_done(f.svc, 1, 702, 1, false, true, "");  // the binder's own: never noted
    const std::string recs = f.records();
    check(count_row(recs, "giveSkillPoints", "old", 1, 1, 0, 0) && has(recs, "\"given\":2"),
          "an old Progression.GiveSkillPoints: one noted record under its mod, given what the game gave");
    check(count_row(recs, "respec", "old", 1, 1, 0, 0), "an old Progression.Respec: one noted record under its mod");
    check(count_row(recs, "grantKnowledge", "old", 1, 1, 0, 0) && count_row(recs, "revokeKnowledge", "old", 1, 1, 1, 0),
          "old Knowledge.Grant / Revoke: noted under their mod (a refused one counted refused)");
    check(count_of(recs, "{\"action\":\"playerState.respec\",\"who\":\"old\"") == 1 &&
              count_of(recs, "{\"action\":\"playerState.grantKnowledge\",\"who\":\"old\"") == 1 && !has(recs, "kiln-players"),
          "the binder's own requests are never noted: " + recs.substr(0, 400));
}

// A process without the server world (a client): playerState is the server's; a mod's action is a request for the server
// (gate:server_owned here, without a request channel), never run against this process's game
void test_wrong_side() {
    Fixture f;
    const KilnOwner m = f.mod("m");
    f.core.side = KILN_SIDE_CLIENT;
    f.core.worlds[KILN_WORLD_SERVER] = false;
    const uint64_t t = f.act(m, ref("unlock"), R"({"node":21})");
    const uint64_t tk = f.put(m, ref("knowledge"), KilnContentValue{}, R"({"add":[700]})");
    f.turn();
    check(t && f.out(t).outcome == KILN_GATE_REFUSED && has(why_of(f, t), "gate:server_owned"),
          "an action on the client: gate:server_owned (" + why_of(f, t) + ")");
    check(tk && f.out(tk).outcome == KILN_GATE_REFUSED && has(why_of(f, tk), "gate:server_owned"),
          "a list write on the client: gate:server_owned (" + why_of(f, tk) + ")");
    check(f.game.submits == 0 && f.game.kreqs.empty(), "nothing ran against the game");
}

}  // namespace

int main() {
    test_keys();
    test_values();
    test_lists_and_revert();
    test_rules_and_actions();
    test_claim();
    test_creature_values_like_creature_state();
    test_claim_generation();
    test_claim_entity_ref();
    test_completion_kept_value();
    test_hold_over_cap();
    test_actions_true_success();
    test_actions_refused();
    test_knowledge_values();
    test_list_layer_only_applied();
    test_stale_and_teardown();
    test_unproven_and_old_apis();
    test_wrong_side();
    return finish("gate_players_test");
}

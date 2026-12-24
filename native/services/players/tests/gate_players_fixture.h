// SPDX-License-Identifier: MIT
// The playerState binder's host tests' fake game and fixture (gate_players_test.cpp, gate_players_putback_test.cpp): the binder
// on the real Gate core and action store, over a fake kiln.progression, kiln.knowledge and kiln.rules (the Backend).
#pragma once
#include "../../../core/tests/gate_test_support.h"
#include "../../../core/src/entity_stamp.h"
#include "../../../core/src/services/gate_actions_store.h"
#include "../gate_players.h"
#include "../../rules/rules_store.h"
#include "../../quests/kiln_knowledge.h"
#include "services/kiln_registry.h"
#include "services/kiln_combat.h"

#include <algorithm>
#include <deque>
#include <functional>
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
    uint32_t handle = 0;  // connection handle (KilnPlayer::handle; 0: defaults to entity id in fixture)
    int64_t level = 5, experience = 10, needed = 100;
    std::set<uint32_t> nodes, knowledge;
    std::map<uint32_t, uint32_t> flag_bits;  // a Flags entry's set flags (in `knowledge` while any is set)
    std::map<uint32_t, uint32_t> counts;     // a Counter entry's value (in `knowledge` while it is not 0)
    std::map<uint32_t, uint32_t> levels;     // a node with levels (Game::node_max): its level (in `nodes` from 1 up)
    KilnRulesPlayer rules{};
    bool loaded = true;  // its record arrived (Backend::loaded); false: it joined and its lists are empty until then
};
struct Game {
    std::map<KilnEntity, Player> players;
    struct Req {
        KilnProgressionRequest rq;
        bool direct = false;  // another mod's own kiln.progression call, not the binder's
        KilnOwner owner = 0;
        uint64_t applied = 0;  // the step its program ran it in
        uint64_t session = 0;  // the character it was asked for (its stamp, else its entity: the binder's place_of)
    };
    std::deque<Req> queue;
    struct KReq {
        uint64_t id;
        KilnEntity e;
        uint32_t knowledge;
        bool revoke;         // KILN_KNOW_OP_REVOKE
        int state = 0;
        uint32_t value = 0;  // kiln.knowledge's value as the binder passed it (grant: amount / flag; revoke: flag or ALL)
        std::string why;     // state 2: kiln.knowledge's reason; state 1: its note ("no change ...")
        uint32_t op = 0;     // KILN_KNOW_OP_*
        uint32_t before = 0, after = 0;  // the entry's value before and after the apply
        bool direct = false;  // another mod's own kiln.knowledge call, not the binder's
        KilnOwner owner = 0;
        bool told = false;    // its answer (or its note) is out: they go out in the game's order
    };
    std::vector<KReq> kreqs;
    struct Grant {
        KilnEntity e;
        uint32_t id, value;
    };
    std::vector<Grant> grants;  // the game's own grants of the next step (its queue, before kiln.knowledge's requests)
    uint64_t next = 1, step = 1;
    int submits = 0, rules_sets = 0;
    int entity_of_calls = 0, rules_get_layer_calls = 0;
    int reads = 0;  // of the lists: nodes, knowledge, one entry
    uint32_t level_cap = 1000;  // the game's player level cap (SET_LEVEL keeps the level within it)
    uint32_t refuse_node = 0;  // an unlock the game refuses
    bool after_unread = false;  // 33.23: kiln.progression could not read the values after a change
    uint32_t after_flags = KILN_PROG_HAS_LEVEL | KILN_PROG_HAS_SKILLS | KILN_PROG_HAS_POINTS;  // what was read after a change
    uint32_t points_left = 1000;  // unowned skill-point knowledge the game still has (GIVE_POINTS gives at most this many)
    int32_t points_given = 0;     // skill points the game gave
    bool progression_off = false;  // kiln.progression's changes are off on this build (submit: UNAVAILABLE)
    bool knowledge_off = false;    // kiln.knowledge cannot change a player's knowledge now (submit: UNAVAILABLE)
    std::set<uint32_t> know_counters;  // Counter entries: kiln.knowledge refuses a grant of 0 (INVALID_ARGUMENT)
    std::set<uint32_t> know_refused;   // entries the game's apply refuses (the request finishes refused)
    std::set<uint32_t> know_flag_ids;  // Flags entries: a grant sets flag `value`, a revoke clears flag `value` or all (ALL)
    std::map<uint32_t, uint32_t> node_max;  // nodes with levels: the last level
    // kiln.progression finishes a request two steps after its program applied it: true keeps the applied ones here until finish()
    bool hold_results = false;
    size_t queue_room = 256, know_room = 4096;  // the services' own request queues
    std::vector<std::pair<Req, KilnProgressionResult>> applied;
    std::map<uint32_t, uint32_t> parent;  // a node hangs on this one: not unlocked without it, and it is not locked before
    std::function<void(const KReq&)> on_know;  // a test's look at each applied knowledge request, as the game makes it
    std::function<void()> on_live_chars;       // optional hook invoked inside live_chars (concurrency regression tests)
    bool telling = false, tell_off = false;  // kiln.knowledge tells the game's own grants; it cannot on this build
    bool know_fallback = false;  // kiln.knowledge queues a grant and cannot say what it did (before / after not measured)
    Creatures* cr = nullptr;   // the creatures kiln.combat writes (the character's entity)
    kiln_rules_store::Store rules_store;
    uint32_t rules_hooks = 0xFFFFFFFFu;

    void sync_player_rules(KilnEntity e) {
        if (auto it = players.find(e); it != players.end()) it->second.rules = rules_store.get_effective(e, rules_hooks);
    }

    static Game* of(void* u) { return static_cast<Game*>(u); }
    gp::Backend backend() {
        gp::Backend b;
        b.user = this;
        b.entity_of = [](void* u, uint64_t a, uint64_t bb) -> KilnEntity {
            ++of(u)->entity_of_calls;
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
            ++of(u)->reads;
            for (uint32_t n : it->second.nodes) {
                const auto m = of(u)->node_max.find(n);
                const bool leveled = m != of(u)->node_max.end();
                out->push_back(KilnSkillNodeState{n, static_cast<uint8_t>(leveled ? it->second.levels[n] : 1u),
                                                  static_cast<uint8_t>(leveled ? m->second : 0u), 1});
            }
            return KILN_OK;
        };
        b.submit = [](void* u, const KilnProgressionRequest& rq, uint64_t* id) -> KilnResult {
            if (of(u)->progression_off) return KILN_ERR_UNAVAILABLE;  // kiln.progression: "changes are off"
            if (!of(u)->players.count(rq.entity)) return KILN_ERR_NOT_FOUND;
            if (of(u)->queue.size() >= of(u)->queue_room) return KILN_ERR_BUFFER_TOO_SMALL;
            of(u)->queue.push_back(Req{rq, false, 0});
            ++of(u)->submits;
            *id = of(u)->next++;
            return KILN_OK;
        };
        b.knowledge = [](void* u, KilnEntity e, std::vector<uint32_t>* ids) -> KilnResult {
            auto it = of(u)->players.find(e);
            if (it == of(u)->players.end()) return KILN_ERR_NOT_FOUND;
            ++of(u)->reads;
            ids->assign(it->second.knowledge.begin(), it->second.knowledge.end());
            return KILN_OK;
        };
        b.knowledge_get = [](void* u, KilnEntity e, uint32_t id, uint32_t* value, uint32_t* type) -> KilnResult {
            Game& g = *of(u);
            if (id >= 900000) return *value = 0, *type = KILN_KNOW_NONE, KILN_ERR_NOT_FOUND;
            auto it = g.players.find(e);
            if (it == g.players.end()) return KILN_ERR_UNAVAILABLE;
            ++g.reads;
            *type = g.know_flag_ids.count(id) ? KILN_KNOW_FLAGS : g.know_counters.count(id) ? KILN_KNOW_COUNTER : KILN_KNOW_BOOL;
            return *value = g.known(it->second, id), KILN_OK;
        };
        b.knowledge_tell = [](void* u, bool on) { return of(u)->telling = on && !of(u)->tell_off, of(u)->telling == on; };
        b.loaded = [](void* u, KilnEntity e) {
            auto it = of(u)->players.find(e);
            return it != of(u)->players.end() && it->second.loaded;
        };
        // kiln.knowledge's submit checks (t_submit): no such player object NOT_FOUND; a Counter grant of 0 or a flag the
        // entry does not have (above 31) INVALID_ARGUMENT
        b.knowledge_change = [](void* u, KilnEntity e, uint32_t id, uint32_t op, uint32_t value, uint64_t* req) -> KilnResult {
            if (of(u)->knowledge_off) return KILN_ERR_UNAVAILABLE;  // kiln.knowledge: no world / map not loaded / changes off
            if (id >= 900000) return KILN_ERR_NOT_FOUND;
            if (op == KILN_KNOW_OP_GRANT && value == 0 && of(u)->know_counters.count(id)) return KILN_ERR_INVALID_ARGUMENT;
            if (of(u)->know_flag_ids.count(id) && op != KILN_KNOW_OP_SET && value != KILN_KNOW_ALL && value > 31) return KILN_ERR_INVALID_ARGUMENT;
            if (static_cast<size_t>(std::count_if(of(u)->kreqs.begin(), of(u)->kreqs.end(), [](const KReq& k) { return k.state == 0; })) >= of(u)->know_room)
                return KILN_ERR_BUFFER_TOO_SMALL;
            *req = of(u)->next++;
            KReq k;
            k.id = *req, k.e = e, k.knowledge = id, k.revoke = op == KILN_KNOW_OP_REVOKE, k.value = value, k.op = op;
            of(u)->kreqs.push_back(k);
            return KILN_OK;
        };
        b.knowledge_done = [](void* u, uint64_t req, gp::KnowledgeAnswer* out) -> bool {
            for (auto& k : of(u)->kreqs)
                if (k.id == req) {
                    if (!k.told) return false;
                    out->applied = k.state == 1, out->before = k.before, out->after = k.after, out->why = k.why;
                    return true;
                }
            return true;
        };
        b.rules_get = [](void* u, KilnEntity e, KilnRulesPlayer* out) -> KilnResult {
            auto it = of(u)->players.find(e);
            if (it == of(u)->players.end()) return KILN_ERR_NOT_FOUND;
            *out = of(u)->rules_store.get_effective(e, of(u)->rules_hooks);
            return KILN_OK;
        };
        b.rules_set = [](void* u, KilnEntity e, const KilnRulesPlayer& r) -> KilnResult {
            auto it = of(u)->players.find(e);
            if (it == of(u)->players.end()) return KILN_ERR_NOT_FOUND;
            of(u)->rules_store.set_native(0, e, &r, of(u)->rules_hooks, nullptr, nullptr);
            of(u)->sync_player_rules(e);
            ++of(u)->rules_sets;
            return KILN_OK;
        };
        b.rules_effective = [](void* u, KilnEntity e, KilnRulesPlayer* out) -> KilnResult {
            if (!of(u)->players.count(e)) return KILN_ERR_NOT_FOUND;
            *out = of(u)->rules_store.get_effective(e, of(u)->rules_hooks);
            return KILN_OK;
        };
        b.rules_below_gate = [](void* u, KilnEntity e, KilnRulesPlayer* out) -> KilnResult {
            if (!of(u)->players.count(e)) return KILN_ERR_NOT_FOUND;
            *out = of(u)->rules_store.get_below_gate(e, of(u)->rules_hooks);
            return KILN_OK;
        };
        b.rules_set_gate_field = [](void* u, KilnEntity e, uint32_t field, uint32_t present, uint32_t from_hold, double value,
                                    double saved_below, uint32_t owner_handle, double* out_after, uint32_t* out_status) -> KilnResult {
            if (!of(u)->players.count(e)) return KILN_ERR_NOT_FOUND;
            bool changed = false;
            const KilnResult rc = of(u)->rules_store.set_gate_field(e, field, present != 0, from_hold != 0, value, saved_below,
                                                                    of(u)->rules_hooks, out_after, out_status, nullptr, &changed,
                                                                    owner_handle);
            if (rc == KILN_OK && changed) {
                of(u)->sync_player_rules(e);
                ++of(u)->rules_sets;
            }
            return rc;
        };
        b.rules_set_gate_layer = [](void* u, KilnEntity e, const KilnRulesGateLayer* layer) -> KilnResult {
            of(u)->rules_store.set_gate_layer(e, layer, of(u)->rules_hooks);
            of(u)->sync_player_rules(e);
            return KILN_OK;
        };
        b.rules_get_gate_layer = [](void* u, KilnEntity e, KilnRulesGateLayer* out) -> KilnResult {
            ++of(u)->rules_get_layer_calls;
            *out = of(u)->rules_store.get_gate_layer(e);
            return KILN_OK;
        };
        b.rules_external_rev = [](void* u) -> uint64_t { return of(u)->rules_store.external_revision(); };
        b.live_chars = [](void* u, gp::LiveChar* out, size_t cap) -> size_t {
            if (of(u)->on_live_chars) of(u)->on_live_chars();
            size_t n = 0;
            for (const auto& [e, p] : of(u)->players) {
                if (n >= cap) break;
                const uint64_t pl = p.stamp ? p.stamp : e;
                const uint32_t h = p.handle ? p.handle : e;
                out[n++] = gp::LiveChar{p.a, p.b, e, pl, h};
            }
            return n;
        };
        b.handle_of = [](void* u, KilnEntity e) -> uint32_t {
            auto it = of(u)->players.find(e);
            if (it == of(u)->players.end()) return 0;
            return it->second.handle ? it->second.handle : e;
        };
        b.step = [](void* u) { return of(u)->step; };
        b.session_stamp = [](void* u, KilnEntity e, uint64_t* out) {
            auto it = of(u)->players.find(e);
            if (it == of(u)->players.end() || !it->second.stamp) return false;
            *out = it->second.stamp;
            return true;
        };
        b.combat_get = [](void* u, KilnEntity e, uint32_t attr, int32_t* out) -> KilnResult {
            if (!of(u)->cr || (attr != KILN_ATTR_HEALTH && attr != KILN_ATTR_STAMINA)) return KILN_ERR_UNAVAILABLE;
            std::lock_guard l(of(u)->cr->mu);
            auto it = of(u)->cr->ents.find(e);
            if (it == of(u)->cr->ents.end()) return KILN_ERR_NOT_FOUND;
            *out = static_cast<int32_t>(attr == KILN_ATTR_HEALTH ? it->second.health : it->second.stamina);
            return KILN_OK;
        };
        b.combat_set = [](void* u, KilnEntity e, uint32_t attr, int32_t v) -> KilnResult {
            if (!of(u)->cr || (attr != KILN_ATTR_HEALTH && attr != KILN_ATTR_STAMINA)) return KILN_ERR_UNAVAILABLE;
            std::lock_guard l(of(u)->cr->mu);
            auto& ent = of(u)->cr->ents[e];
            if (attr == KILN_ATTR_HEALTH) ent.health = std::clamp<int64_t>(v, 0, ent.health_max);  // kiln.combat keeps health within 0..max
            else ent.stamina = static_cast<double>(v);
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
    uint32_t known(const Player& p, uint32_t id) const {
        const auto at = [&](const std::map<uint32_t, uint32_t>& m) { const auto i = m.find(id); return i == m.end() ? 0u : i->second; };
        return know_flag_ids.count(id) ? at(p.flag_bits) : know_counters.count(id) ? at(p.counts) : p.knowledge.count(id) ? 1u : 0u;
    }
    void know(Player& p, uint32_t id, uint32_t v) {
        if (know_flag_ids.count(id)) p.flag_bits[id] = v;
        if (know_counters.count(id)) p.counts[id] = v;
        v ? (void)p.knowledge.insert(id) : (void)p.knowledge.erase(id);
    }
    uint32_t granted(uint32_t id, uint32_t v, uint32_t value) const {  // the game's merge: it only raises
        return know_flag_ids.count(id) ? v | 1u << value : know_counters.count(id) ? v + value : 1u;
    }
    // another mod's own kiln.progression / kiln.knowledge call (Progression.Unlock, Knowledge.Grant, ...)
    void direct(KilnOwner owner, KilnEntity e, uint32_t op, uint32_t node) {
        KilnProgressionRequest rq{};
        rq.size = sizeof rq, rq.op = op, rq.entity = e, rq.node = node;
        const auto it = players.find(e);
        queue.push_back(Req{rq, true, owner, 0, it != players.end() && it->second.stamp ? it->second.stamp : e});
    }
    void direct_know(KilnOwner owner, KilnEntity e, uint32_t op, uint32_t id, uint32_t value) {
        KReq k;
        k.id = next++, k.e = e, k.knowledge = id, k.revoke = op == KILN_KNOW_OP_REVOKE, k.value = value, k.op = op, k.direct = true, k.owner = owner;
        kreqs.push_back(k);
    }
    // the game's step: kiln.progression's program runs the queue, its results come back (callbacks), knowledge applies
    void run() {
        const bool asked = telling;  // kiln.knowledge looks at the game's own grants only then
        auto given = std::move(grants);
        grants.clear();
        for (const Grant& g : given)
            if (auto it = players.find(g.e); it != players.end()) know(it->second, g.id, granted(g.id, known(it->second, g.id), g.value));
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
                done(r, res);
                continue;
            }
            Player& p = it->second;
            r.applied = step;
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
                    } else if (parent.count(r.rq.node) && !p.nodes.count(parent[r.rq.node]) && !(r.rq.flags & KILN_PROG_FORCE)) {
                        res.status = KILN_ERR_INVALID_ARGUMENT;  // apply_skill: g_reachable
                        std::snprintf(res.reason, sizeof res.reason, "not linked to an unlocked node (force skips this)");
                    } else if (p.nodes.count(r.rq.node) && (!node_max.count(r.rq.node) || p.levels[r.rq.node] >= node_max[r.rq.node])) {
                        res.status = KILN_ERR_INVALID_ARGUMENT;  // apply_skill: "already unlocked" / at its last level
                        std::snprintf(res.reason, sizeof res.reason, "already unlocked");
                    } else {
                        p.nodes.insert(r.rq.node);
                        if (node_max.count(r.rq.node)) ++p.levels[r.rq.node];
                        res.applied = 1;
                        if (r.rq.flags & KILN_PROG_FORCE) std::snprintf(res.reason, sizeof res.reason, "forced: not linked to a root");
                    }
                    break;
                case KILN_PROG_OP_LOCK:
                    if (!p.nodes.count(r.rq.node)) {  // apply_skill: "not unlocked"
                        res.status = KILN_ERR_INVALID_ARGUMENT;
                        std::snprintf(res.reason, sizeof res.reason, "not unlocked");
                    } else if (!(r.rq.flags & KILN_PROG_FORCE) && p.levels[r.rq.node] < 2 &&
                               std::any_of(p.nodes.begin(), p.nodes.end(), [&](uint32_t n) { return parent.count(n) && parent[n] == r.rq.node; })) {
                        res.status = KILN_ERR_INVALID_ARGUMENT;  // apply_skill: the game's own lock check
                        std::snprintf(res.reason, sizeof res.reason, "other unlocked nodes depend on it (lock them first, respec, or force)");
                    } else {
                        if (!node_max.count(r.rq.node) || --p.levels[r.rq.node] == 0) p.nodes.erase(r.rq.node), p.levels.erase(r.rq.node);
                        res.applied = 1;
                    }
                    break;
                case KILN_PROG_OP_RESPEC: res.applied = static_cast<uint32_t>(p.nodes.size()), p.nodes.clear(), p.levels.clear(); break;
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
            if (hold_results) applied.emplace_back(r, res);
            else done(r, res);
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
                const uint32_t v = k.before = known(p, k.knowledge);
                if (k.op == KILN_KNOW_OP_SET) k.after = k.value;
                else if (k.op == KILN_KNOW_OP_GRANT) k.after = granted(k.knowledge, v, k.value);
                else k.after = know_flag_ids.count(k.knowledge) && k.value != KILN_KNOW_ALL ? v & ~(1u << k.value) : 0u;
                know(p, k.knowledge, k.after);
                if (on_know) on_know(k);
                if (know_fallback) k.before = k.after = 0, k.why = "queued through KnowledgeTriggerQueue (fallback): before/after not measured";
                else if (k.before == k.after) k.why = "no change (already set: the game only raises values)";
                k.state = 1;
            }
        ++step;
        // Post: the game's own grants, then every request's answer or note in the order the game made them
        if (asked)
            for (const Grant& g : given) gp::knowledge_done(0, g.e, g.id, g.value, KILN_KNOW_OP_GRANT, true, {});
        for (auto& k : kreqs) {
            if (k.told || k.state == 0) continue;
            if (k.direct) gp::knowledge_done(k.owner, k.e, k.knowledge, k.value, k.op, k.state == 1, k.why);
            k.told = true;
        }
    }
    // kiln.progression's finish(): after is read then (not when the character left since or the world closed), the callback once
    void done(const Req& r, KilnProgressionResult res, bool open = true) {
        const KilnProgressionRequest& rq = r.rq;
        if (const auto it = players.find(rq.entity); it != players.end() && open) {
            const Player& p = it->second;
            res.after.size = sizeof res.after, res.after.entity = rq.entity;
            res.after.flags = after_flags;
            res.after.level = static_cast<uint32_t>(p.level);
            res.after.experience = static_cast<uint32_t>(p.experience);
            res.after.nodes = static_cast<uint32_t>(p.nodes.size());
            res.after.points_available = static_cast<int32_t>(p.level - 1) + points_given - static_cast<int32_t>(p.nodes.size());
            if (after_unread) res.after = {};  // the player left or the world closed before kiln.progression read them
        }
        if (res.status == KILN_OK && !res.after.size && !res.reason[0])
            std::snprintf(res.reason, sizeof res.reason, "%s", rq.op == KILN_PROG_OP_GIVE_POINTS ? "queued for the game, but the player left" : "changed, but the player left");
        if (r.direct && res.after.size) gp::progression_done(r.owner, rq, res, r.applied);
        else if (r.direct && rq.op == KILN_PROG_OP_RESPEC && res.status == KILN_OK) gp::respec_left(r.session, r.applied);
        if (rq.callback) rq.callback(&res, rq.user);
    }
    // kiln.progression's Pre: the requests the program applied two steps ago finish (progression.cpp completes them in the Pre
    // of the step two after the change, never later)
    void finish_due() {
        std::vector<std::pair<Req, KilnProgressionResult>> due;
        for (auto it = applied.begin(); it != applied.end();)
            if (it->first.applied + 2 <= step) due.push_back(std::move(*it)), it = applied.erase(it);
            else ++it;
        for (auto& [rq, res] : due) done(rq, res);
    }
    // kiln.progression's Pre two steps later: the applied requests finish
    void finish() {
        auto a = std::move(applied);
        applied.clear();
        for (auto& [rq, res] : a) done(rq, res);
    }
    // kiln.progression's session_end (before the binder's): an applied request it had not finished keeps its answer, and one still
    // queued finishes NOT_FOUND "the world closed"
    void close() {
        auto q = std::move(queue);
        auto a = std::move(applied);
        queue.clear(), applied.clear();
        for (auto& r : q) {
            KilnProgressionResult res{};
            res.size = sizeof res, res.op = r.rq.op, res.entity = r.rq.entity, res.status = KILN_ERR_NOT_FOUND;
            std::snprintf(res.reason, sizeof res.reason, "the world closed");
            a.emplace_back(r, res);
        }
        for (auto& [rq, res] : a) done(rq, res, false);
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
    // The fields and actions keep the schema's own state; map_rules proves rules.buildCost, which the schema still ships unproven
    explicit Fixture(bool creatures = true, bool map_rules = true) {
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
        game.rules_store.set_enforce_hooks(true);
        std::string why;
        const bool started = gp::start(&table, &kActions, svc, game.backend(), &why);
        check(started, "the binder registers playerState (" + why + ")");
        // every other member these tests use is proven in the schema itself (a server lab ran it)
        if (map_rules) g->set_mapping(gp::field("rules.buildCost"), KILN_REGISTRY_MAPPED, ks(""));
    }
    // A ticket's result as the tests see it. The Gate keeps a final result for two public reads (Gate::result), and these
    // checks read it more often (once in the condition, again for the message, in the compiler's own order), so a final answer
    // is kept here after the first
    std::map<uint64_t, KilnGateResult> finals;
    KilnGateResult out(uint64_t t) {
        if (const auto it = finals.find(t); it != finals.end()) return it->second;
        const KilnGateResult r = res(*g, t);
        if (r.outcome == KILN_GATE_APPLIED || r.outcome == KILN_GATE_CLAMPED || r.outcome == KILN_GATE_REFUSED || r.outcome == KILN_GATE_DROPPED ||
            r.outcome == KILN_GATE_UNCERTAIN)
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

std::string why_of(Fixture& f, uint64_t t) { return f.out(t).reason; }
std::string ref(const char* field) { return std::string("playerState[") + kText1 + "]." + field; }

}  // namespace

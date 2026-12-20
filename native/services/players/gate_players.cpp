// SPDX-License-Identifier: MIT
// gate: binder playerState (the Gate's character-keyed instance kind over kiln.progression, kiln.knowledge and kiln.rules)
//
// The playerState binder (gate_players.h). Portable C++20 with no Windows dependency: its game access is the Backend's
// (gate_players_live.cpp in kiln-players.dll, fakes in tests/gate_players_test.cpp).
#include "gate_players.h"

#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <tuple>

#include "../../core/src/entity_stamp.h"
#include "../../core/src/gate_schema.g.h"
#include "services/kiln_combat.h"

namespace kiln::gate_players {

namespace schema = kiln::gate::schema;
namespace act = kiln::gate::actions;
using json = nlohmann::json;

// ============================================================================================================ keys ==

namespace {
int hexv(char c) {
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'a' && c <= 'f') return c - 'a' + 10;
    if (c >= 'A' && c <= 'F') return c - 'A' + 10;
    return -1;
}
bool hex64(std::string_view s, uint64_t* out) {
    if (s.empty() || s.size() > 16) return false;
    uint64_t v = 0;
    for (char c : s) {
        const int d = hexv(c);
        if (d < 0) return false;
        v = (v << 4) | static_cast<uint64_t>(d);
    }
    *out = v;
    return true;
}
bool dec64(std::string_view s, uint64_t* out) {
    if (s.empty() || s.size() > 20) return false;
    uint64_t v = 0;
    for (char c : s) {
        if (c < '0' || c > '9') return false;
        const uint64_t d = static_cast<uint64_t>(c - '0');
        if (v > (UINT64_MAX - d) / 10) return false;
        v = v * 10 + d;
    }
    *out = v;
    return true;
}
// .NET's Guid byte order: Data1 (4 bytes), Data2 (2), Data3 (2) little endian, then 8 bytes as they are. "N" prints
// Data1, Data2, Data3 as big-endian hex numbers, then the 8 bytes in order.
constexpr int kOrder[16] = {3, 2, 1, 0, 5, 4, 7, 6, 8, 9, 10, 11, 12, 13, 14, 15};
}  // namespace

void words_of(const uint8_t id[16], uint64_t* a, uint64_t* b) {
    std::memcpy(a, id, 8);
    std::memcpy(b, id + 8, 8);
}
void id_of(uint64_t a, uint64_t b, uint8_t id[16]) {
    std::memcpy(id, &a, 8);
    std::memcpy(id + 8, &b, 8);
}
std::string guid_n(const uint8_t id[16]) {
    static const char* d = "0123456789abcdef";
    std::string s(32, '0');
    for (int i = 0; i < 16; ++i) {
        const uint8_t v = id[kOrder[i]];
        s[2 * i] = d[v >> 4];
        s[2 * i + 1] = d[v & 15];
    }
    return s;
}
bool parse_char(std::string_view t, CharKey* out) {
    const size_t dot = t.find('.');
    if (dot == std::string_view::npos || !out) return false;
    uint64_t account = 0;
    if (!hex64(t.substr(0, dot), &account)) return false;
    const std::string_view rest = t.substr(dot + 1);
    CharKey k;
    k.account = account;
    if (rest == "account") {
        if (account == 0) return false;
        k.a = account, k.b = 0;
    } else if (rest.size() == 32) {
        uint8_t id[16];
        for (int i = 0; i < 16; ++i) {
            const int hi = hexv(rest[2 * i]), lo = hexv(rest[2 * i + 1]);
            if (hi < 0 || lo < 0) return false;
            id[kOrder[i]] = static_cast<uint8_t>((hi << 4) | lo);
        }
        words_of(id, &k.a, &k.b);
        if (k.a == 0 && k.b == 0) return false;
    } else {
        // Kiln.Gate's GateKey.Character(a, b): "<a hex16>.<b decimal>", the key words as they are
        uint64_t b = 0;
        if (!dec64(rest, &b)) return false;
        k.a = account, k.b = b, k.account = 0;
        if (k.a == 0 && k.b == 0) return false;
    }
    *out = k;
    return true;
}
std::string format_char(uint64_t a, uint64_t b, uint64_t account) {
    char head[24];
    if (b == 0) {
        std::snprintf(head, sizeof head, "c:%016llx", static_cast<unsigned long long>(a));
        return std::string(head) + ".account";
    }
    std::snprintf(head, sizeof head, "c:%016llx", static_cast<unsigned long long>(account));
    uint8_t id[16];
    id_of(a, b, id);
    return std::string(head) + "." + guid_n(id);
}

// ======================================================================================================== list ops ==

bool list_op(std::string_view text, const std::vector<uint32_t>& now, std::vector<uint32_t>* add, std::vector<uint32_t>* remove,
             std::string* why) {
    add->clear(), remove->clear();
    const json j = json::parse(text.begin(), text.end(), nullptr, false);
    auto ids = [&](const json& a, std::vector<uint32_t>* out) {
        if (!a.is_array()) return false;
        for (const auto& v : a) {
            if (!v.is_number_unsigned() && !(v.is_number_integer() && v.get<int64_t>() > 0)) return false;
            const uint64_t x = v.get<uint64_t>();
            if (x == 0 || x > 0xffffffffull) return false;
            if (std::find(out->begin(), out->end(), static_cast<uint32_t>(x)) == out->end()) out->push_back(static_cast<uint32_t>(x));
        }
        return true;
    };
    const std::set<uint32_t> have(now.begin(), now.end());
    if (j.is_array()) {
        std::vector<uint32_t> want;
        if (!ids(j, &want)) return *why = "gate:range: a list of ids (whole numbers 1..4294967295)", false;
        for (uint32_t x : want)
            if (!have.count(x)) add->push_back(x);
        const std::set<uint32_t> w(want.begin(), want.end());
        for (uint32_t x : now)
            if (!w.count(x)) remove->push_back(x);
        return true;
    }
    if (!j.is_object() || j.empty()) return *why = "gate:range: a list op is [ids], {\"add\": [ids]} or {\"remove\": [ids]}", false;
    for (auto it = j.begin(); it != j.end(); ++it)
        if (it.key() != "add" && it.key() != "remove")
            return *why = "gate:range: a list op takes add and remove only (not " + it.key() + ")", false;
    std::vector<uint32_t> a, r;
    if (j.contains("add") && !ids(j["add"], &a)) return *why = "gate:range: add is a list of ids", false;
    if (j.contains("remove") && !ids(j["remove"], &r)) return *why = "gate:range: remove is a list of ids", false;
    for (uint32_t x : a)
        if (!have.count(x)) add->push_back(x);
    for (uint32_t x : r)
        if (have.count(x) && std::find(add->begin(), add->end(), x) == add->end()) remove->push_back(x);
    return true;
}

// ========================================================================================================= binder ==

namespace {

enum class Rule { Flag, Cost, Refund, Dig };
struct RuleField {
    uint32_t index = 0;
    Rule kind = Rule::Flag;
    uint32_t bit = 0;
};

// One mod's own list changes of one (key, field) that the game applied, put back at its removal. By mod, not by owner, as the
// Gate's own list row is: a reload gives the mod a new owner, whose removal puts back what it changed before the reload too.
struct Layer {
    std::string mod;
    KilnGateKey key{};
    uint32_t field = 0;
    std::map<uint32_t, int32_t> nodes;  // node -> its unlocks less its locks (a node with levels: one level each)
    struct Value {
        uint32_t before = 0, left = 0;  // the entry's value before its first change, and after its last
    };
    std::map<uint32_t, Value> knowledge;
    uint32_t flying = 0;  // its requests the game has not finished: they may still change the list
};
// one in-flight Gate write or action the game finishes later
struct Group {
    uint64_t ticket = 0;
    uint32_t field = 0;          // kind-local index (value and list writes), or
    int32_t action = -1;         // the action's table index
    KilnOwner owner = 0;
    KilnGateKey key{};
    KilnEntity entity = 0;
    int remaining = 0;
    std::string refused;         // the first refusal
    std::string note;            // an action's: what the service said of a change it made (fewer points, forced, no change)
    uint32_t done = 0;           // requests that went through
    uint32_t total = 0;          // a list write's: the changes asked
    bool closed = false;         // the game made a change whose result was not read before the world closed
    int64_t asked = 0;           // a value write's value (the game may keep another: CLAMPED)
};
struct Pend {  // one kiln.progression request of a Group
    std::shared_ptr<Group> group;
    uint32_t item = 0;             // a list write's node
    bool add = false;              // its unlock (else its lock)
    std::shared_ptr<Layer> layer;  // a list write's own op: this layer takes it once the game applied it (none: a put-back's)
};
struct Poll {  // one kiln.knowledge request of a Group, polled until kiln.knowledge finished it
    uint64_t request = 0;
    std::shared_ptr<Group> group;
    uint32_t item = 0;             // the knowledge id
    bool grant = false;            // a grant (else a revoke, or a put-back's set)
    std::shared_ptr<Layer> layer;  // as Pend::layer
};
using LayerKey = std::tuple<std::string, uint64_t, uint64_t, uint32_t>;  // (mod, key words, field)

struct State {
    const KilnGateInternalApi* gate = nullptr;
    KilnOwner service = 0;
    Backend be;
    KilnGateKindDesc desc{};
    uint32_t kind = 0, first = 0;
    std::unique_ptr<act::Table> table;
    uint32_t level = 0, experience = 0, needed = 0, points = 0, points_total = 0, nodes = 0, knowledge = 0;
    std::vector<RuleField> rules;
    uint32_t attr_index[6] = {UINT32_MAX, UINT32_MAX, UINT32_MAX, UINT32_MAX, UINT32_MAX, UINT32_MAX};  // KILN_ATTR_* -> field
    std::mutex mu;  // a leaf: accounts, layers, knowledge polls, the dedupe of held writes (never across a Gate call)
    std::map<std::pair<uint64_t, uint64_t>, uint64_t> accounts;
    std::map<LayerKey, std::shared_ptr<Layer>> layers;
    std::vector<std::shared_ptr<Layer>> ended;  // of removed mods: what is still to put back (pump)
    std::vector<Poll> polls;  // knowledge requests
    std::map<std::pair<KilnEntity, uint32_t>, std::pair<int64_t, uint64_t>> sent;  // (entity, field) -> (value, step)
    // (entity, field) -> (asked, kept): the last request of a value the game kept another value of (the level cap)
    std::map<std::pair<KilnEntity, uint32_t>, std::pair<int64_t, int64_t>> kept;
};
std::unique_ptr<State> S;

uint32_t index_of(std::string_view name) {
    for (uint32_t i = 0; i < schema::kCharacterStateFieldCount; ++i)
        if (act::sv(schema::kCharacterStateFields[i].name) == name) return i;
    return UINT32_MAX;
}
uint32_t attr_of(uint32_t field) {
    for (uint32_t a = 1; a <= 5; ++a)
        if (S->attr_index[a] == field) return a;
    return 0;
}
const RuleField* rule_of(uint32_t field) {
    for (const auto& r : S->rules)
        if (r.index == field) return &r;
    return nullptr;
}
KilnContentValue vint(int64_t i) {
    KilnContentValue v{};
    v.type = KILN_CV_INT, v.i = i, v.f = static_cast<double>(i);
    return v;
}
KilnContentValue vflt(double f) {
    KilnContentValue v{};
    v.type = KILN_CV_FLOAT, v.f = f;
    return v;
}
KilnContentValue vbool(bool b) {
    KilnContentValue v{};
    v.type = KILN_CV_BOOL, v.i = b, v.f = b;
    return v;
}
void refuse(KilnGateResult* out, std::string_view why) {
    out->outcome = KILN_GATE_REFUSED;
    const size_t n = std::min(why.size(), sizeof out->reason - 1);
    std::memcpy(out->reason, why.data(), n);
    out->reason[n] = 0;
}
uint64_t step_now() { return S->be.step ? S->be.step(S->be.user) : 0; }
KilnGateKey key_of_words(uint64_t a, uint64_t b) { return KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_CHARACTER, a, b}; }
bool entity_key(KilnEntity e, KilnGateKey* key) {
    uint64_t a = 0, b = 0, account = 0;
    if (!S->be.key_of || !S->be.key_of(S->be.user, e, &a, &b, &account)) return false;
    if (account) {
        std::lock_guard l(S->mu);
        S->accounts[{a, b}] = account;
    }
    *key = key_of_words(a, b);
    return true;
}
KilnEntity entity_of(const KilnGateKey* key) {
    if (!key || key->kind != KILN_GATE_KEY_CHARACTER || !S->be.entity_of) return 0;
    return S->be.entity_of(S->be.user, key->a, key->b);
}
const char* away() { return "gate:no_key: the character is not in game now (playerState is a value of a character that plays)"; }

// ---- reads ----
KilnResult prog(KilnEntity e, KilnProgression* p) {
    *p = KilnProgression{};
    p->size = sizeof *p;
    return S->be.progression ? S->be.progression(S->be.user, e, p) : KILN_ERR_UNAVAILABLE;
}
// one entry per id: a node with levels once, whatever its level (Progression.UnlockedNodes)
KilnResult list_now(KilnEntity e, uint32_t field, std::vector<uint32_t>* out) {
    out->clear();
    if (field == S->nodes) {
        std::vector<KilnSkillNodeState> n;
        if (!S->be.nodes) return KILN_ERR_UNAVAILABLE;
        if (const KilnResult rc = S->be.nodes(S->be.user, e, &n)) return rc;
        for (const auto& s : n) out->push_back(s.id);
        return KILN_OK;
    }
    if (field == S->knowledge) return S->be.knowledge ? S->be.knowledge(S->be.user, e, out) : KILN_ERR_UNAVAILABLE;
    return KILN_ERR_INVALID_ARGUMENT;
}

KilnResult KILN_CALL k_resolve(void*, KilnStr text, KilnGateKey* out) {
    CharKey k;
    const std::string_view t = act::sv(text);
    if (t.rfind("c:", 0) != 0 || !parse_char(t.substr(2), &k)) return KILN_ERR_NOT_FOUND;
    if (k.account) {
        std::lock_guard l(S->mu);
        S->accounts[{k.a, k.b}] = k.account;
    }
    *out = key_of_words(k.a, k.b);
    return KILN_OK;
}
KilnResult KILN_CALL k_format(void*, const KilnGateKey* key, char* buf, size_t cap, size_t* len) {
    uint64_t account = 0;
    {
        std::lock_guard l(S->mu);
        auto it = S->accounts.find({key->a, key->b});
        if (it != S->accounts.end()) account = it->second;
    }
    const std::string t = format_char(key->a, key->b, account);  // the key's text in a ref: c:<account>.<guid>
    *len = t.size();
    if (buf && cap) std::snprintf(buf, cap, "%s", t.c_str());
    return KILN_OK;
}
// a character in game is ALIVE; a character key that is not in game now is AWAY (it comes back under this key: its holds are
// kept, saved and applied when it plays again; review of G1b d292de09); only a key that names no character is GONE
int32_t KILN_CALL k_alive(void*, const KilnGateKey* key) {
    if (!key || key->kind != KILN_GATE_KEY_CHARACTER || (key->a == 0 && key->b == 0)) return KILN_GATE_KEY_GONE;
    return entity_of(key) != 0 ? KILN_GATE_KEY_ALIVE : KILN_GATE_KEY_AWAY;
}

KilnResult KILN_CALL k_read(void*, const KilnGateKey* key, uint32_t f, KilnContentValue* out) {
    const KilnEntity e = entity_of(key);
    if (!e) return KILN_ERR_NOT_FOUND;
    if (const RuleField* r = rule_of(f)) {
        KilnRulesPlayer p{};
        p.size = sizeof p;
        if (!S->be.rules_get || S->be.rules_get(S->be.user, e, &p) != KILN_OK) return KILN_ERR_UNAVAILABLE;
        switch (r->kind) {
            case Rule::Flag: *out = vbool((p.flags & r->bit) != 0); break;
            case Rule::Cost: *out = vflt(p.build_cost); break;
            case Rule::Refund: *out = vflt(p.build_refund); break;
            case Rule::Dig: *out = vflt(p.dig_damage); break;
        }
        return KILN_OK;
    }
    if (const uint32_t attr = attr_of(f)) {
        int32_t v = 0;
        if (!S->be.combat_get || S->be.combat_get(S->be.user, e, attr, &v) != KILN_OK) return KILN_ERR_UNAVAILABLE;
        *out = attr == KILN_ATTR_HEALTH ? vint(v) : vflt(v);
        return KILN_OK;
    }
    if (f == S->level || f == S->experience || f == S->needed || f == S->points || f == S->points_total) {
        KilnProgression p;
        if (const KilnResult rc = prog(e, &p)) return rc;
        const bool lvl = (p.flags & KILN_PROG_HAS_LEVEL) != 0, pts = (p.flags & KILN_PROG_HAS_POINTS) != 0;
        if (f == S->level && lvl) return *out = vint(p.level), KILN_OK;
        if (f == S->experience && lvl) return *out = vint(p.experience), KILN_OK;
        if (f == S->needed && lvl) return *out = vint(p.experience_needed), KILN_OK;
        if (f == S->points && pts) return *out = vint(p.points_available), KILN_OK;
        if (f == S->points_total && pts) return *out = vint(p.points_total), KILN_OK;
        return KILN_ERR_UNAVAILABLE;
    }
    return KILN_ERR_INVALID_ARGUMENT;  // lists: read_json; aliases never reach the binder
}
KilnResult KILN_CALL k_read_json(void*, const KilnGateKey* key, uint32_t f, char* buf, size_t cap, size_t* len) {
    const KilnEntity e = entity_of(key);
    if (!e) return KILN_ERR_NOT_FOUND;
    std::vector<uint32_t> ids;
    if (const KilnResult rc = list_now(e, f, &ids)) return rc;
    std::sort(ids.begin(), ids.end());
    const std::string t = json(ids).dump();
    *len = t.size();
    if (buf && cap) std::snprintf(buf, cap, "%s", t.c_str());
    return KILN_OK;
}

// ---- list layers ----
std::string mod_of(KilnOwner owner) {
    KilnGateOwnerInfo i{};
    i.size = sizeof i;
    const KilnResult rc = S->gate->owner_info(owner, &i);  // a revoked owner's mod is still known
    return (rc == KILN_OK || rc == KILN_ERR_REVOKED) && i.mod[0] ? std::string(i.mod) : "owner " + std::to_string(owner);
}
std::shared_ptr<Layer> layer_of(KilnOwner owner, const KilnGateKey& key, uint32_t field) {
    std::string mod = mod_of(owner);
    std::lock_guard lock(S->mu);
    auto& l = S->layers[LayerKey{mod, key.a, key.b, field}];
    if (!l) l = std::make_shared<Layer>(), l->mod = std::move(mod), l->key = key, l->field = field;
    return l;
}
// under S->mu: a layer with nothing in it and nothing on its way is none
void layer_tidy_locked(const std::shared_ptr<Layer>& l) {
    if (l->flying || !l->nodes.empty() || !l->knowledge.empty()) return;
    auto it = S->layers.find(LayerKey{l->mod, l->key.a, l->key.b, l->field});
    if (it != S->layers.end() && it->second == l) S->layers.erase(it);
}
void layer_flying(const std::shared_ptr<Layer>& l) {
    if (!l) return;
    std::lock_guard lock(S->mu);
    ++l->flying;
}
// A request of a list write finished. The layer takes it only when the game changed something for it: a refused unlock, or a
// grant of what is known already, is no change of this mod's, so its removal never locks or revokes what the player (or
// another mod) has unlocked or learnt themselves
void layer_node(const std::shared_ptr<Layer>& l, uint32_t node, bool add, bool changed) {
    if (!l) return;
    std::lock_guard lock(S->mu);
    --l->flying;
    if (changed && (l->nodes[node] += add ? 1 : -1) == 0) l->nodes.erase(node);
    layer_tidy_locked(l);
}
// A grant kiln.knowledge only queued (its fallback) has no values: the entry was not set when the list asked for it, so it is
// this mod's, and its removal takes it back or says why it cannot
void layer_knowledge(const std::shared_ptr<Layer>& l, uint32_t id, bool grant, const KnowledgeAnswer& a) {
    if (!l) return;
    std::lock_guard lock(S->mu);
    --l->flying;
    const uint32_t left = grant && !a.after ? 1 : a.after;
    if (a.applied && a.before != left) {
        auto it = l->knowledge.try_emplace(id, Layer::Value{a.before, left}).first;
        it->second.left = left;
        if (it->second.before == it->second.left) l->knowledge.erase(it);
    }
    layer_tidy_locked(l);
}
// why kiln.knowledge did not take a grant or revoke of id (its submit's answer)
std::string know_refusal(KilnResult rc, uint32_t id) {
    switch (rc) {
        case KILN_ERR_NOT_FOUND: return "gate:range: no knowledge entry " + std::to_string(id) + " for a player";
        case KILN_ERR_INVALID_ARGUMENT:
            return "gate:range: kiln.knowledge refused the value for knowledge entry " + std::to_string(id) +
                   " (a Counter adds 1 or more, a Flags entry takes one of its own flags 0..31)";
        case KILN_ERR_BUFFER_TOO_SMALL: return "gate:queue_full: kiln.knowledge has 4096 requests waiting";
        default: return "gate:unmapped: kiln.knowledge cannot change this now";
    }
}

// ---- answers ----
// A finished write's or action's outcome and its reason. Refused wins; a list write that went through in part says how much
uint32_t answer_of(const Group& g, std::string* reason) {
    if (!g.refused.empty()) {
        *reason = g.refused;
        if (g.done && g.total > 1) *reason += " (" + std::to_string(g.done) + " of " + std::to_string(g.total) + " list changes went through)";
        return KILN_GATE_REFUSED;
    }
    if (g.closed) return *reason = "gate:uncertain: the game took the change, but the world closed before its result was read", KILN_GATE_UNCERTAIN;
    return *reason = g.note, KILN_GATE_APPLIED;
}
// A progression action's receipt: what was read after the change, only what was read (a character that left between the change
// and its result has no values then, and 0 nodes would be a claim). giveSkillPoints: the points the game gave, which can be
// fewer than asked when no more unowned skill-point knowledge fits
std::string progression_receipt(uint32_t op, const KilnProgressionResult& r) {
    json rc = json::object();
    const uint32_t has = r.after.flags;
    if (has & KILN_PROG_HAS_LEVEL) rc["level"] = r.after.level, rc["experience"] = r.after.experience;
    if (has & KILN_PROG_HAS_SKILLS) rc["nodes"] = r.after.nodes;
    if ((has & KILN_PROG_HAS_SKILLS) && (has & KILN_PROG_HAS_POINTS)) rc["skillPoints"] = r.after.points_available;
    if (op == KILN_PROG_OP_GIVE_POINTS) rc["given"] = r.applied;
    return rc.dump();
}

// ---- progression requests ----
void KILN_CALL on_prog(const KilnProgressionResult* r, void* user) {
    std::unique_ptr<Pend> p(static_cast<Pend*>(user));
    if (!S || !p || !p->group) return;
    Group& g = *p->group;
    layer_node(p->layer, p->item, p->add, r->status == KILN_OK && r->applied != 0);
    const bool read = (r->after.flags & KILN_PROG_HAS_LEVEL) != 0;  // the level and experience after it were read
    if (g.action < 0 && (g.field == S->level || g.field == S->experience)) {  // it arrived: a hold may send it again
        const int64_t after = g.field == S->level ? r->after.level : r->after.experience;
        std::lock_guard l(S->mu);
        S->sent.erase({g.entity, g.field});
        // the game kept another value (SET_LEVEL within the cap): a hold of the same value is answered CLAMPED while the game
        // still holds that one, not sent again (each SET_LEVEL zeroes the experience into the level)
        if (r->status == KILN_OK && read && after != g.asked) S->kept[{g.entity, g.field}] = {g.asked, after};
        else S->kept.erase({g.entity, g.field});
    }
    if (r->status == KILN_OK) {
        ++g.done;
        if (g.action >= 0 && r->reason[0]) g.note = r->reason;
    } else if (r->applied) {
        g.closed = true;  // kiln.progression's session_end answers a request its program had applied already: only then both
    } else if (g.refused.empty()) {
        g.refused = std::string("gate:refused: ") + (r->reason[0] ? r->reason : "the game did not take the change");
    }
    if (--g.remaining > 0 || !g.ticket) return;
    // every request of the write ran: the ticket's answer
    std::string why;
    const uint32_t outcome = answer_of(g, &why);
    if (g.action >= 0) {
        S->table->complete(S->gate, g.ticket, static_cast<uint32_t>(g.action), g.owner, g.key, step_now(), outcome,
                           outcome == KILN_GATE_APPLIED ? progression_receipt(r->op, *r) : std::string(), why);
        return;
    }
    KilnGateResult res{};
    res.size = sizeof res;
    res.ticket = g.ticket;
    res.step = step_now();
    res.field = S->first + g.field;
    res.outcome = outcome;
    if (read && g.field == S->level) res.after = vint(r->after.level);
    else if (read && g.field == S->experience) res.after = vint(r->after.experience);
    std::snprintf(res.reason, sizeof res.reason, "%s", why.c_str());
    // the game kept another value than the one asked (SET_LEVEL within the level cap): CLAMPED with it (review of G8)
    if (outcome == KILN_GATE_APPLIED && res.after.type != KILN_CV_NONE && res.after.i != g.asked) {
        res.outcome = KILN_GATE_CLAMPED;
        std::snprintf(res.reason, sizeof res.reason, "gate:range: the game kept %lld (asked %lld)", static_cast<long long>(res.after.i),
                      static_cast<long long>(g.asked));
    }
    S->gate->complete(g.ticket, &res);
}
// one progression request of a group; false: refused at once (why). layer: a list write's own unlock / lock of node
bool submit(const std::shared_ptr<Group>& g, uint32_t op, uint32_t value, uint32_t node, uint32_t flags, uint32_t source, std::string* why,
            const std::shared_ptr<Layer>& layer = nullptr, bool* full = nullptr) {
    KilnProgressionRequest rq{};
    rq.size = sizeof rq;
    rq.op = op, rq.entity = g->entity, rq.value = value, rq.node = node, rq.flags = flags, rq.source = source;
    rq.callback = &on_prog;
    auto* p = new Pend{g, node, op == KILN_PROG_OP_UNLOCK, layer};
    rq.user = p;
    uint64_t id = 0;
    const KilnResult rc = S->be.submit ? S->be.submit(S->be.user, rq, &id) : KILN_ERR_UNAVAILABLE;
    if (rc != KILN_OK) {
        delete p;
        if (full) *full = rc == KILN_ERR_BUFFER_TOO_SMALL;
        *why = rc == KILN_ERR_NOT_FOUND ? away()
             : rc == KILN_ERR_BUFFER_TOO_SMALL ? "gate:queue_full: kiln.progression has 256 requests waiting"
             : rc == KILN_ERR_INVALID_ARGUMENT ? "gate:range: kiln.progression refused the value"
                                              : "gate:unmapped: kiln.progression cannot change this on this build";
        return false;
    }
    ++g->remaining;
    layer_flying(layer);
    return true;
}
// one knowledge request of a group, polled by pump; false: refused at once (why)
bool submit_knowledge(const std::shared_ptr<Group>& g, uint32_t id, uint32_t op, uint32_t value, std::string* why,
                      const std::shared_ptr<Layer>& layer = nullptr, bool* full = nullptr) {
    uint64_t req = 0;
    const KilnResult rc = S->be.knowledge_change ? S->be.knowledge_change(S->be.user, g->entity, id, op, value, &req) : KILN_ERR_UNAVAILABLE;
    if (rc != KILN_OK) {
        if (full) *full = rc == KILN_ERR_BUFFER_TOO_SMALL;
        return *why = know_refusal(rc, id), false;
    }
    ++g->remaining;
    layer_flying(layer);
    std::lock_guard lock(S->mu);
    S->polls.push_back(Poll{req, g, id, op == KILN_KNOW_OP_GRANT, layer});
    return true;
}

// ---- writes ----
// Puts a removed mod's list changes back on entity e: locks / revokes what it added, unlocks what it locked (each level of a node
// with levels), and gives a knowledge entry it took its value back (kiln.knowledge's set: a grant would be 1 of a Counter's 57,
// and pay its experience again). What was asked leaves the layer; Full: the service's queue takes no more now, the rest of the
// layer goes in a later step. Refused: not asked, why says it
enum class PutBack { Asked, Full, Unread, Refused };
PutBack put_back(Layer& l, KilnEntity e, std::string* why) {
    bool full = false;
    auto g = std::make_shared<Group>();
    g->field = l.field, g->key = l.key, g->entity = e;
    if (l.field == S->nodes) {
        std::vector<KilnSkillNodeState> states;
        if (!S->be.nodes || S->be.nodes(S->be.user, e, &states) != KILN_OK) return *why = "gate:unmapped: the list cannot be read now", PutBack::Unread;
        std::map<uint32_t, KilnSkillNodeState> have;
        for (const auto& s : states) have[s.id] = s;
        for (const bool lock : {true, false})  // locks first, as a write's
            for (auto n = l.nodes.begin(); n != l.nodes.end();) {
                const uint32_t node = n->first;
                int32_t& net = n->second;
                if ((net > 0) != lock) {
                    ++n;
                    continue;
                }
                const auto it = have.find(node);
                const int32_t level = it == have.end() ? 0 : std::max<int32_t>(it->second.level, 1);
                const int32_t room = lock ? level : it == have.end() ? -net : static_cast<int32_t>(it->second.max_level) - level;
                for (int32_t i = std::min(std::abs(net), room); i > 0; --i) {
                    if (!submit(g, lock ? KILN_PROG_OP_LOCK : KILN_PROG_OP_UNLOCK, 0, node, 0, 0, why, nullptr, &full))
                        return full ? PutBack::Full : PutBack::Refused;
                    net += lock ? -1 : 1;
                }
                n = l.nodes.erase(n);
            }
        return PutBack::Asked;
    }
    std::vector<uint32_t> now;
    if (list_now(e, l.field, &now) != KILN_OK) return *why = "gate:unmapped: the list cannot be read now", PutBack::Unread;
    const std::set<uint32_t> have(now.begin(), now.end());
    for (auto k = l.knowledge.begin(); k != l.knowledge.end(); k = l.knowledge.erase(k)) {
        const auto& [id, v] = *k;
        // only over what it left: an entry it took that is known again, or one it gave that is gone, changed hands since
        if (have.count(id) != (v.left ? 1u : 0u)) continue;
        if (!submit_knowledge(g, id, v.before ? KILN_KNOW_OP_SET : KILN_KNOW_OP_REVOKE, v.before ? v.before : KILN_KNOW_ALL, why, nullptr, &full))
            return full ? PutBack::Full : PutBack::Refused;
    }
    return PutBack::Asked;
}
void list_revert(const KilnGateKey* key, const KilnGateBindWrite* w, KilnEntity e, KilnGateResult* out) {
    const std::string mod = mod_of(w->owner);
    std::shared_ptr<Layer> l;
    {
        std::lock_guard lock(S->mu);
        auto it = S->layers.find(LayerKey{mod, key->a, key->b, w->field});
        if (it == S->layers.end()) return;  // nothing of this mod's: nothing to put back
        l = std::move(it->second);
        S->layers.erase(it);
        // some of its changes are still on their way: all of it goes back once the game finished them (pump), in one piece
        if (l->flying) return S->ended.push_back(std::move(l));
    }
    std::string why;
    const PutBack r = put_back(*l, e, &why);
    if (r == PutBack::Asked) return;
    if (r != PutBack::Full) return refuse(out, why);
    std::lock_guard lock(S->mu);
    S->ended.push_back(std::move(l));
}
void list_write(const KilnGateKey* key, const KilnGateBindWrite* w, KilnEntity e, KilnGateResult* out) {
    if (w->bind == KILN_GATE_BIND_REVERT) return list_revert(key, w, e, out);
    std::vector<uint32_t> now, add, remove;
    if (const KilnResult rc = list_now(e, w->field, &now); rc != KILN_OK) return refuse(out, "gate:unmapped: the list cannot be read now");
    std::string why;
    if (!list_op(act::sv(w->json), now, &add, &remove, &why)) return refuse(out, why);
    if (add.empty() && remove.empty()) return;  // APPLIED: the list already is what was asked
    // the mod's layer takes each change when the game applied it (on_prog, pump), never at the ask
    const std::shared_ptr<Layer> layer = layer_of(w->owner, *key, w->field);
    auto g = std::make_shared<Group>();
    g->ticket = w->ticket, g->field = w->field, g->owner = w->owner, g->key = *key, g->entity = e;
    g->total = static_cast<uint32_t>(add.size() + remove.size());
    // what goes first (a respec-like change keeps the tree connected), then what comes. A revoke takes the whole entry
    // (KILN_KNOW_ALL: every flag of a Flags entry, as Knowledge.Revoke(id) does), a grant is the list's +1 (Knowledge.Grant(id))
    for (const bool adds : {false, true}) {
        for (uint32_t x : adds ? add : remove) {
            const bool sent = w->field == S->nodes
                                  ? submit(g, adds ? KILN_PROG_OP_UNLOCK : KILN_PROG_OP_LOCK, 0, x, 0, 0, &why, layer)
                                  : submit_knowledge(g, x, adds ? KILN_KNOW_OP_GRANT : KILN_KNOW_OP_REVOKE, adds ? 1u : KILN_KNOW_ALL, &why, layer);
            if (!sent) break;
        }
        if (!why.empty()) break;
    }
    if (g->remaining == 0) {
        std::lock_guard lock(S->mu);
        layer_tidy_locked(layer);
        return refuse(out, why);
    }
    g->refused = why;  // some went: the ticket answers when they did, refused
    if (g->ticket) out->outcome = KILN_GATE_PENDING;
}

KilnResult KILN_CALL k_write(void*, const KilnGateKey* key, const KilnGateBindWrite* w, KilnGateResult* out) {
    if (!S || !key || !w || !out) return KILN_ERR_INVALID_ARGUMENT;
    out->outcome = KILN_GATE_APPLIED;
    const KilnEntity e = entity_of(key);
    if (!e) return refuse(out, away()), KILN_OK;
    if (w->field == S->nodes || w->field == S->knowledge) return list_write(key, w, e, out), KILN_OK;
    if (const RuleField* r = rule_of(w->field)) {
        KilnRulesPlayer p{};
        p.size = sizeof p;
        if (!S->be.rules_get || S->be.rules_get(S->be.user, e, &p) != KILN_OK)
            return refuse(out, "gate:unmapped: kiln.rules is not here"), KILN_OK;
        switch (r->kind) {
            case Rule::Flag: p.flags = w->value.i ? (p.flags | r->bit) : (p.flags & ~r->bit); break;
            case Rule::Cost: p.build_cost = static_cast<float>(w->value.f); break;
            case Rule::Refund: p.build_refund = static_cast<float>(w->value.f); break;
            case Rule::Dig: p.dig_damage = static_cast<float>(w->value.f); break;
        }
        if (S->be.rules_set(S->be.user, e, p) != KILN_OK) return refuse(out, "gate:refused: kiln.rules took no rules for this player"), KILN_OK;
        out->after = w->value;
        return KILN_OK;
    }
    if (const uint32_t attr = attr_of(w->field)) {
        // the character's creature values are creatureState's of its entity (the claim): they answer as creatureState's
        // binder does (review of G8)
        const double d = w->value.type == KILN_CV_FLOAT || w->value.type == KILN_CV_TIME ? w->value.f : static_cast<double>(w->value.i);
        const int32_t v = static_cast<int32_t>(d < -2147483648.0 ? -2147483648.0 : d > 2147483647.0 ? 2147483647.0 : d);
        const auto get = [&](int32_t* now) { return S->be.combat_get && S->be.combat_get(S->be.user, e, attr, now) == KILN_OK; };
        // Q3: a hold is re-applied after the tick and never undoes a death (only invulnerability prevents one): a held health
        // is not raised on a character the game's death check found at 0 (a mod's ONCE write may still revive it)
        int32_t cur = 0;
        if (attr == KILN_ATTR_HEALTH && w->bind == KILN_GATE_BIND_HOLD && get(&cur) && cur < 1 && v > cur)
            return refuse(out, "gate:dead: the character is dead: a min hold restores health after a step, it never undoes a death"), KILN_OK;
        if (!S->be.combat_set || S->be.combat_set(S->be.user, e, attr, v) != KILN_OK)
            return refuse(out, "gate:refused: kiln.combat took no value for the character's entity"), KILN_OK;
        out->after = attr == KILN_ATTR_HEALTH ? vint(v) : vflt(v);
        // a clamp of the game's own (health within 0..max, an attribute within its pair's bounds) is the game's answer: CLAMPED
        // with the value it kept, which the Gate reports and compares with
        int32_t now = 0;
        if (w->bind != KILN_GATE_BIND_ARM && w->bind != KILN_GATE_BIND_DISARM && get(&now) && now != v) {
            out->outcome = KILN_GATE_CLAMPED;
            out->after = attr == KILN_ATTR_HEALTH ? vint(now) : vflt(now);
            std::snprintf(out->reason, sizeof out->reason, "gate:range: the game keeps the character's value within its bounds (%d)", now);
        }
        return KILN_OK;
    }
    if (w->field != S->level && w->field != S->experience)
        return refuse(out, "gate:read_only: this playerState field cannot be written"), KILN_OK;
    const int64_t v = w->value.type == KILN_CV_FLOAT ? static_cast<int64_t>(w->value.f) : w->value.i;
    // the game kept another value of this one the last time and still holds it (a level above the cap): CLAMPED with it
    if (w->ticket == 0) {
        int64_t kept = 0;
        bool have = false;
        {
            std::lock_guard lock(S->mu);
            auto it = S->kept.find({e, w->field});
            if (it != S->kept.end() && it->second.first == v) have = true, kept = it->second.second;
        }
        KilnProgression p;
        if (have && prog(e, &p) == KILN_OK && (p.flags & KILN_PROG_HAS_LEVEL) &&
            static_cast<int64_t>(w->field == S->level ? p.level : p.experience) == kept) {
            out->outcome = KILN_GATE_CLAMPED;
            out->after = vint(kept);
            std::snprintf(out->reason, sizeof out->reason, "gate:range: the game keeps %lld (asked %lld)", static_cast<long long>(kept),
                          static_cast<long long>(v));
            return KILN_OK;
        }
    }
    // a held value re-applied while the same request is still on its way: once is enough
    if (w->ticket == 0) {
        std::lock_guard lock(S->mu);
        auto& s = S->sent[{e, w->field}];
        const uint64_t now = step_now();
        if (s.first == v && s.second + 3 >= now && s.second != 0) return KILN_OK;
        s = {v, now ? now : 1};
    }
    auto g = std::make_shared<Group>();
    g->ticket = w->bind == KILN_GATE_BIND_ONCE ? w->ticket : 0, g->field = w->field, g->owner = w->owner, g->key = *key, g->entity = e;
    g->asked = v;
    std::string why;
    if (!submit(g, w->field == S->level ? KILN_PROG_OP_SET_LEVEL : KILN_PROG_OP_SET_EXPERIENCE, static_cast<uint32_t>(v), 0, 0, 0, &why))
        return refuse(out, why), KILN_OK;
    if (g->ticket) out->outcome = KILN_GATE_PENDING;
    return KILN_OK;
}

// ---- actions ----
void begin_action(act::Call& c, uint32_t op, uint32_t value, uint32_t node, uint32_t flags, uint32_t source) {
    const KilnEntity e = entity_of(&c.key);
    if (!e) return c.refuse(away());
    auto g = std::make_shared<Group>();
    g->ticket = c.w.ticket, g->action = static_cast<int32_t>(c.index), g->owner = c.w.owner, g->key = c.key, g->entity = e;
    std::string why;
    if (!submit(g, op, value, node, flags, source, &why)) return c.refuse(why);
    c.pending();
}
void a_add_xp(void*, act::Call& c) {
    begin_action(c, KILN_PROG_OP_ADD_EXPERIENCE, static_cast<uint32_t>(c.args.integer("amount")), 0, 0,
                 static_cast<uint32_t>(c.args.integer("source")));
}
void a_points(void*, act::Call& c) { begin_action(c, KILN_PROG_OP_GIVE_POINTS, static_cast<uint32_t>(c.args.integer("points")), 0, 0, 0); }
void a_respec(void*, act::Call& c) { begin_action(c, KILN_PROG_OP_RESPEC, 0, 0, 0, 0); }
void a_unlock(void*, act::Call& c) {
    begin_action(c, KILN_PROG_OP_UNLOCK, 0, static_cast<uint32_t>(c.args.integer("node")), c.args.flag("force") ? KILN_PROG_FORCE : 0, 0);
}
void a_lock(void*, act::Call& c) {
    begin_action(c, KILN_PROG_OP_LOCK, 0, static_cast<uint32_t>(c.args.integer("node")), c.args.flag("force") ? KILN_PROG_FORCE : 0, 0);
}
// grantKnowledge: the asked value as it is (left out: 1), as Knowledge.Grant(id, value) passes it (a Counter's amount, a
// Flags entry's flag, ignored for a Bool); revokeKnowledge takes the whole entry (KILN_KNOW_ALL), as Knowledge.Revoke(id)
void know_action(act::Call& c, bool revoke) {
    const KilnEntity e = entity_of(&c.key);
    if (!e) return c.refuse(away());
    const uint32_t id = static_cast<uint32_t>(c.args.integer("id"));
    const uint32_t value = revoke ? KILN_KNOW_ALL : static_cast<uint32_t>(c.args.integer("value", 1));
    auto g = std::make_shared<Group>();
    g->ticket = c.w.ticket, g->action = static_cast<int32_t>(c.index), g->owner = c.w.owner, g->key = c.key, g->entity = e;
    std::string why;
    if (!submit_knowledge(g, id, revoke ? KILN_KNOW_OP_REVOKE : KILN_KNOW_OP_GRANT, value, &why)) return c.refuse(why);
    c.pending();
}
void a_grant(void*, act::Call& c) { know_action(c, false); }
void a_revoke(void*, act::Call& c) { know_action(c, true); }

KilnResult KILN_CALL k_action(void*, const KilnGateKey* key, const KilnGateBindWrite* w, KilnGateResult* out) {
    return S && S->table ? S->table->dispatch(key, w, out) : KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL k_persist(void* u, const KilnGateKey* key, char* buf, size_t cap, size_t* len) {
    return k_format(u, key, buf, cap, len);  // Kiln.Saves' CharacterKey text, as G1b saves it
}
KilnResult KILN_CALL k_match(void* u, KilnStr text, KilnGateKey* out) { return k_resolve(u, text, out); }

// ---- claims: creatureState of a character's entity is the character's cell (one stack, kept by character) ----
KilnResult KILN_CALL claim_map(void*, const KilnGateKey* key, char* buf, size_t cap, size_t* len) {
    if (!key || key->kind != KILN_GATE_KEY_ENTITY || key->a == 0 || key->a > 0xffffffffull) return KILN_ERR_NOT_FOUND;
    uint64_t a = 0, b = 0, account = 0;
    if (!S || !S->be.key_of || !S->be.key_of(S->be.user, static_cast<KilnEntity>(key->a), &a, &b, &account)) return KILN_ERR_NOT_FOUND;
    // a ref with a generation is the character's only while it names the entity alive now: one of an earlier generation (the
    // slot's player before, a stale ref) stays creatureState's own, its stale key (review of G8). GateKey.Of(EntityRef) sends
    // the session's Kiln identity stamp instead (core/src/entity_stamp.h): the character's only while that session plays the
    // entity (the slot's next session keeps the entity id and maybe its generation; fix-entityref-key)
    if (key->b > 0xffffffffull) {
        uint64_t now = 0;
        if (kiln::entitystamp::place_of(key->b) != kiln::entitystamp::kPlayers || !S->be.session_stamp ||
            !S->be.session_stamp(S->be.user, static_cast<KilnEntity>(key->a), &now) || now != key->b)
            return KILN_ERR_NOT_FOUND;
    } else if (key->b != 0) {
        uint32_t gen = 0;
        if (!S->be.generation || !S->be.generation(S->be.user, static_cast<KilnEntity>(key->a), &gen) || gen != key->b)
            return KILN_ERR_NOT_FOUND;
    }
    if (account) {
        std::lock_guard l(S->mu);
        S->accounts[{a, b}] = account;
    }
    const std::string t = format_char(a, b, account);
    if (t.size() >= cap) return KILN_ERR_BUFFER_TOO_SMALL;
    *len = static_cast<size_t>(std::snprintf(buf, cap, "%s", t.c_str()));
    return KILN_OK;
}
constexpr std::pair<const char*, uint32_t> kCreature[] = {{"health", KILN_ATTR_HEALTH},
                                                           {"attributes.stamina", KILN_ATTR_STAMINA},
                                                           {"attributes.mana", KILN_ATTR_MANA},
                                                           {"attributes.bodyHeat", KILN_ATTR_BODY_HEAT},
                                                           {"attributes.oxygen", KILN_ATTR_OXYGEN}};

}  // namespace

bool start(const KilnGateInternalApi* gate, const KilnGateActionsInternalApi* actions, KilnOwner service, const Backend& b,
           std::string* why) {
    if (S) return true;
    if (!gate || gate->header.version != KILN_GATE_INTERNAL_VERSION || gate->kind_desc_size != sizeof(KilnGateKindDesc) ||
        gate->bind_write_size != sizeof(KilnGateBindWrite) || gate->header.size < offsetof(KilnGateInternalApi, mod_reload) + sizeof(gate->mod_reload)) {
        if (why) *why = "kiln.internal.gate is not this build's";
        return false;
    }
    auto s = std::make_unique<State>();
    s->gate = gate, s->service = service, s->be = b;
    S = std::move(s);
    S->level = index_of("level"), S->experience = index_of("experience"), S->needed = index_of("experienceNeeded");
    S->points = index_of("skillPoints"), S->points_total = index_of("skillPointsTotal"), S->nodes = index_of("nodes");
    S->knowledge = index_of("knowledge");
    const std::pair<const char*, uint32_t> flags[] = {
        {"rules.flyAnywhere", KILN_RULES_FLY_ANYWHERE}, {"rules.buildOutsideBases", KILN_RULES_BUILD_OUTSIDE_BASES},
        {"rules.ignoreNoBuildZones", KILN_RULES_IGNORE_NO_BUILD_ZONES}, {"rules.ignoreEnemies", KILN_RULES_IGNORE_ENEMIES},
        {"rules.ignoreShroud", KILN_RULES_IGNORE_SHROUD}, {"rules.ignoreBasePermissions", KILN_RULES_IGNORE_BASE_PERMISSIONS},
        {"rules.shroudFreeze", KILN_RULES_SHROUD_FREEZE}, {"rules.glideUnlimited", KILN_RULES_GLIDE_UNLIMITED},
        {"rules.glideBoost", KILN_RULES_GLIDE_BOOST}, {"rules.glideSteer", KILN_RULES_GLIDE_STEER},
        {"rules.freeCrafting", KILN_RULES_FREE_CRAFTING}, {"rules.keepConsumables", KILN_RULES_KEEP_CONSUMABLES},
        {"rules.flight", KILN_RULES_CHARACTER_FLIGHT}, {"rules.noclip", KILN_RULES_NOCLIP},
        // since 0.2.0-dev.32.2 (EMBER #12): more build-cursor refusals waived
        {"rules.ignoreTooFar", KILN_RULES_IGNORE_TOO_FAR}, {"rules.ignoreOccupied", KILN_RULES_IGNORE_OCCUPIED},
        {"rules.ignoreSurfaceAngle", KILN_RULES_IGNORE_SURFACE_ANGLE},
        {"rules.ignoreTerrainMaterial", KILN_RULES_IGNORE_TERRAIN_MATERIAL}, {"rules.ignoreWater", KILN_RULES_IGNORE_WATER},
        {"rules.noGlider", KILN_RULES_NO_GLIDER}};  // since 0.2.0-dev.32.12
    for (const auto& [n, bit] : flags)
        if (const uint32_t i = index_of(n); i != UINT32_MAX) S->rules.push_back(RuleField{i, Rule::Flag, bit});
    if (const uint32_t i = index_of("rules.buildCost"); i != UINT32_MAX) S->rules.push_back(RuleField{i, Rule::Cost, 0});
    if (const uint32_t i = index_of("rules.buildRefund"); i != UINT32_MAX) S->rules.push_back(RuleField{i, Rule::Refund, 0});
    if (const uint32_t i = index_of("rules.digDamage"); i != UINT32_MAX) S->rules.push_back(RuleField{i, Rule::Dig, 0});
    KilnGateKindDesc& d = S->desc;
    d.size = sizeof d, d.space = KILN_GATE_SPACE_INST;
    d.registry = KilnStr{schema::kCharacterStateRegistry, sizeof(schema::kCharacterStateRegistry) - 1};
    d.fields = schema::kCharacterStateFields, d.field_count = schema::kCharacterStateFieldCount;
    d.key_kind = schema::kCharacterStateKey, d.world_kind = KILN_WORLD_SERVER, d.side = schema::kCharacterStateSide;
    d.hold_point = KILN_GATE_POINT_PRE, d.user = S.get();
    d.resolve_key = &k_resolve, d.format_key = &k_format, d.key_alive = &k_alive, d.read = &k_read, d.read_json = &k_read_json;
    d.write = &k_write, d.action = &k_action, d.persist_key = &k_persist, d.match_key = &k_match;
    if (gate->register_kind(service, &d, &S->kind, &S->first) != KILN_OK) {
        if (why) *why = "the Gate refused the playerState kind";
        S.reset();
        return false;
    }
    S->table = std::make_unique<act::Table>(schema::kCharacterStateActions, schema::kCharacterStateActionCount);
    S->table->on(schema::kCharacterStateActAddExperience, &a_add_xp, nullptr);
    S->table->on(schema::kCharacterStateActGiveSkillPoints, &a_points, nullptr);
    S->table->on(schema::kCharacterStateActRespec, &a_respec, nullptr);
    S->table->on(schema::kCharacterStateActUnlock, &a_unlock, nullptr);
    S->table->on(schema::kCharacterStateActLock, &a_lock, nullptr);
    S->table->on(schema::kCharacterStateActGrantKnowledge, &a_grant, nullptr);
    S->table->on(schema::kCharacterStateActRevokeKnowledge, &a_revoke, nullptr);
    S->table->attach(actions, service, d, S->first);
    for (const auto& [name, attr] : kCreature)
        if (const uint32_t i = index_of(name); i != UINT32_MAX) {
            S->attr_index[attr] = i;
            const std::string claimed = std::string("creatureState.") + name;
            if (gate->header.size >= offsetof(KilnGateInternalApi, register_claim) + sizeof(gate->register_claim) && gate->register_claim)
                gate->register_claim(service, KilnStr{claimed.data(), claimed.size()}, S->first + i, &claim_map, nullptr);
        }
    return true;
}

void stop() {
    if (S && S->gate && S->kind) S->gate->unregister_kind(S->service, S->kind);
    S.reset();
}
bool started() { return S != nullptr; }
uint32_t field(std::string_view name) {
    const uint32_t i = S ? index_of(name) : UINT32_MAX;
    return i == UINT32_MAX ? 0 : S->first + i;
}

namespace {
// the knowledge requests kiln.knowledge answered: their layers, then their tickets
void settle_knowledge() {
    if (!S->be.knowledge_done) return;
    std::vector<std::pair<Poll, KnowledgeAnswer>> finished;
    {
        std::lock_guard l(S->mu);
        for (auto it = S->polls.begin(); it != S->polls.end();) {
            KnowledgeAnswer a;
            if (!S->be.knowledge_done(S->be.user, it->request, &a)) {
                ++it;
                continue;
            }
            finished.emplace_back(std::move(*it), std::move(a));
            it = S->polls.erase(it);
        }
    }
    for (auto& [poll, a] : finished) {
        const std::shared_ptr<Group>& g = poll.group;
        layer_knowledge(poll.layer, poll.item, poll.grant, a);
        if (a.applied) ++g->done;
        else if (g->refused.empty()) g->refused = "gate:refused: " + (a.why.empty() ? std::string("kiln.knowledge refused it") : a.why);
        if (a.applied && g->action >= 0) g->note = a.why;
        if (--g->remaining > 0 || !g->ticket) continue;
        std::string why;
        const uint32_t outcome = answer_of(*g, &why);
        if (g->action >= 0) {
            // done: the value changed. unchanged: it was that already. unconfirmed: a grant whose value did not read as set (on a
            // build where kiln.knowledge only queues it, before and after are not measured); the reason has its words
            const char* status = a.before != a.after ? "done" : poll.grant && !a.after ? "unconfirmed" : "unchanged";
            S->table->complete(S->gate, g->ticket, static_cast<uint32_t>(g->action), g->owner, g->key, step_now(), outcome,
                               outcome == KILN_GATE_APPLIED ? json{{"status", status}}.dump() : std::string(), why);
            continue;
        }
        KilnGateResult res{};
        res.size = sizeof res, res.ticket = g->ticket, res.step = step_now(), res.field = S->first + g->field, res.outcome = outcome;
        std::snprintf(res.reason, sizeof res.reason, "%s", why.c_str());
        S->gate->complete(g->ticket, &res);
    }
}
// removed mods whose list changes were in flight, or more than a service's queue took in one step: put back when the game
// finished them all. A character that left meanwhile gets it when it plays again in this session, as the Gate's own rows of an
// away key do
void settle_ended() {
    std::vector<std::shared_ptr<Layer>> ready;
    {
        std::lock_guard l(S->mu);
        if (S->ended.empty()) return;
        for (auto it = S->ended.begin(); it != S->ended.end();) {
            if ((*it)->flying) {
                ++it;
                continue;
            }
            ready.push_back(std::move(*it));
            it = S->ended.erase(it);
        }
    }
    for (auto& l : ready) {
        if (l->nodes.empty() && l->knowledge.empty()) continue;
        const KilnEntity e = entity_of(&l->key);
        std::string why;
        const PutBack r = e ? put_back(*l, e, &why) : PutBack::Unread;
        if (r == PutBack::Asked || r == PutBack::Refused) continue;
        std::lock_guard lock(S->mu);
        S->ended.push_back(std::move(l));
    }
}
}  // namespace

void pump() {
    if (!S) return;
    settle_knowledge();
    settle_ended();
}

void session_end() {
    if (!S) return;
    settle_knowledge();  // what the game did in the last step is answered as done, not dropped
    std::vector<std::shared_ptr<Group>> drop;
    {
        std::lock_guard l(S->mu);
        // one answer per ticket: a list write's several knowledge requests share one group
        std::set<const Group*> seen;
        for (auto& p : S->polls)
            if (seen.insert(p.group.get()).second) drop.push_back(p.group);
        S->polls.clear();
        S->layers.clear();
        S->ended.clear();
        S->sent.clear();
        S->kept.clear();
    }
    for (auto& g : drop) {
        if (!g->ticket) continue;
        if (g->action >= 0) {
            // an action (grantKnowledge, revokeKnowledge) answers through its table, as pump() does: its record in
            // kiln.gate.actions is answered too (it never stays pending there) and the result names the action's field
            S->table->complete(S->gate, g->ticket, static_cast<uint32_t>(g->action), g->owner, g->key, step_now(), KILN_GATE_DROPPED, {},
                               "gate:stale_key: the server world's session ended");
            continue;
        }
        KilnGateResult res{};
        res.size = sizeof res, res.ticket = g->ticket, res.outcome = KILN_GATE_DROPPED, res.field = S->first + g->field;
        std::snprintf(res.reason, sizeof res.reason, "gate:stale_key: the server world's session ended");
        S->gate->complete(g->ticket, &res);
    }
}

// ===================================================================================================== front-ends ==

void progression_done(KilnOwner owner, const KilnProgressionRequest& rq, const KilnProgressionResult& r) {
    if (!S || !owner || owner == S->service) return;
    KilnGateKey key;
    if (!entity_key(rq.entity, &key)) return;
    const uint64_t step = step_now();
    if (rq.op == KILN_PROG_OP_SET_LEVEL || rq.op == KILN_PROG_OP_SET_EXPERIENCE) {
        if (r.status != KILN_OK) return;
        const bool lvl = rq.op == KILN_PROG_OP_SET_LEVEL;
        const KilnContentValue before = vint(lvl ? r.before.level : r.before.experience), after = vint(lvl ? r.after.level : r.after.experience);
        const char* src = lvl ? "Progression.SetLevel" : "Progression.SetExperience";
        S->gate->note(owner, S->first + (lvl ? S->level : S->experience), &key, &before, &after, KILN_GATE_ONCE, KilnStr{src, std::strlen(src)});
        return;
    }
    uint32_t index = UINT32_MAX;
    json args = json::object();
    const char* src = "Progression";
    switch (rq.op) {
        case KILN_PROG_OP_ADD_EXPERIENCE: index = schema::kCharacterStateActAddExperience, args = {{"amount", rq.value}, {"source", rq.source}}, src = "Progression.AddExperience"; break;
        case KILN_PROG_OP_GIVE_POINTS: index = schema::kCharacterStateActGiveSkillPoints, args = {{"points", rq.value}}, src = "Progression.GiveSkillPoints"; break;
        case KILN_PROG_OP_RESPEC: index = schema::kCharacterStateActRespec, src = "Progression.Respec"; break;
        case KILN_PROG_OP_UNLOCK: index = schema::kCharacterStateActUnlock, args = {{"node", rq.node}, {"force", (rq.flags & KILN_PROG_FORCE) != 0}}, src = "Progression.Unlock"; break;
        case KILN_PROG_OP_LOCK: index = schema::kCharacterStateActLock, args = {{"node", rq.node}, {"force", (rq.flags & KILN_PROG_FORCE) != 0}}, src = "Progression.Lock"; break;
        default: return;
    }
    S->table->noted(owner, index, key, step, args.dump(), r.status == KILN_OK ? progression_receipt(rq.op, r) : std::string(), src,
                    r.status == KILN_OK ? KILN_GATE_APPLIED : KILN_GATE_REFUSED, r.status == KILN_OK ? std::string_view() : std::string_view(r.reason));
}

void knowledge_done(KilnOwner owner, KilnEntity e, uint32_t id, uint32_t value, bool revoke, bool ok, std::string_view why) {
    if (!S || !owner || owner == S->service) return;
    KilnGateKey key;
    if (!entity_key(e, &key)) return;
    json args = {{"id", id}};
    if (!revoke) args["value"] = value;
    S->table->noted(owner, revoke ? schema::kCharacterStateActRevokeKnowledge : schema::kCharacterStateActGrantKnowledge, key, step_now(),
                    args.dump(), ok ? "{\"status\":\"done\"}" : "", revoke ? "Knowledge.Revoke" : "Knowledge.Grant",
                    ok ? KILN_GATE_APPLIED : KILN_GATE_REFUSED, why);
}

void rules_set(KilnOwner owner, KilnEntity e, const KilnRulesPlayer& before, const KilnRulesPlayer& after) {
    if (!S || !owner || owner == S->service) return;
    KilnGateKey key;
    if (!entity_key(e, &key)) return;
    for (const RuleField& r : S->rules) {
        KilnContentValue b{}, a{};
        switch (r.kind) {
            case Rule::Flag: b = vbool((before.flags & r.bit) != 0), a = vbool((after.flags & r.bit) != 0); break;
            case Rule::Cost: b = vflt(before.build_cost), a = vflt(after.build_cost); break;
            case Rule::Refund: b = vflt(before.build_refund), a = vflt(after.build_refund); break;
            case Rule::Dig: b = vflt(before.dig_damage), a = vflt(after.dig_damage); break;
        }
        if (b.i == a.i && b.f == a.f) continue;
        S->gate->note(owner, S->first + r.index, &key, &b, &a, KILN_GATE_ONCE, KilnStr{"Rules.Set", 9});
    }
}

}  // namespace kiln::gate_players

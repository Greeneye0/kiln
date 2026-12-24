// SPDX-License-Identifier: MIT
// gate: binder playerState (the Gate's character-keyed instance kind over kiln.progression, kiln.knowledge and kiln.rules)
//
// The playerState binder (gate_players.h). Portable C++20 with no Windows dependency: its game access is the Backend's
// (gate_players_live.cpp in kiln-players.dll, fakes in tests/gate_players_test.cpp).
#include "gate_players.h"
#include "gate_ledger.h"
#include "kiln_players_gate_internal.h"

#include <algorithm>
#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <deque>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <tuple>
#include <utility>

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

bool list_op(std::string_view text, const std::vector<uint32_t>& now, const std::set<uint32_t>& open, std::vector<uint32_t>* add,
             std::vector<uint32_t>* remove, std::string* why) {
    add->clear(), remove->clear();
    const json j = json::parse(text.begin(), text.end(), nullptr, false);
    auto ids = [&](const json& a, std::vector<uint32_t>* out, std::set<uint32_t>* in) {
        if (!a.is_array()) return false;
        for (const auto& v : a) {
            if (!v.is_number_unsigned() && !(v.is_number_integer() && v.get<int64_t>() > 0)) return false;
            const uint64_t x = v.get<uint64_t>();
            if (x == 0 || x > 0xffffffffull) return false;
            if (in->insert(static_cast<uint32_t>(x)).second) out->push_back(static_cast<uint32_t>(x));
        }
        return true;
    };
    const std::set<uint32_t> have(now.begin(), now.end());
    std::vector<uint32_t> a, r;
    std::set<uint32_t> in_a, in_r;
    if (j.is_array()) {
        if (!ids(j, &a, &in_a)) return *why = "gate:range: a list of ids (whole numbers 1..4294967295)", false;
        r = now;
        for (uint32_t x : open)
            if (!have.count(x)) r.push_back(x);
    } else {
        if (!j.is_object() || j.empty()) return *why = "gate:range: a list op is [ids], {\"add\": [ids]} or {\"remove\": [ids]}", false;
        for (auto it = j.begin(); it != j.end(); ++it)
            if (it.key() != "add" && it.key() != "remove")
                return *why = "gate:range: a list op takes add and remove only (not " + it.key() + ")", false;
        if (j.contains("add") && !ids(j["add"], &a, &in_a)) return *why = "gate:range: add is a list of ids", false;
        if (j.contains("remove") && !ids(j["remove"], &r, &in_r)) return *why = "gate:range: remove is a list of ids", false;
    }
    for (uint32_t x : a)
        if (!have.count(x) || open.count(x)) add->push_back(x);
    for (uint32_t x : r)
        if ((have.count(x) || open.count(x)) && !in_a.count(x)) remove->push_back(x);
    return true;
}

// ========================================================================================================= binder ==

namespace {

enum class Rule { Flag, Cost, Refund, Dig };
struct RuleField {
    uint32_t index = 0;
    uint32_t store_field = 0;  // KILN_RULES_FIELD_* (0..22)
    Rule kind = Rule::Flag;
    uint32_t bit = 0;
    const char* name = "";
};

// Per-character Gate rules layer kept for the session so Gate ONCE writes and active holds re-project cleanly across
// relogs (new entity ids or reused entity ids) and clear back to `below` on revert without resurrecting stale values.
struct CharRules {
    KilnRulesGateLayer layer{sizeof(KilnRulesGateLayer), 0, 0, 0, 0, {1.0f, 1.0f, 1.0f}, {1.0f, 1.0f, 1.0f}, 0};
    uint32_t saved_below_mask = 0;  // bit i (0..22): saved_below[i] holds the below value remembered for revert matching
    uint32_t once_mask = 0;         // bit i (0..22): a Gate ONCE write owns saved_below[i]
    double saved_below[KILN_RULES_FIELD_COUNT] = {};
    bool empty() const { return layer.present_mask == 0 && saved_below_mask == 0; }
};
struct BoundRule {
    KilnEntity entity = 0;
    uint64_t place = 0;   // session_stamp (else entity): distinguishes same-entity-id relogs
    uint32_t handle = 0;  // connection handle tagged onto ent.gate.owner_handle
};
using CharPair = std::pair<uint64_t, uint64_t>;

// ---- list changes (gate_ledger.h: what each entry held before any mod, and every change since) ----
// A mod's list changes of one character's nodes or knowledge. By mod, not by owner, as the Gate's own list row is: a reload
// gives the mod a new owner, whose removal puts back what it changed before the reload too.
struct Layer {
    uint64_t id = 0;              // its ops' name in the ledger
    uint32_t flying = 0;          // its requests the game has not finished: they may still change the list
    std::weak_ptr<struct Job> job;  // the mod was removed: its list on its way back
};
// A removed mod's list on its way back
struct Job {
    std::shared_ptr<Layer> layer;
    uint64_t ticket = 0;          // the Gate's revert, answered once (0: answered, or none)
    std::vector<uint32_t> todo;   // what is still to ask, its last change first: a node goes before the one it hangs on
    uint32_t asked = 0;           // entries whose put-back the game has not finished
    uint32_t total = 0;
    std::vector<uint32_t> kept;   // what the game refused to put back (why: the first reason); asked again when others moved
    uint64_t moved = 0;
    uint32_t rounds = 0;
    std::string why;
};
// Requests one step's put-backs may ask of one character: no more than half of what each service queues, the mods' own calls of
// the step go on (kiln.progression 256, kiln.knowledge 4096)
constexpr uint32_t kNodeRoom = 128, kKnowledgeRoom = 2048;
struct Held {
    ledger::Entry e;
    uint32_t flying = 0;          // requests on it the game has not finished: one change of an entry at a time
    std::shared_ptr<Job> back;    // they are this removal's
    uint64_t place = 0, moved = 0;  // at that ask: the character's session, and how often the book had moved
    uint64_t asked = 0;           // the step they were asked in: what they read was the game's then
    uint32_t tries = 0;
    std::string refused;
};
struct Group;
// A list change that waits for the game's answer to another one of the same entry: it finds what that one left
struct Wait {
    std::shared_ptr<Group> group;
    std::shared_ptr<Layer> layer;
    uint32_t id = 0;
    bool add = false;
};
// A list write that waits for the character's record: the record replaces the lists a joining character starts with
struct Early {
    std::shared_ptr<Group> group;
    std::shared_ptr<Layer> layer;
    std::string json;
};
// one character's nodes, or its knowledge, as far as mods' lists changed it. Tick thread
struct Book {
    KilnGateKey key{};
    uint32_t field = 0;
    std::map<uint32_t, Held> held;
    std::map<std::string, std::shared_ptr<Layer>> layers;  // by mod
    std::vector<std::shared_ptr<Job>> jobs;
    std::vector<Wait> waits;
    std::vector<Early> early;
    std::set<uint32_t> others;    // nodes: bought ones no list changed, at the last read (all gone: the character was reset)
    uint64_t place = 0;           // nodes: the character's session at the last read (a respec answered after it left finds it)
    uint64_t moved = 0;           // node changes the game made, for lists or not: what it refused before may go now
    uint64_t shape = 0;           // nodes: the levels at the last read (a hash), to see the character's own changes move them
    bool look = false;            // read the nodes again: something changed them
    bool blind = false;           // knowledge: the game's own grants were not told while a list held some (Backend::knowledge_tell)
};
// one in-flight Gate write or action the game finishes later
struct Group {
    uint64_t ticket = 0;
    uint32_t field = 0;          // kind-local index (value and list writes), or
    int32_t action = -1;         // the action's table index
    KilnOwner owner = 0;
    KilnGateKey key{};
    KilnEntity entity = 0;
    int remaining = 0;           // requests the game has not finished, and list changes that wait
    std::string refused;         // the first refusal
    std::string note;            // an action's: what the service said of a change it made (fewer points, forced, no change)
    std::string receipt;         // an action's
    KilnContentValue after{};    // a value write's: what was read after it
    uint32_t done = 0;           // requests that went through
    uint32_t total = 0;          // a list write's: the changes asked
    bool unread = false;         // the game has the change waiting, and the character was gone before anyone saw it made
    int64_t asked = 0;           // a value write's value (the game may keep another: CLAMPED)
};
struct Pend {  // one kiln.progression request: a Group's, a list change's (book), or a removal's put-back (book, no group)
    std::shared_ptr<Group> group;
    std::shared_ptr<Book> book;
    std::shared_ptr<Layer> layer;  // the mod whose list change it is
    uint32_t item = 0;             // the node
    bool add = false;              // its unlock (else its lock)
};
struct Poll {  // one kiln.knowledge request, as Pend, polled until kiln.knowledge finished it
    uint64_t request = 0;
    std::shared_ptr<Group> group;
    std::shared_ptr<Book> book;
    std::shared_ptr<Layer> layer;
    uint32_t item = 0;             // the knowledge id
    uint32_t op = 0, value = 0;    // as asked
};
using BookKey = std::tuple<uint64_t, uint64_t, uint32_t>;  // (key words, field)

struct State {
    const KilnGateInternalApi* gate = nullptr;
    KilnOwner service = 0;
    Backend be;
    KilnGateKindDesc desc{};
    uint32_t kind = 0, first = 0;
    std::unique_ptr<act::Table> table;
    std::vector<KilnGateFieldDesc> fields;
    uint32_t level = 0, experience = 0, needed = 0, points = 0, points_total = 0, nodes = 0, knowledge = 0;
    std::vector<RuleField> rules;
    uint32_t attr_index[6] = {UINT32_MAX, UINT32_MAX, UINT32_MAX, UINT32_MAX, UINT32_MAX, UINT32_MAX};  // KILN_ATTR_* -> field
    std::mutex mu;  // a leaf: accounts, the dedupe of held writes (never across a Gate call)
    std::map<std::pair<uint64_t, uint64_t>, uint64_t> accounts;
    // tick thread: the lists' books, the knowledge requests (in the game's order) and the groups to answer at the next pump
    std::map<BookKey, std::shared_ptr<Book>> books;
    std::deque<Poll> polls;
    std::vector<std::shared_ptr<Group>> finished;
    uint64_t layer_ids = 0, seq = 0;
    bool telling = false;  // kiln.knowledge tells the game's own grants (Backend::knowledge_tell)
    std::map<std::pair<KilnEntity, uint32_t>, std::pair<int64_t, uint64_t>> sent;  // (entity, field) -> (value, step)
    // (entity, field) -> (asked, kept): the last request of a value the game kept another value of (the level cap)
    std::map<std::pair<KilnEntity, uint32_t>, std::pair<int64_t, int64_t>> kept;
    // tick thread: character-keyed Gate rules layers projected onto whichever entity plays the character now
    std::map<CharPair, CharRules> char_rules;
    std::map<CharPair, BoundRule> rules_bound;
    std::map<KilnEntity, CharPair> rules_entity_char;
    uint64_t last_rules_ext_rev = UINT64_MAX;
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

bool use_rules_store() {
    return S && S->be.rules_effective && S->be.rules_below_gate && S->be.rules_set_gate_field && S->be.rules_set_gate_layer;
}
uint32_t handle_of(KilnEntity e) { return S && S->be.handle_of ? S->be.handle_of(S->be.user, e) : 0; }
uint64_t place_of(KilnEntity e);
KilnContentValue rule_value_cv(const RuleField& r, const KilnRulesPlayer& p) {
    switch (r.kind) {
        case Rule::Flag: return vbool((p.flags & r.bit) != 0);
        case Rule::Cost: return vflt(p.build_cost);
        case Rule::Refund: return vflt(p.build_refund);
        case Rule::Dig: return vflt(p.dig_damage);
    }
    return KilnContentValue{};
}
double rule_value_d(const RuleField& r, const KilnRulesPlayer& p) {
    switch (r.kind) {
        case Rule::Flag: return (p.flags & r.bit) != 0 ? 1.0 : 0.0;
        case Rule::Cost: return static_cast<double>(p.build_cost);
        case Rule::Refund: return static_cast<double>(p.build_refund);
        case Rule::Dig: return static_cast<double>(p.dig_damage);
    }
    return 0.0;
}
bool rule_same(const RuleField& r, double a, double b) {
    return r.kind == Rule::Flag ? (a != 0.0) == (b != 0.0) : static_cast<float>(a) == static_cast<float>(b);
}
void sync_char_layer_from_store(CharPair cp, KilnEntity e) {
    if (!S->be.rules_get_gate_layer) return;
    auto crit = S->char_rules.find(cp);
    if (crit == S->char_rules.end()) return;
    KilnRulesGateLayer cur{};
    cur.size = sizeof cur;
    if (S->be.rules_get_gate_layer(S->be.user, e, &cur) != KILN_OK) return;
    CharRules& cr = crit->second;
    cr.layer = cur;
    cr.once_mask &= cur.present_mask;
    cr.saved_below_mask &= cur.present_mask;
    if (cr.layer.present_mask == 0) {
        if (auto bit = S->rules_bound.find(cp); bit != S->rules_bound.end()) {
            S->rules_entity_char.erase(bit->second.entity);
            S->rules_bound.erase(bit);
        }
    }
    if (cr.empty()) S->char_rules.erase(crit);
}
void detach_rules_entity(KilnEntity e) {
    auto eit = S->rules_entity_char.find(e);
    if (eit == S->rules_entity_char.end()) return;
    const CharPair cp = eit->second;
    S->rules_entity_char.erase(eit);
    if (auto bit = S->rules_bound.find(cp); bit != S->rules_bound.end() && bit->second.entity == e) S->rules_bound.erase(bit);
    S->be.rules_set_gate_layer(S->be.user, e, nullptr);
}
void ensure_char_rules_bound(const KilnGateKey& key, KilnEntity e) {
    if (!use_rules_store() || !e) return;
    const CharPair cp{key.a, key.b};
    const uint64_t pl = place_of(e);
    const uint32_t h = handle_of(e);
    if (auto eit = S->rules_entity_char.find(e); eit != S->rules_entity_char.end() && eit->second != cp) detach_rules_entity(e);
    if (auto bit = S->rules_bound.find(cp); bit != S->rules_bound.end()) {
        if (bit->second.entity == e && bit->second.place == pl && bit->second.handle == h) {
            sync_char_layer_from_store(cp, e);
            return;
        }
        const KilnEntity old_e = bit->second.entity;
        S->rules_bound.erase(bit);
        if (auto oit = S->rules_entity_char.find(old_e); oit != S->rules_entity_char.end() && oit->second == cp) {
            S->rules_entity_char.erase(oit);
            if (old_e != e) S->be.rules_set_gate_layer(S->be.user, old_e, nullptr);
        }
    }
    auto crit = S->char_rules.find(cp);
    if (crit != S->char_rules.end() && crit->second.layer.present_mask != 0) {
        crit->second.layer.owner_handle = h;
        S->rules_bound[cp] = BoundRule{e, pl, h};
        S->rules_entity_char[e] = cp;
        S->be.rules_set_gate_layer(S->be.user, e, &crit->second.layer);
        sync_char_layer_from_store(cp, e);
    }
}
void sync_char_rules() {
    if (!use_rules_store() || (S->rules_bound.empty() && S->char_rules.empty())) return;
    const bool have_rev = S->be.rules_external_rev != nullptr;
    const uint64_t rev = have_rev ? S->be.rules_external_rev(S->be.user) : 0;
    const bool need_layer_sync = !have_rev || rev != S->last_rules_ext_rev;
    std::vector<KilnEntity> to_detach;
    std::vector<std::pair<CharPair, KilnEntity>> to_sync;
    std::vector<std::pair<KilnGateKey, KilnEntity>> to_bind;
    if (S->be.live_chars) {
        constexpr size_t kCap = 64;
        LiveChar live_buf[kCap];
        const size_t live_n = S->be.live_chars(S->be.user, live_buf, kCap);
        auto find_live = [&](CharPair cp) -> const LiveChar* {
            for (size_t i = 0; i < live_n; ++i)
                if (live_buf[i].a == cp.first && live_buf[i].b == cp.second) return &live_buf[i];
            return nullptr;
        };
        for (const auto& [cp, br] : S->rules_bound) {
            const LiveChar* lc = find_live(cp);
            if (!lc || lc->entity != br.entity || lc->place != br.place || lc->handle != br.handle)
                to_detach.push_back(br.entity);
            else if (need_layer_sync) to_sync.emplace_back(cp, lc->entity);
        }
        for (KilnEntity e : to_detach) detach_rules_entity(e);
        for (const auto& [cp, e] : to_sync) sync_char_layer_from_store(cp, e);
        for (size_t i = 0; i < live_n; ++i) {
            const CharPair cp{live_buf[i].a, live_buf[i].b};
            if (S->rules_bound.count(cp)) continue;
            const auto crit = S->char_rules.find(cp);
            if (crit != S->char_rules.end() && crit->second.layer.present_mask != 0)
                to_bind.emplace_back(key_of_words(cp.first, cp.second), live_buf[i].entity);
        }
    } else {
        for (const auto& [cp, br] : S->rules_bound) {
            const KilnGateKey k = key_of_words(cp.first, cp.second);
            const KilnEntity live = entity_of(&k);
            if (live != br.entity || (live != 0 && (place_of(live) != br.place || handle_of(live) != br.handle)))
                to_detach.push_back(br.entity);
            else if (live != 0 && need_layer_sync) to_sync.emplace_back(cp, live);
        }
        for (KilnEntity e : to_detach) detach_rules_entity(e);
        for (const auto& [cp, e] : to_sync) sync_char_layer_from_store(cp, e);
        for (const auto& [cp, cr] : S->char_rules) {
            if (cr.layer.present_mask == 0 || S->rules_bound.count(cp)) continue;
            const KilnGateKey k = key_of_words(cp.first, cp.second);
            if (const KilnEntity live = entity_of(&k)) to_bind.emplace_back(k, live);
        }
    }
    for (const auto& [k, live] : to_bind) ensure_char_rules_bound(k, live);
    // Keep the revision read before syncing so a concurrent mod-thread set_by / revoke_owner bump is never swallowed.
    if (have_rev) S->last_rules_ext_rev = rev;
}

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
        if (use_rules_store()) {
            ensure_char_rules_bound(*key, e);
            if (S->be.rules_effective(S->be.user, e, &p) != KILN_OK) return KILN_ERR_UNAVAILABLE;
            *out = rule_value_cv(*r, p);
            return KILN_OK;
        }
        if (!S->be.rules_get || S->be.rules_get(S->be.user, e, &p) != KILN_OK) return KILN_ERR_UNAVAILABLE;
        *out = rule_value_cv(*r, p);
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

// ---- the books ----
std::string mod_of(KilnOwner owner) {
    KilnGateOwnerInfo i{};
    i.size = sizeof i;
    const KilnResult rc = S->gate->owner_info(owner, &i);  // a revoked owner's mod is still known
    return (rc == KILN_OK || rc == KILN_ERR_REVOKED) && i.mod[0] ? std::string(i.mod) : "owner " + std::to_string(owner);
}
std::shared_ptr<Book> book_at(uint64_t a, uint64_t b, uint32_t field) {
    const auto it = S->books.find(BookKey{a, b, field});
    return it == S->books.end() ? nullptr : it->second;
}
// The game's own grants are asked for while a mod's list holds knowledge of some character, and only then
void tell(bool on) {
    if (S->telling == on) return;
    const bool went = S->be.knowledge_tell && S->be.knowledge_tell(S->be.user, on);
    S->telling = on && went;
}
void tell_while_held() {
    if (S->telling && std::none_of(S->books.begin(), S->books.end(), [](const auto& b) { return b.second->field == S->knowledge && !b.second->held.empty(); }))
        tell(false);
}
// The character's lists are in the game: it plays and its record arrived (the record replaces what a joining character
// starts with, so a change before it would be lost, and nothing read before it is the character's)
bool loaded(KilnEntity e) { return e && (!S->be.loaded || S->be.loaded(S->be.user, e)); }
// the session a character's put-back was asked in
uint64_t place_of(KilnEntity e) {
    uint64_t stamp = 0;
    return S->be.session_stamp && S->be.session_stamp(S->be.user, e, &stamp) ? stamp : e;
}
// an entry no mod's list says anything of any more is the character's own
void forget(Book& b, uint32_t id) {
    const auto it = b.held.find(id);
    if (it != b.held.end() && !it->second.flying && it->second.e.ops.empty() && it->second.e.base == it->second.e.value) b.held.erase(it);
}
struct View {  // what the game holds now
    KilnEntity e = 0;
    std::map<uint32_t, KilnSkillNodeState> nodes;
};
bool look(Book& b, KilnEntity e, View* v) {
    v->e = e;
    if (b.field != S->nodes) return true;  // knowledge is read entry by entry
    std::vector<KilnSkillNodeState> list;
    if (!S->be.nodes || S->be.nodes(S->be.user, e, &list) != KILN_OK) return false;
    b.look = false, b.place = place_of(e);
    for (const auto& n : list) v->nodes[n.id] = n;
    // the player bought or reset nodes, or a mod's own call changed them: a put-back the game refused (a node whose parent was
    // gone) may go now, as after a list's change
    uint64_t shape = 14695981039346656037ull;
    for (const auto& [id, n] : v->nodes) shape = (shape ^ (uint64_t{id} << 32 | n.level)) * 1099511628211ull;
    if (shape != b.shape) b.shape = shape, ++b.moved;
    // Every bought node that no list changed is gone: the character was reset (the game's or a mod's), and a node a list had
    // changed before is nobody's any more. A list that took every node leaves no such trace: its own are held here
    bool had = false, has = false;
    for (uint32_t id : b.others)
        if (!b.held.count(id)) had = true, has |= v->nodes.count(id) != 0;
    const bool reset = had && !has;
    b.others.clear();
    for (const auto& [id, n] : v->nodes)
        if (n.cost && !b.held.count(id)) b.others.insert(id);
    for (auto it = b.held.begin(); it != b.held.end();) {
        auto& [id, h] = *it++;  // forget() may erase this one
        if (h.flying) continue;
        if (reset) h.e.own(ledger::exactly(0));
        const auto n = v->nodes.find(id);
        if (n != v->nodes.end()) h.e.most = std::max<uint32_t>(n->second.max_level, 1);
        h.e.seen(n == v->nodes.end() ? 0 : std::max<uint32_t>(n->second.level, 1));
        forget(b, id);
    }
    return true;
}
// Entry id as the game holds it now; none of its requests may be on their way. nullptr: it does not read
Held* hold(Book& b, const View& v, uint32_t id) {
    const auto known = b.held.find(id);
    if (b.field == S->nodes) {
        if (known != b.held.end()) return &known->second;  // look() read it
        Held& h = b.held[id];
        const auto n = v.nodes.find(id);
        if (n == v.nodes.end()) return &h;
        h.e.most = std::max<uint32_t>(n->second.max_level, 1);
        h.e.base = h.e.value = std::max<uint32_t>(n->second.level, 1);
        return &h;
    }
    uint32_t value = 0, type = 0;
    const KilnResult rc = S->be.knowledge_get ? S->be.knowledge_get(S->be.user, v.e, id, &value, &type) : KILN_ERR_UNAVAILABLE;
    if (rc != KILN_OK && rc != KILN_ERR_NOT_FOUND) return nullptr;  // no such entry: its request says so
    Held& h = known == b.held.end() ? b.held[id] : known->second;
    h.e.flags = type == KILN_KNOW_FLAGS;
    h.e.most = type == KILN_KNOW_BOOL ? 1 : ledger::kMost;
    h.e.seen(value);
    return &h;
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
// a list write that went through in part says how much
std::string in_part(const Group& g) {
    return g.done && g.total > 1 ? " (" + std::to_string(g.done) + " of " + std::to_string(g.total) + " list changes went through)" : std::string();
}
// A finished write's or action's outcome and its reason. Refused wins
uint32_t answer_of(const Group& g, std::string* reason) {
    if (!g.refused.empty()) {
        *reason = g.refused + in_part(g);
        return KILN_GATE_REFUSED;
    }
    if (g.unread) return *reason = "gate:uncertain: " + g.note, KILN_GATE_UNCERTAIN;
    return *reason = g.note, KILN_GATE_APPLIED;
}
void complete(uint64_t ticket, uint32_t field, uint32_t outcome, const KilnContentValue& after, std::string_view why) {
    KilnGateResult res{};
    res.size = sizeof res, res.ticket = ticket, res.step = step_now(), res.field = S->first + field, res.outcome = outcome, res.after = after;
    std::snprintf(res.reason, sizeof res.reason, "%.*s", static_cast<int>(why.size()), why.data());
    S->gate->complete(ticket, &res);
}
// every request of the write or action is finished: its ticket's one answer. An action answers through its table: its record in
// kiln.gate.actions is answered too. Never inside the binder's own write or action call: that one answers itself
void answer(Group& g) {
    if (!g.ticket) return;
    const uint64_t ticket = std::exchange(g.ticket, 0);
    std::string why;
    uint32_t outcome = answer_of(g, &why);
    if (g.action >= 0) {
        S->table->complete(S->gate, ticket, static_cast<uint32_t>(g.action), g.owner, g.key, step_now(), outcome,
                           outcome == KILN_GATE_APPLIED ? g.receipt : std::string(), why);
        return;
    }
    // the game kept another value than the one asked (SET_LEVEL within the level cap): CLAMPED with it (review of G8)
    if (outcome == KILN_GATE_APPLIED && g.after.type != KILN_CV_NONE && g.after.i != g.asked) {
        outcome = KILN_GATE_CLAMPED;
        why = "gate:range: the game kept " + std::to_string(g.after.i) + " (asked " + std::to_string(g.asked) + ")";
    }
    complete(ticket, g.field, outcome, g.after, why);
}
// one request, or one list change that waited, of the group is finished
void part(const std::shared_ptr<Group>& g) {
    if (--g->remaining == 0 && g->ticket) S->finished.push_back(g);
}
void answer_finished() {
    for (const auto& g : std::exchange(S->finished, {})) answer(*g);
}
// the world is gone before the game answered all of the group's changes
void drop(const std::shared_ptr<Group>& g, const char* why) {
    if (!g || !g->ticket) return;
    const uint64_t ticket = std::exchange(g->ticket, 0);
    if (g->action >= 0)
        S->table->complete(S->gate, ticket, static_cast<uint32_t>(g->action), g->owner, g->key, step_now(), KILN_GATE_DROPPED, {}, why);
    else complete(ticket, g->field, KILN_GATE_DROPPED, KilnContentValue{}, why + in_part(*g));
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

// ---- what the game did to an entry ----
// A list change's request is finished. `c`: what the game made of it (nullptr: nothing)
void changed(Book& b, uint32_t id, Held& h, const std::shared_ptr<Layer>& l, const ledger::Change* c) {
    --h.flying, --l->flying;
    if (c) {
        h.e.by(l->id, ++S->seq, *c);
        if (const auto j = l->job.lock()) j->todo.insert(j->todo.begin(), id);  // the mod was removed meanwhile: this goes back first
    }
    forget(b, id);
}
// Every request of a removal's put-back of one entry is finished
void went_back(Book& b, uint32_t id, Held& h) {
    const auto j = std::move(h.back);
    h.back = nullptr;
    --j->asked;
    std::string why = std::exchange(h.refused, {});
    if (h.e.due() == h.e.value) return h.tries = 0, forget(b, id);
    // Not there yet. The game or the player changed the entry in between, the character left, or other nodes moved that this one
    // hangs on: asked again. Refused with nothing changed since: it stays, and the Gate's row says why
    const KilnEntity e = entity_of(&b.key);
    const bool again = why.empty() ? ++h.tries < 64 : !e || place_of(e) != h.place || (b.moved != h.moved && ++h.tries < 64);
    if (again) return j->todo.push_back(id);
    h.tries = 0;
    j->kept.push_back(id);
    if (j->why.empty()) j->why = why.empty() ? "the game keeps changing it" : why;
}
// A respec the program made in step `applied` (UINT64_MAX: not known): nothing a list gave before it is there any more
void respecced(Book& b, uint64_t applied) {
    b.look = true;
    b.others.clear();
    for (auto it = b.held.begin(); it != b.held.end();) {
        const uint32_t id = it->first;
        Held& h = (it++)->second;
        // its answer comes two steps after the program made it: a request on its way that read the entry since found it
        // respecced, and what it read then is the character's own
        h.e.own(ledger::exactly(h.flying && h.asked > applied ? h.e.value : 0));
        forget(b, id);
    }
}
// The character's own changes: the game's, or a mod's one-shot call. No removal takes them back. applied: the step the program
// made it in (UINT64_MAX: not known)
void own_node(const KilnGateKey& key, uint32_t op, uint32_t node, uint64_t applied) {
    const auto b = book_at(key.a, key.b, S->nodes);
    if (!b) return;
    b->look = true;
    if (op == KILN_PROG_OP_RESPEC) return respecced(*b, applied);
    if (op == KILN_PROG_OP_LOCK) b->others.erase(node);
    const auto it = b->held.find(node);
    if (it == b->held.end()) return;
    it->second.e.own(op == KILN_PROG_OP_LOCK ? ledger::lower(1, it->second.e.most) : ledger::raise(1, it->second.e.most));
    forget(*b, node);
}
void own_knowledge(const KilnGateKey& key, uint32_t id, uint32_t op, uint32_t value) {
    const auto b = book_at(key.a, key.b, S->knowledge);
    const auto it = b ? b->held.find(id) : decltype(b->held.find(id)){};
    if (!b || it == b->held.end()) return;
    ledger::Entry& e = it->second.e;
    const bool one = e.flags && value < 32;
    if (op == KILN_KNOW_OP_SET) e.own(ledger::exactly(value));
    else if (op == KILN_PLAYERS_GATE_KNOW_AT_LEAST) e.own(e.flags ? ledger::bits(value) : ledger::at_least(value, e.most));
    else if (op == KILN_KNOW_OP_GRANT) e.own(one ? ledger::bits(1u << value) : ledger::raise(e.most == 1 ? 1 : value, e.most));
    else e.own(one ? ledger::bits(0, 1u << value) : ledger::exactly(0));
    forget(*b, id);
}

// ---- progression requests ----
void KILN_CALL on_prog(const KilnProgressionResult* r, void* user) {
    std::unique_ptr<Pend> p(static_cast<Pend*>(user));
    if (!S || !p) return;
    const std::string why = r->reason[0] ? r->reason : "the game did not take the change";
    if (p->book) {
        Book& b = *p->book;
        Held& h = b.held[p->item];
        const uint32_t was = h.e.value;
        const ledger::Change c = !p->add ? ledger::lower(1, h.e.most) : was ? ledger::raise(1, h.e.most) : ledger::give(1);
        if (r->applied) h.e.value = p->add ? was + 1 : was ? was - 1 : 0, ++b.moved;
        b.look = true;
        if (p->layer) {
            changed(b, p->item, h, p->layer, r->applied ? &c : nullptr);
        } else {
            if (!r->applied && h.refused.empty()) h.refused = why;
            if (--h.flying == 0) went_back(b, p->item, h);
        }
    }
    if (!p->group) return;
    Group& g = *p->group;
    const bool read = (r->after.flags & KILN_PROG_HAS_LEVEL) != 0;  // the level and experience after it were read
    if (g.action < 0 && (g.field == S->level || g.field == S->experience)) {  // it arrived: a hold may send it again
        const int64_t after = g.field == S->level ? r->after.level : r->after.experience;
        std::lock_guard l(S->mu);
        S->sent.erase({g.entity, g.field});
        // the game kept another value (SET_LEVEL within the cap): a hold of the same value is answered CLAMPED while the game
        // still holds that one, not sent again (each SET_LEVEL zeroes the experience into the level)
        if (r->status == KILN_OK && read && after != g.asked) S->kept[{g.entity, g.field}] = {g.asked, after};
        else S->kept.erase({g.entity, g.field});
        if (read) g.after = vint(after);
    }
    if (g.action >= 0 && (r->status == KILN_OK || r->applied)) own_node(g.key, r->op, p->item, UINT64_MAX);
    if (r->status == KILN_OK) {
        ++g.done;
        if (g.action >= 0 && r->reason[0]) g.note = r->reason;
        // points go through the game's knowledge queue, which drops them when the character or the world is gone first; every
        // other change was made when the program ran
        g.unread = r->op == KILN_PROG_OP_GIVE_POINTS && !r->after.size;
    } else if (g.refused.empty()) {
        g.refused = "gate:refused: " + why;
    }
    if (g.action >= 0) g.receipt = progression_receipt(r->op, *r);
    if (--g.remaining == 0) answer(g);
}
// one progression request; false: refused at once (why, full: the queue takes no more now)
bool submit(KilnEntity e, Pend&& pend, uint32_t op, uint32_t value, uint32_t flags, uint32_t source, std::string* why, bool* full = nullptr) {
    KilnProgressionRequest rq{};
    rq.size = sizeof rq;
    rq.op = op, rq.entity = e, rq.value = value, rq.node = pend.item, rq.flags = flags, rq.source = source;
    rq.callback = &on_prog;
    auto p = std::make_unique<Pend>(std::move(pend));
    rq.user = p.get();
    uint64_t id = 0;
    const KilnResult rc = S->be.submit ? S->be.submit(S->be.user, rq, &id) : KILN_ERR_UNAVAILABLE;
    if (rc == KILN_OK) return p.release(), true;  // on_prog takes it back
    if (full) *full = rc == KILN_ERR_BUFFER_TOO_SMALL;
    *why = rc == KILN_ERR_NOT_FOUND ? away()
         : rc == KILN_ERR_BUFFER_TOO_SMALL ? "gate:queue_full: kiln.progression has 256 requests waiting"
         : rc == KILN_ERR_INVALID_ARGUMENT ? "gate:range: kiln.progression refused the value"
                                          : "gate:unmapped: kiln.progression cannot change this on this build";
    return false;
}
// one knowledge request, polled by pump; false: refused at once (why, full)
bool submit_knowledge(KilnEntity e, Poll&& poll, std::string* why, bool* full = nullptr) {
    const KilnResult rc = S->be.knowledge_change ? S->be.knowledge_change(S->be.user, e, poll.item, poll.op, poll.value, &poll.request) : KILN_ERR_UNAVAILABLE;
    if (rc == KILN_OK) return S->polls.push_back(std::move(poll)), true;
    if (full) *full = rc == KILN_ERR_BUFFER_TOO_SMALL;
    return *why = know_refusal(rc, poll.item), false;
}

// ---- writes ----
// One list change of a mod: asked of the game, or kept back while the game has not answered another one of the entry (Waits),
// or nothing to do (Same: the entry is so already; an entry other mods' lists changed keeps that this one says so too)
enum class Went { Asked, Waits, Same, Refused };
Went change(const std::shared_ptr<Book>& b, const View& v, const std::shared_ptr<Group>& g, const std::shared_ptr<Layer>& l, uint32_t id,
            bool add, std::string* why) {
    if (const auto it = b->held.find(id); it != b->held.end() && it->second.flying) {
        b->waits.push_back(Wait{g, l, id, add});
        return Went::Waits;
    }
    const bool node = b->field == S->nodes;
    Held* h = hold(*b, v, id);
    if (!h) return *why = "gate:unmapped: the list cannot be read now", Went::Refused;
    if ((h->e.value != 0) == add) {
        const uint32_t one = h->e.flags ? h->e.value & (0 - h->e.value) : 1;  // any of its flags keeps a Flags entry known
        if (h->e.open()) h->e.by(l->id, ++S->seq, add ? ledger::give(one) : node ? ledger::lower(1, h->e.most) : ledger::exactly(0));
        forget(*b, id);
        return Went::Same;
    }
    // a revoke takes the whole entry (KILN_KNOW_ALL: every flag of a Flags entry, as Knowledge.Revoke(id) does), a grant is the
    // list's +1 (Knowledge.Grant(id))
    const bool sent = node ? submit(v.e, Pend{g, b, l, id, add}, add ? KILN_PROG_OP_UNLOCK : KILN_PROG_OP_LOCK, 0, 0, 0, why)
                           : submit_knowledge(v.e, Poll{0, g, b, l, id, static_cast<uint32_t>(add ? KILN_KNOW_OP_GRANT : KILN_KNOW_OP_REVOKE), add ? 1u : static_cast<uint32_t>(KILN_KNOW_ALL)}, why);
    if (!sent) return forget(*b, id), Went::Refused;
    ++h->flying, ++l->flying, h->asked = step_now();
    return Went::Asked;
}
// A list write on a character whose lists are there. What goes first (a respec-like change keeps the tree connected), then what
// comes. The mod's layer takes each change when the game made it, never at the ask
void list_apply(const std::shared_ptr<Book>& b, KilnEntity e, const std::shared_ptr<Group>& g, const std::shared_ptr<Layer>& l, std::string_view text) {
    std::vector<uint32_t> now, add, remove;
    View v;
    if (!look(*b, e, &v) || list_now(e, b->field, &now) != KILN_OK) {
        g->refused = "gate:unmapped: the list cannot be read now";
        return;
    }
    if (b->field == S->knowledge) tell(true), b->blind |= !S->telling;  // before the first change: from here on none is missed
    std::set<uint32_t> open;
    for (const auto& [id, h] : b->held) open.insert(id);
    if (!list_op(text, now, open, &add, &remove, &g->refused)) return;
    for (const bool adds : {false, true})
        for (uint32_t id : adds ? add : remove) {
            if (!g->refused.empty()) {  // one was not taken: the rest is not asked
                ++g->total;
                continue;
            }
            switch (change(b, v, g, l, id, adds, &g->refused)) {
                case Went::Asked:
                case Went::Waits: ++g->remaining; [[fallthrough]];
                case Went::Refused: ++g->total; break;
                case Went::Same: break;
            }
        }
}
// Puts back what is left to put back of a removed mod's list: each entry holds again what is due without the mod (gate_ledger.h).
// A knowledge entry gets its value (kiln.knowledge's set: a grant would be 1 of a Counter's 57, and pay its experience again),
// a node each level. room: how many requests this step's put-backs may still ask (half a service's queue: mods' own calls go on)
void put_back(const std::shared_ptr<Book>& b, const View& v, const std::shared_ptr<Job>& j, uint32_t* room) {
    const bool node = b->field == S->nodes;
    const auto keep = [&](uint32_t id, const std::string& why) {
        j->kept.push_back(id);
        if (j->why.empty()) j->why = why;
    };
    std::vector<uint32_t> todo = std::exchange(j->todo, {});
    // a node that comes back goes first, while what it hangs on is still there
    if (node)
        std::stable_partition(todo.begin(), todo.end(), [&](uint32_t id) {
            const auto it = b->held.find(id);
            if (it == b->held.end()) return false;
            ledger::Entry e = it->second.e;
            return e.drop(j->layer->id), e.due() > e.value;
        });
    size_t i = 0;
    for (; i < todo.size() && *room; ++i) {
        const uint32_t id = todo[i];
        const auto it = b->held.find(id);
        if (it == b->held.end()) continue;  // the character's own by now
        if (it->second.flying) {
            j->todo.push_back(id);
            continue;
        }
        Held* h = hold(*b, v, id);
        it->second.e.drop(j->layer->id);
        if (!h) {
            keep(id, "gate:unmapped: the list cannot be read now");
            continue;
        }
        if (b->blind) {
            keep(id, "gate:unmapped: the game's own grants are not seen on this build, so what the character earned meanwhile cannot be told from what the mod gave");
            continue;
        }
        const uint32_t due = h->e.due(), now = h->e.value;
        if (due == now) {
            forget(*b, id);
            continue;
        }
        std::string why;
        bool full = false;
        if (node) {
            for (uint32_t n = due > now ? due - now : now - due; n && *room; --n, --*room) {
                if (!submit(v.e, Pend{nullptr, b, nullptr, id, due > now}, due > now ? KILN_PROG_OP_UNLOCK : KILN_PROG_OP_LOCK, 0, 0, 0, &why, &full)) break;
                ++h->flying;
            }
        } else if (submit_knowledge(v.e, Poll{0, nullptr, b, nullptr, id, static_cast<uint32_t>(due ? KILN_KNOW_OP_SET : KILN_KNOW_OP_REVOKE), due ? due : static_cast<uint32_t>(KILN_KNOW_ALL)}, &why, &full)) {
            ++h->flying, --*room;
        }
        if (h->flying) {
            h->back = j, h->moved = b->moved, h->place = place_of(v.e), h->asked = step_now();
            ++j->asked;
        } else if (full) {
            break;
        } else {
            keep(id, why);
        }
    }
    j->todo.insert(j->todo.end(), todo.begin() + static_cast<ptrdiff_t>(i), todo.end());
}
bool over(const Job& j) { return j.todo.empty() && !j.asked && !j.layer->flying; }
std::string kept_why(const Job& j) {
    const bool gate = j.why.rfind("gate:", 0) == 0;
    return (gate ? j.why : "gate:refused: " + j.why) + " (" + std::to_string(j.kept.size()) + " of " + std::to_string(j.total) + " list changes stay)";
}
std::shared_ptr<Book> book_of(const KilnGateKey& key, uint32_t field) {
    auto& b = S->books[BookKey{key.a, key.b, field}];
    if (!b) b = std::make_shared<Book>(), b->key = key, b->field = field;
    return b;
}
std::shared_ptr<Layer> layer_of(Book& b, KilnOwner owner) {
    auto& l = b.layers[mod_of(owner)];
    if (!l) l = std::make_shared<Layer>(), l->id = ++S->layer_ids;
    return l;
}
// what a removed mod asked and the game was not told yet goes with it
void drop_waiting(Book& b, const std::shared_ptr<Layer>& l) {
    const char* why = "gate:stale_key: the mod was removed before the change";
    std::erase_if(b.waits, [&](const Wait& w) {
        if (w.layer != l) return false;
        if (w.group->refused.empty()) w.group->refused = why;
        part(w.group);
        return true;
    });
    std::erase_if(b.early, [&](const Early& w) {
        if (w.layer != l) return false;
        w.group->refused = why;
        part(w.group);
        return true;
    });
}
void list_revert(const KilnGateKey* key, const KilnGateBindWrite* w, KilnEntity e, KilnGateResult* out) {
    const auto b = book_at(key->a, key->b, w->field);
    const auto at = b ? b->layers.find(mod_of(w->owner)) : decltype(b->layers.begin()){};
    if (!b || at == b->layers.end()) return;  // nothing of this mod's: nothing to put back
    auto j = std::make_shared<Job>();
    j->layer = std::move(at->second);
    j->layer->job = j;
    b->layers.erase(at);  // the same mod back later starts a list of its own
    drop_waiting(*b, j->layer);
    std::vector<std::pair<uint64_t, uint32_t>> ids;
    for (const auto& [id, h] : b->held)
        if (h.e.has(j->layer->id)) ids.emplace_back(h.e.last_seq(j->layer->id), id);
    std::sort(ids.rbegin(), ids.rend());
    for (const auto& [seq, id] : ids) j->todo.push_back(id);
    j->total = static_cast<uint32_t>(ids.size()) + j->layer->flying;
    View v;
    if (loaded(e)) {
        if (!look(*b, e, &v)) return refuse(out, "gate:unmapped: the list cannot be read now");
        uint32_t room = b->field == S->nodes ? kNodeRoom : kKnowledgeRoom;
        put_back(b, v, j, &room);
    }
    if (over(*j) && j->kept.empty()) return;
    b->jobs.push_back(j);
    if (over(*j)) return refuse(out, kept_why(*j));
    // the game answers in a later step, and pump() the ticket then, whatever becomes of it
    if (!w->ticket) return;
    j->ticket = w->ticket;
    out->outcome = KILN_GATE_PENDING;
}
void list_write(const KilnGateKey* key, const KilnGateBindWrite* w, KilnEntity e, KilnGateResult* out) {
    if (w->bind == KILN_GATE_BIND_REVERT) return list_revert(key, w, e, out);
    const auto b = book_of(*key, w->field);
    auto g = std::make_shared<Group>();
    g->ticket = w->ticket, g->field = w->field, g->owner = w->owner, g->key = *key, g->entity = e;
    const auto l = layer_of(*b, w->owner);
    if (loaded(e)) {
        // the writes said before the record arrived, which the binder's step asks otherwise, go first: in the order the mods said
        // them, so a later write never overtakes an earlier one (their answers wait for the next pump, as from the step)
        for (const Early& x : std::exchange(b->early, {})) {
            list_apply(b, e, x.group, x.layer, x.json);
            part(x.group);
        }
        list_apply(b, e, g, l, act::sv(w->json));
    } else {
        b->early.push_back(Early{g, l, std::string(act::sv(w->json))});
        ++g->remaining;
    }
    if (g->remaining == 0) {
        g->ticket = 0;
        if (!g->refused.empty()) refuse(out, g->refused);
        return;  // else APPLIED: the list already is what was asked
    }
    if (g->ticket) out->outcome = KILN_GATE_PENDING;  // some went: the ticket answers when they did, refused if one was
}

KilnResult KILN_CALL k_write(void*, const KilnGateKey* key, const KilnGateBindWrite* w, KilnGateResult* out) {
    if (!S || !key || !w || !out) return KILN_ERR_INVALID_ARGUMENT;
    out->outcome = KILN_GATE_APPLIED;
    const KilnEntity e = entity_of(key);
    if (!e) return refuse(out, away()), KILN_OK;
    if (w->field == S->nodes || w->field == S->knowledge) return list_write(key, w, e, out), KILN_OK;
    if (const RuleField* r = rule_of(w->field)) {
        if (use_rules_store()) {
            ensure_char_rules_bound(*key, e);
            KilnRulesPlayer below_p{};
            below_p.size = sizeof below_p;
            if (S->be.rules_below_gate(S->be.user, e, &below_p) != KILN_OK)
                return refuse(out, "gate:unmapped: kiln.rules is not here"), KILN_OK;
            if (r->kind != Rule::Flag && (!std::isfinite(w->value.f) || w->value.f < 0.0 || !std::isfinite(static_cast<float>(w->value.f))))
                return refuse(out, "gate:range: the rule value must be a finite non-negative float"), KILN_OK;
            const double below = rule_value_d(*r, below_p);
            const double asked = r->kind == Rule::Flag ? (w->value.i ? 1.0 : 0.0) : static_cast<double>(static_cast<float>(w->value.f));
            const CharPair cp{key->a, key->b};
            const uint32_t sf = r->store_field;
            const uint32_t fbit = 1u << sf;
            const auto crit = S->char_rules.find(cp);
            const bool has_layer = crit != S->char_rules.end() && (crit->second.layer.present_mask & fbit) != 0;
            const bool has_saved = crit != S->char_rules.end() && (crit->second.saved_below_mask & fbit) != 0;
            const bool has_once = crit != S->char_rules.end() && (crit->second.once_mask & fbit) != 0;

            auto clear_gate_field = [&](double* out_after) -> bool {
                if (has_layer || has_saved) {
                    uint32_t status = KILN_RULES_GATE_OK;
                    const KilnResult rc = S->be.rules_set_gate_field(S->be.user, e, sf, 0u, 0u, 0.0, 0.0, 0u, out_after, &status);
                    if (rc != KILN_OK) return false;
                    CharRules& cr = crit->second;
                    cr.layer.present_mask &= ~fbit;
                    cr.layer.hold_mask &= ~fbit;
                    cr.saved_below_mask &= ~fbit;
                    cr.once_mask &= ~fbit;
                    if (cr.layer.present_mask == 0) {
                        cr.layer.owner_handle = 0;
                        if (auto bit = S->rules_bound.find(cp); bit != S->rules_bound.end()) {
                            S->rules_entity_char.erase(bit->second.entity);
                            S->rules_bound.erase(bit);
                        }
                    }
                    if (cr.empty()) S->char_rules.erase(crit);
                }
                return true;
            };

            auto default_value = [&]() -> double { return r->kind == Rule::Flag ? 0.0 : 1.0; };
            if (w->bind == KILN_GATE_BIND_REVERT) {
                if ((w->flags & KILN_GATE_BIND_F_CLEAR_LAYER) || !has_once) {
                    if (!has_layer && !has_saved && !(w->flags & KILN_GATE_BIND_F_CLEAR_LAYER)) {
                        if (rule_same(*r, asked, below)) {
                            out->after = r->kind == Rule::Flag ? vbool(below != 0.0) : vflt(below);
                            out->flags |= KILN_GATE_RESULT_INTERNAL_CLEARED;
                            return KILN_OK;
                        }
                        return refuse(out, "gate:drifted: another layer holds this rule"), KILN_OK;
                    }
                    double after = below;
                    if (!clear_gate_field(&after)) return refuse(out, "gate:refused: kiln.rules took no rules for this player"), KILN_OK;
                    out->after = r->kind == Rule::Flag ? vbool(after != 0.0) : vflt(after);
                    out->flags |= KILN_GATE_RESULT_INTERNAL_CLEARED;
                    return KILN_OK;
                }
                if (rule_same(*r, asked, below) && rule_same(*r, asked, default_value())) {
                    double after = below;
                    if (!clear_gate_field(&after)) return refuse(out, "gate:refused: kiln.rules took no rules for this player"), KILN_OK;
                    out->after = r->kind == Rule::Flag ? vbool(after != 0.0) : vflt(after);
                    out->flags |= KILN_GATE_RESULT_INTERNAL_CLEARED;
                    return KILN_OK;
                }
                // Reverting to a surviving active Gate ONCE row (has_once == true, no CLEAR_LAYER): fall through and
                // write `asked` with once_mask set so a matching Rules.Apply value beneath cannot wipe the ONCE row.
            }
            const bool is_pin_hold = w->bind == KILN_GATE_BIND_HOLD && w->hold_kind == KILN_GATE_PIN;
            if (w->bind == KILN_GATE_BIND_ONCE && rule_same(*r, asked, below) && rule_same(*r, asked, default_value())) {
                double after = below;
                if (!clear_gate_field(&after)) return refuse(out, "gate:refused: kiln.rules took no rules for this player"), KILN_OK;
                out->after = r->kind == Rule::Flag ? vbool(after != 0.0) : vflt(after);
                out->flags |= KILN_GATE_RESULT_INTERNAL_CLEARED;
                return KILN_OK;
            }
            if (w->bind == KILN_GATE_BIND_HOLD && !is_pin_hold && !has_once && rule_same(*r, asked, below)) {
                double after = below;
                if ((has_layer || has_saved) && !clear_gate_field(&after))
                    return refuse(out, "gate:refused: kiln.rules took no rules for this player"), KILN_OK;
                out->after = r->kind == Rule::Flag ? vbool(after != 0.0) : vflt(after);
                return KILN_OK;
            }
            // Keep hold_mask off for constant (PIN) holds and whenever a Gate ONCE write owns this field, so
            // Rules.Apply or Creative matching the value beneath never drops the Gate layer or clears OtherOwners.
            const bool from_hold = w->bind == KILN_GATE_BIND_HOLD && !has_once && !is_pin_hold;
            const double store_sb = from_hold ? below : (has_saved ? crit->second.saved_below[sf] : below);
            const uint32_t owner_h = handle_of(e);
            double after = asked;
            uint32_t status = KILN_RULES_GATE_OK;
            const KilnResult rc =
                S->be.rules_set_gate_field(S->be.user, e, sf, 1u, from_hold ? 1u : 0u, asked, store_sb, owner_h, &after, &status);
            if (rc != KILN_OK) return refuse(out, "gate:refused: kiln.rules took no rules for this player"), KILN_OK;
            if (status == KILN_RULES_GATE_POLICY_DENIED)
                return refuse(out, std::string("gate:refused: rules.json denies ") + r->name), KILN_OK;
            if (status == KILN_RULES_GATE_HOOK_UNAVAILABLE)
                return refuse(out, std::string("gate:unmapped: this build has no native hook for ") + r->name), KILN_OK;
            CharRules& cr = S->char_rules[cp];
            cr.layer.present_mask |= fbit;
            cr.layer.owner_handle = owner_h;
            if (from_hold) {
                cr.layer.hold_mask |= fbit;
            } else {
                cr.layer.hold_mask &= ~fbit;
                if (w->bind != KILN_GATE_BIND_HOLD) cr.once_mask |= fbit;
            }
            if (sf < KILN_RULES_FIELD_BOOL_COUNT) {
                if (after != 0.0) cr.layer.bool_values |= fbit;
                else cr.layer.bool_values &= ~fbit;
                if (store_sb != 0.0) cr.layer.saved_bool_below |= fbit;
                else cr.layer.saved_bool_below &= ~fbit;
            } else {
                const uint32_t fi = sf - KILN_RULES_FIELD_BOOL_COUNT;
                cr.layer.floats[fi] = static_cast<float>(after);
                cr.layer.saved_float_below[fi] = static_cast<float>(store_sb);
            }
            if (!has_saved || (from_hold && !(cr.once_mask & fbit))) {
                cr.saved_below_mask |= fbit;
                cr.saved_below[sf] = below;
            }
            S->rules_bound[cp] = BoundRule{e, place_of(e), owner_h};
            S->rules_entity_char[e] = cp;
            out->after = r->kind == Rule::Flag ? vbool(after != 0.0) : vflt(after);
            if (status == KILN_RULES_GATE_POLICY_CLAMPED) {
                out->outcome = KILN_GATE_CLAMPED;
                std::snprintf(out->reason, sizeof out->reason, "gate:range: rules.json holds %s to %g", r->name, after);
            }
            return KILN_OK;
        }
        KilnRulesPlayer p{};
        p.size = sizeof p;
        if (!S->be.rules_get || S->be.rules_get(S->be.user, e, &p) != KILN_OK)
            return refuse(out, "gate:unmapped: kiln.rules is not here"), KILN_OK;
        KilnContentValue after{};
        switch (r->kind) {
            case Rule::Flag: p.flags = w->value.i ? (p.flags | r->bit) : (p.flags & ~r->bit); after = vbool((p.flags & r->bit) != 0); break;
            case Rule::Cost: p.build_cost = static_cast<float>(w->value.f); after = vflt(p.build_cost); break;
            case Rule::Refund: p.build_refund = static_cast<float>(w->value.f); after = vflt(p.build_refund); break;
            case Rule::Dig: p.dig_damage = static_cast<float>(w->value.f); after = vflt(p.dig_damage); break;
        }
        if (S->be.rules_set(S->be.user, e, p) != KILN_OK) return refuse(out, "gate:refused: kiln.rules took no rules for this player"), KILN_OK;
        out->after = after;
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
    if (!submit(e, Pend{g, nullptr, nullptr, 0, false}, w->field == S->level ? KILN_PROG_OP_SET_LEVEL : KILN_PROG_OP_SET_EXPERIENCE,
                static_cast<uint32_t>(v), 0, 0, &why))
        return refuse(out, why), KILN_OK;
    ++g->remaining;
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
    if (!submit(e, Pend{g, nullptr, nullptr, node, false}, op, value, flags, source, &why)) return c.refuse(why);
    ++g->remaining;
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
    if (!submit_knowledge(e, Poll{0, g, nullptr, nullptr, id, static_cast<uint32_t>(revoke ? KILN_KNOW_OP_REVOKE : KILN_KNOW_OP_GRANT), value}, &why)) return c.refuse(why);
    ++g->remaining;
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
    struct FlagSpec {
        const char* name;
        uint32_t store_field;
        uint32_t bit;
    };
    const FlagSpec flags[] = {
        {"rules.flyAnywhere", KILN_RULES_FIELD_FLY_ANYWHERE, KILN_RULES_FLY_ANYWHERE},
        {"rules.buildOutsideBases", KILN_RULES_FIELD_BUILD_OUTSIDE_BASES, KILN_RULES_BUILD_OUTSIDE_BASES},
        {"rules.ignoreNoBuildZones", KILN_RULES_FIELD_IGNORE_NO_BUILD_ZONES, KILN_RULES_IGNORE_NO_BUILD_ZONES},
        {"rules.ignoreEnemies", KILN_RULES_FIELD_IGNORE_ENEMIES, KILN_RULES_IGNORE_ENEMIES},
        {"rules.ignoreShroud", KILN_RULES_FIELD_IGNORE_SHROUD, KILN_RULES_IGNORE_SHROUD},
        {"rules.ignoreBasePermissions", KILN_RULES_FIELD_IGNORE_BASE_PERMISSIONS, KILN_RULES_IGNORE_BASE_PERMISSIONS},
        {"rules.ignoreTooFar", KILN_RULES_FIELD_IGNORE_TOO_FAR, KILN_RULES_IGNORE_TOO_FAR},
        {"rules.ignoreOccupied", KILN_RULES_FIELD_IGNORE_OCCUPIED, KILN_RULES_IGNORE_OCCUPIED},
        {"rules.ignoreSurfaceAngle", KILN_RULES_FIELD_IGNORE_SURFACE_ANGLE, KILN_RULES_IGNORE_SURFACE_ANGLE},
        {"rules.ignoreTerrainMaterial", KILN_RULES_FIELD_IGNORE_TERRAIN_MATERIAL, KILN_RULES_IGNORE_TERRAIN_MATERIAL},
        {"rules.ignoreWater", KILN_RULES_FIELD_IGNORE_WATER, KILN_RULES_IGNORE_WATER},
        {"rules.shroudFreeze", KILN_RULES_FIELD_SHROUD_FREEZE, KILN_RULES_SHROUD_FREEZE},
        {"rules.glideUnlimited", KILN_RULES_FIELD_GLIDE_UNLIMITED, KILN_RULES_GLIDE_UNLIMITED},
        {"rules.glideBoost", KILN_RULES_FIELD_GLIDE_BOOST, KILN_RULES_GLIDE_BOOST},
        {"rules.glideSteer", KILN_RULES_FIELD_GLIDE_STEER, KILN_RULES_GLIDE_STEER},
        {"rules.noGlider", KILN_RULES_FIELD_NO_GLIDER, KILN_RULES_NO_GLIDER},
        {"rules.freeCrafting", KILN_RULES_FIELD_FREE_CRAFTING, KILN_RULES_FREE_CRAFTING},
        {"rules.keepConsumables", KILN_RULES_FIELD_KEEP_CONSUMABLES, KILN_RULES_KEEP_CONSUMABLES},
        {"rules.flight", KILN_RULES_FIELD_FLIGHT, KILN_RULES_CHARACTER_FLIGHT},
        {"rules.noclip", KILN_RULES_FIELD_NOCLIP, KILN_RULES_NOCLIP},
    };
    for (const auto& f : flags)
        if (const uint32_t i = index_of(f.name); i != UINT32_MAX)
            S->rules.push_back(RuleField{i, f.store_field, Rule::Flag, f.bit, f.name});
    if (const uint32_t i = index_of("rules.buildCost"); i != UINT32_MAX)
        S->rules.push_back(RuleField{i, KILN_RULES_FIELD_BUILD_COST, Rule::Cost, 0, "rules.buildCost"});
    if (const uint32_t i = index_of("rules.buildRefund"); i != UINT32_MAX)
        S->rules.push_back(RuleField{i, KILN_RULES_FIELD_BUILD_REFUND, Rule::Refund, 0, "rules.buildRefund"});
    if (const uint32_t i = index_of("rules.digDamage"); i != UINT32_MAX)
        S->rules.push_back(RuleField{i, KILN_RULES_FIELD_DIG_DAMAGE, Rule::Dig, 0, "rules.digDamage"});
    S->fields.assign(schema::kCharacterStateFields, schema::kCharacterStateFields + schema::kCharacterStateFieldCount);
    for (const auto& r : S->rules) S->fields[r.index].flags |= KILN_GATE_FIELD_SAVE_HOLDS_ONLY | KILN_GATE_FIELD_LIVE_REVERT;
    KilnGateKindDesc& d = S->desc;
    d.size = sizeof d, d.space = KILN_GATE_SPACE_INST;
    d.registry = KilnStr{schema::kCharacterStateRegistry, sizeof(schema::kCharacterStateRegistry) - 1};
    d.fields = S->fields.data(), d.field_count = static_cast<uint32_t>(S->fields.size());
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
    if (S) tell(false);
    S.reset();
}
bool started() { return S != nullptr; }
uint32_t field(std::string_view name) {
    const uint32_t i = S ? index_of(name) : UINT32_MAX;
    return i == UINT32_MAX ? 0 : S->first + i;
}
uint32_t rules_once_mask(uint64_t a, uint64_t b) {
    if (!S) return 0;
    auto it = S->char_rules.find(CharPair{a, b});
    return it == S->char_rules.end() ? 0 : it->second.once_mask;
}

namespace {
// What kiln.knowledge answered, in the order the game made it: the entries first, the tickets at the next pump. in_order: up
// to the first request it has not answered (the rest were asked later)
void take_answers(bool in_order) {
    if (!S->be.knowledge_done) return;
    std::deque<Poll> waiting;
    while (!S->polls.empty()) {
        KnowledgeAnswer a;
        if (!S->be.knowledge_done(S->be.user, S->polls.front().request, &a)) {
            if (in_order) break;
            waiting.push_back(std::move(S->polls.front()));
            S->polls.pop_front();
            continue;
        }
        const Poll p = std::move(S->polls.front());
        S->polls.pop_front();
        const bool grant = p.op == KILN_KNOW_OP_GRANT;
        const std::string why = a.why.empty() ? "kiln.knowledge refused it" : a.why;
        if (p.book) {
            Book& b = *p.book;
            Held& h = b.held[p.item];
            uint32_t before = a.before, after = a.after;
            // a grant kiln.knowledge only queued (its fallback) has no values: the entry was not set when the list asked
            if (a.applied && grant && !before && !after) before = h.e.value, after = before ? before : 1;
            if (a.applied) h.e.seen(before), h.e.value = after;  // what the game or the player changed until then is the character's
            if (p.layer) {
                const ledger::Change c = !grant ? ledger::exactly(0) : !before ? ledger::give(after)
                                         : h.e.flags ? ledger::bits(after & ~before) : ledger::raise(after - before, h.e.most);
                changed(b, p.item, h, p.layer, a.applied && (before != after || h.e.open()) ? &c : nullptr);
            } else {
                if (!a.applied) h.refused = why;
                --h.flying;
                went_back(b, p.item, h);
            }
        }
        if (!p.group) continue;
        Group& g = *p.group;
        if (a.applied) ++g.done;
        else if (g.refused.empty()) g.refused = "gate:refused: " + why;
        if (g.action >= 0) {
            if (a.applied) g.note = a.why, own_knowledge(g.key, p.item, p.op, p.value);
            // done: the value changed. unchanged: it was that already. unconfirmed: a grant whose value did not read as set (on a
            // build where kiln.knowledge only queues it, before and after are not measured); the reason has its words
            const char* status = a.before != a.after ? "done" : grant && !a.after ? "unconfirmed" : "unchanged";
            g.receipt = json{{"status", status}}.dump();
        }
        part(p.group);
    }
    if (!in_order) S->polls = std::move(waiting);
}
// A book's step: the writes that waited for the character's record, what is to put back, the changes that waited for another
void step_book(const std::shared_ptr<Book>& b) {
    const KilnEntity e = entity_of(&b->key);
    if (!e) {
        for (const Early& w : std::exchange(b->early, {})) w.group->refused = away(), part(w.group);
        for (const Wait& w : std::exchange(b->waits, {})) {
            if (w.group->refused.empty()) w.group->refused = away();
            part(w.group);
        }
        return;
    }
    if (!loaded(e)) return;
    for (const Early& w : std::exchange(b->early, {})) {
        list_apply(b, e, w.group, w.layer, w.json);
        part(w.group);
    }
    View v;
    const bool work = !b->waits.empty() || std::any_of(b->jobs.begin(), b->jobs.end(), [](const auto& j) { return !j->todo.empty(); });
    if ((work || b->look) && !look(*b, e, &v)) return;
    uint32_t room = b->field == S->nodes ? kNodeRoom : kKnowledgeRoom;
    for (const auto& j : b->jobs)
        if (!j->todo.empty()) put_back(b, v, j, &room);
    for (const Wait& w : std::exchange(b->waits, {})) {
        if (w.group->refused.empty()) {
            const Went went = change(b, v, w.group, w.layer, w.id, w.add, &w.group->refused);
            if (went == Went::Waits) continue;
            if (went == Went::Asked) continue;  // its answer finishes it
            if (went == Went::Same) ++w.group->done;
        }
        part(w.group);
    }
}
// The tickets of removed mods' lists: answered when all of it is back, or the game refused what is left, or the character is
// gone (what is left goes back when it plays again in this session, as the Gate's own rows of an away key do)
void step_jobs(Book& b) {
    if (b.jobs.empty()) return;
    const bool here = entity_of(&b.key) != 0;
    std::erase_if(b.jobs, [&](const std::shared_ptr<Job>& j) {
        if (!over(*j)) {
            if (here || j->asked || j->layer->flying || !j->ticket) return false;
            complete(std::exchange(j->ticket, 0), b.field, KILN_GATE_DROPPED, KilnContentValue{},
                     "gate:no_key: the character left before its list was put back; it goes back when it plays again in this session");
            return false;
        }
        if (j->kept.empty()) {
            if (j->ticket) complete(j->ticket, b.field, KILN_GATE_APPLIED, KilnContentValue{}, {});
            return true;
        }
        // other nodes moved since the game refused these: they may go now
        if (j->moved != b.moved && (!j->ticket || ++j->rounds < 16)) {
            j->moved = b.moved, j->why.clear();
            j->todo = std::exchange(j->kept, {});
            return false;
        }
        if (j->ticket) complete(std::exchange(j->ticket, 0), b.field, KILN_GATE_REFUSED, KilnContentValue{}, kept_why(*j));
        return false;
    });
}
}  // namespace

void sync_rules() {
    if (!S) return;
    sync_char_rules();
}

void pump() {
    if (!S) return;
    sync_char_rules();
    take_answers(false);
    if (!S->books.empty()) {
        std::vector<std::shared_ptr<Book>> books;
        for (const auto& [k, b] : S->books)
            if (b->look || !b->jobs.empty() || !b->waits.empty() || !b->early.empty() || b->held.empty()) books.push_back(b);
        for (const auto& b : books) {
            step_book(b), step_jobs(*b);
            if (b->held.empty() && b->jobs.empty() && b->waits.empty() && b->early.empty()) S->books.erase(BookKey{b->key.a, b->key.b, b->field});
        }
    }
    tell_while_held();
    answer_finished();
}

void session_end() {
    if (!S) return;
    take_answers(false);  // what the game did in the last step is answered as done, not dropped
    const char* why = "gate:stale_key: the server world's session ended";
    for (const auto& [k, b] : S->books) step_jobs(*b);
    answer_finished();
    for (const Poll& p : std::exchange(S->polls, {})) drop(p.group, why);
    for (const auto& [k, b] : std::exchange(S->books, {})) {
        for (const Wait& w : b->waits) drop(w.group, why);
        for (const Early& w : b->early) drop(w.group, why);
        for (const auto& j : b->jobs)
            if (j->ticket)
                complete(std::exchange(j->ticket, 0), b->field, KILN_GATE_DROPPED, KilnContentValue{},
                         "gate:stale_key: the server world's session ended before the list was put back");
    }
    tell(false);
    S->char_rules.clear();
    S->rules_bound.clear();
    S->rules_entity_char.clear();
    S->last_rules_ext_rev = UINT64_MAX;
    std::lock_guard l(S->mu);
    S->sent.clear();
    S->kept.clear();
}

// ===================================================================================================== front-ends ==

void progression_done(KilnOwner owner, const KilnProgressionRequest& rq, const KilnProgressionResult& r, uint64_t applied) {
    if (!S || owner == S->service) return;
    const bool node = rq.op == KILN_PROG_OP_RESPEC || rq.op == KILN_PROG_OP_UNLOCK || rq.op == KILN_PROG_OP_LOCK;
    if (!owner && (!node || S->books.empty())) return;
    KilnGateKey key;
    if (!entity_key(rq.entity, &key)) return;
    if (node && (r.status == KILN_OK || r.applied)) own_node(key, rq.op, rq.node, applied);
    if (!owner) return;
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

void respec_left(uint64_t session, uint64_t applied) {
    if (!S || !session) return;
    for (const auto& [k, b] : S->books)
        if (b->field == S->nodes && b->place == session) respecced(*b, applied);
}

void knowledge_done(KilnOwner owner, KilnEntity e, uint32_t id, uint32_t value, uint32_t op, bool ok, std::string_view why) {
    if (!S || owner == S->service) return;
    if (!owner && !S->telling) return;
    KilnGateKey key;
    if (!entity_key(e, &key)) return;
    if (S->telling && ok) {
        take_answers(true);  // the binder's own requests the game made before this one
        own_knowledge(key, id, op, value);
    }
    if (!owner || op == KILN_KNOW_OP_SET || op == KILN_PLAYERS_GATE_KNOW_AT_LEAST) return;  // no playerState action
    const bool revoke = op == KILN_KNOW_OP_REVOKE;
    json args = {{"id", id}};
    if (!revoke) args["value"] = value;
    S->table->noted(owner, revoke ? schema::kCharacterStateActRevokeKnowledge : schema::kCharacterStateActGrantKnowledge, key, step_now(),
                    args.dump(), ok ? "{\"status\":\"done\"}" : "", revoke ? "Knowledge.Revoke" : "Knowledge.Grant",
                    ok ? KILN_GATE_APPLIED : KILN_GATE_REFUSED, why);
}
void nodes_changed(KilnEntity e) {
    KilnGateKey key;
    if (!S || S->books.empty() || !entity_key(e, &key)) return;
    if (const auto b = book_at(key.a, key.b, S->nodes)) b->look = true;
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

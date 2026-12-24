// SPDX-License-Identifier: MIT
// gate: binder playerState (the production Backend: kiln.progression in this DLL, kiln.characters, kiln.knowledge, kiln.rules)
//
// The playerState binder's game access in kiln-players.dll (gate_players.h): which entity a character plays (kiln.characters'
// CharacterId per player slot, kiln.players' slot -> entity), its progression (kiln.progression, this DLL), its knowledge
// (kiln.knowledge's table) and its rules (kiln.rules' table, set_by under kiln-players' owner). Also the table other service
// DLLs tell their old APIs' changes through (kiln.internal.players.gate, kiln_players_gate_internal.h).
#include "gate_players_live.h"

#include <algorithm>
#include <atomic>
#include <cstring>
#include <mutex>
#include <string>
#include <unordered_map>
#include <utility>
#include <vector>

#include "gate_players.h"
#include "../../core/src/entity_stamp.h"
#include "kiln_players_gate_internal.h"
#include "progression.h"
#include "../characters/kiln_characters.h"
#include "../quests/kiln_knowledge.h"
#include "../quests/kiln_knowledge_internal.h"
#include "../rules/kiln_rules_internal.h"
#include "services/kiln_players.h"
#include "services/kiln_combat.h"
#include "services/kiln_world.h"

namespace kiln::gate_players_live {
namespace {

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
std::atomic<uint64_t> g_step{0};
bool g_started = false;

template <typename T>
const T* table(const char* name, uint32_t version, size_t need) {
    const auto* t = g_api ? static_cast<const T*>(g_api->service(KilnStr{name, std::strlen(name)}, version)) : nullptr;
    return t && t->header.size >= need ? t : nullptr;
}
const KilnCharactersApi* characters() {
    static std::atomic<const KilnCharactersApi*> cached{nullptr};
    if (const auto* have = cached.load(std::memory_order_acquire)) return have;
    const auto* t =
        table<KilnCharactersApi>(KILN_CHARACTERS_SERVICE, KILN_CHARACTERS_VERSION, offsetof(KilnCharactersApi, by_slot) + sizeof(void*));
    if (t) cached.store(t, std::memory_order_release);
    return t;
}
const KilnKnowledgeApi* knowledge() {
    return table<KilnKnowledgeApi>(KILN_KNOWLEDGE_SERVICE, KILN_KNOWLEDGE_VERSION, offsetof(KilnKnowledgeApi, revoke) + sizeof(void*));
}
const KilnRulesApi* rules() {
    return table<KilnRulesApi>(KILN_RULES_SERVICE, KILN_RULES_VERSION, offsetof(KilnRulesApi, set_by) + sizeof(void*));
}
const KilnRulesInternalApi* rules_internal() {
    static std::atomic<const KilnRulesInternalApi*> cached{nullptr};
    if (const auto* have = cached.load(std::memory_order_acquire)) return have;
    const auto* t = table<KilnRulesInternalApi>(KILN_RULES_INTERNAL_SERVICE, KILN_RULES_INTERNAL_VERSION,
                                                sizeof(KilnRulesInternalApi));
    if (t && t->layout_size == sizeof(KilnRulesInternalApi)) {
        cached.store(t, std::memory_order_release);
        return t;
    }
    return nullptr;
}

bool zero_id(const uint8_t id[16]) {
    for (int i = 0; i < 16; ++i)
        if (id[i]) return false;
    return true;
}

// True when `info` describes the exact live session in `p` (never a stale character left in the slot by a previous
// connection while kiln.characters catches up).
bool char_matches_player(const KilnCharacterInfo& info, const KilnPlayer& p) {
    if (!(info.flags & (KILN_CHARACTER_LIVE | KILN_CHARACTER_SIMULATED)) || zero_id(info.id)) return false;
    return (info.flags & KILN_CHARACTER_SIMULATED) != 0 || p.handle == 0 || info.handle == p.handle;
}

// ---- the Backend ----
KilnEntity entity_of(void*, uint64_t a, uint64_t b) {
    const KilnCharactersApi* c = characters();
    for (uint32_t slot = 0; slot < 16; ++slot) {
        KilnPlayer p{};
        if (!kiln::players::by_slot(slot, &p) || p.state != KILN_PLAYER_IN_GAME) continue;
        KilnCharacterInfo info{};
        info.size = sizeof info;
        const bool have = c && c->by_slot(slot, &info) == KILN_OK && char_matches_player(info, p);
        if (b == 0) {  // an account-only key (no character id on this build)
            if (!have && p.account_id == a) return p.entity;
            continue;
        }
        if (!have) continue;
        uint64_t x = 0, y = 0;
        kiln::gate_players::words_of(info.id, &x, &y);
        if (x == a && y == b) return p.entity;
    }
    return 0;
}
bool key_of(void*, KilnEntity e, uint64_t* a, uint64_t* b, uint64_t* account) {
    KilnPlayer p{};
    if (!kiln::players::get(e, &p)) return false;
    KilnCharacterInfo info{};
    info.size = sizeof info;
    const KilnCharactersApi* c = characters();
    if (c && c->by_slot(p.slot, &info) == KILN_OK && char_matches_player(info, p)) {
        kiln::gate_players::words_of(info.id, a, b);
        *account = info.account ? info.account : p.account_id;
        return true;
    }
    if (!p.account_id) return false;
    *a = p.account_id, *b = 0, *account = p.account_id;  // account-only, as Kiln.Saves' CharacterKey does then
    return true;
}
KilnResult progression(void*, KilnEntity e, KilnProgression* out) { return kiln::progression::get(e, out); }
// A whole list from a service's (out, capacity, &count) read on the tick thread: a list longer than `first` is read again with
// its own count, never passed on cut short as if it were all
template <class T, class Read>
KilnResult read_all(uint32_t first, std::vector<T>* out, Read&& read) {
    out->resize(first);
    uint32_t n = 0;
    KilnResult rc = read(out->data(), first, &n);
    if (rc == KILN_ERR_BUFFER_TOO_SMALL && n > first) {
        const uint32_t cap = n;
        out->resize(cap);
        rc = read(out->data(), cap, &n);
    }
    out->resize(rc == KILN_OK ? std::min<size_t>(n, out->size()) : 0);
    return rc;
}
KilnResult nodes(void*, KilnEntity e, std::vector<KilnSkillNodeState>* out) {
    return read_all(512, out, [&](KilnSkillNodeState* p, uint32_t cap, uint32_t* n) { return kiln::progression::nodes(e, p, cap, n); });
}
KilnResult submit(void*, const KilnProgressionRequest& rq, uint64_t* id) { return kiln::progression::submit_gate(g_owner, rq, id); }
KilnResult know_list(void*, KilnEntity e, std::vector<uint32_t>* ids) {
    const KilnKnowledgeApi* k = knowledge();
    if (!k) return KILN_ERR_UNAVAILABLE;
    ids->clear();
    std::vector<KilnKnowledgeEntry> buf;
    const KilnResult rc = read_all(4096, &buf, [&](KilnKnowledgeEntry* p, uint32_t cap, uint32_t* n) { return k->list(e, p, cap, n); });
    for (const KilnKnowledgeEntry& x : buf)
        if (x.value) ids->push_back(x.id);
    return rc;
}
// kiln.knowledge's answers to the binder's requests, by request id: its callback (once per request, tick thread, Post of the
// apply step) puts each here and know_done takes it. Not its result() ring: that keeps the last 256 results of every owner,
// so a step with more (a long knowledge list write, other mods' grants) dropped answers the binder still waited for and
// their Gate tickets never finished. A leaf lock; answers of requests nobody polls any more go at the session's end
std::mutex g_know_mu;
std::unordered_map<uint64_t, kiln::gate_players::KnowledgeAnswer> g_know_answers;
void KILN_CALL know_answer(const KilnKnowledgeResult* r, void*) {
    if (!r) return;
    std::lock_guard l(g_know_mu);
    g_know_answers[r->request] = {r->status == KILN_OK, r->before, r->after, std::string(r->reason, strnlen(r->reason, sizeof r->reason))};
}
KilnResult know_get(void*, KilnEntity e, uint32_t id, uint32_t* value, uint32_t* type) {
    const KilnKnowledgeApi* k = knowledge();
    KilnKnowledgeState s{};
    s.size = sizeof s;
    const KilnResult rc = k ? k->get(e, id, &s) : KILN_ERR_UNAVAILABLE;
    if (rc == KILN_OK) *value = s.value, *type = s.type;
    return rc;
}
const KilnKnowledgeInternalApi* knowledge_internal() {
    return table<KilnKnowledgeInternalApi>(KILN_KNOWLEDGE_INTERNAL_SERVICE, KILN_KNOWLEDGE_INTERNAL_VERSION, sizeof(KilnKnowledgeInternalApi));
}
bool know_tell(void*, bool on) {
    const auto* k = knowledge_internal();
    return k && k->tell_game_grants(on ? 1u : 0u) == KILN_OK;
}
// The character's record is in the game, or so long after the join that none will come (a new character has none; the wait is
// kiln.knowledge's own for its catch-ups, share_core.h kRecordWait)
constexpr uint64_t kRecordWait = 600;
bool loaded(void*, KilnEntity e) {
    const auto* k = knowledge_internal();
    if (k && k->record_arrived(e)) return true;
    KilnPlayer p{};
    return kiln::players::get(e, &p) && g_step.load(std::memory_order_relaxed) >= p.joined_step + kRecordWait;
}
KilnResult know_change(void*, KilnEntity e, uint32_t id, uint32_t op, uint32_t value, uint64_t* request) {
    const KilnKnowledgeApi* k = knowledge();
    if (!k) return KILN_ERR_UNAVAILABLE;
    // kiln.knowledge's submit with its callback (grant / revoke are submit without one); the value as the binder asks it
    KilnKnowledgeRequest rq{sizeof rq, op, e, id, value, 0, &know_answer, nullptr};
    return k->submit(g_owner, &rq, request);
}
bool know_done(void*, uint64_t request, kiln::gate_players::KnowledgeAnswer* out) {
    std::lock_guard l(g_know_mu);
    auto it = g_know_answers.find(request);
    if (it == g_know_answers.end()) return false;  // still waiting
    *out = std::move(it->second);
    g_know_answers.erase(it);
    return true;
}
KilnResult rules_get(void*, KilnEntity e, KilnRulesPlayer* out) {
    const KilnRulesApi* r = rules();
    if (!r) return KILN_ERR_UNAVAILABLE;
    out->size = sizeof *out;
    return r->get(e, out);
}
KilnResult rules_set(void*, KilnEntity e, const KilnRulesPlayer& in) {
    const KilnRulesApi* r = rules();
    return r ? r->set_by(g_owner, e, &in) : KILN_ERR_UNAVAILABLE;
}
KilnResult rules_effective(void*, KilnEntity e, KilnRulesPlayer* out) {
    const KilnRulesInternalApi* r = rules_internal();
    if (!r) return KILN_ERR_UNAVAILABLE;
    out->size = sizeof *out;
    return r->get_effective(e, out);
}
KilnResult rules_below_gate(void*, KilnEntity e, KilnRulesPlayer* out) {
    const KilnRulesInternalApi* r = rules_internal();
    if (!r) return KILN_ERR_UNAVAILABLE;
    out->size = sizeof *out;
    return r->get_below_gate(e, out);
}
KilnResult rules_set_gate_field(void*, KilnEntity e, uint32_t field, uint32_t present, uint32_t from_hold, double value,
                                double saved_below, uint32_t owner_handle, double* out_after, uint32_t* out_status) {
    const KilnRulesInternalApi* r = rules_internal();
    return r ? r->set_gate_field(e, field, present, from_hold, value, saved_below, owner_handle, out_after, out_status)
             : KILN_ERR_UNAVAILABLE;
}
KilnResult rules_set_gate_layer(void*, KilnEntity e, const KilnRulesGateLayer* layer) {
    const KilnRulesInternalApi* r = rules_internal();
    return r ? r->set_gate_layer(e, layer) : KILN_ERR_UNAVAILABLE;
}
KilnResult rules_get_gate_layer(void*, KilnEntity e, KilnRulesGateLayer* out) {
    const KilnRulesInternalApi* r = rules_internal();
    if (!r) return KILN_ERR_UNAVAILABLE;
    out->size = sizeof *out;
    return r->get_gate_layer(e, out);
}
uint64_t rules_external_rev(void*) {
    const KilnRulesInternalApi* r = rules_internal();
    return r ? r->external_revision() : 0;
}
uint32_t handle_of(void*, KilnEntity e) {
    KilnPlayer p{};
    return kiln::players::get(e, &p) ? p.handle : 0;
}
const KilnCombatApi* combat() {
    return table<KilnCombatApi>(KILN_COMBAT_SERVICE, KILN_COMBAT_VERSION, offsetof(KilnCombatApi, attribute_set) + sizeof(void*));
}
uint32_t attr_id(const KilnCombatApi* c, uint32_t kind) {
    KilnAttributeIds ids{};
    ids.size = sizeof ids;
    ids.kind = kind;
    return c->attribute_ids(kind, &ids) == KILN_OK ? ids.current_id : 0;
}
// kiln.combat's own members without an owner: not journaled by creatureState (the Gate already owns the binder's write)
KilnResult combat_get(void*, KilnEntity e, uint32_t attr, int32_t* out) {
    const KilnCombatApi* c = combat();
    if (!c) return KILN_ERR_UNAVAILABLE;
    if (attr == KILN_ATTR_HEALTH) {
        KilnHealth h{};
        h.size = sizeof h;
        const KilnResult rc = c->health(e, &h);
        if (rc == KILN_OK) *out = h.current;
        return rc;
    }
    const uint32_t id = attr_id(c, attr);
    if (!id) return KILN_ERR_UNAVAILABLE;
    KilnAttributeValue v{};
    v.size = sizeof v;
    const KilnResult rc = c->attribute_get(e, id, &v);
    if (rc == KILN_OK) *out = v.value;
    return rc;
}
KilnResult combat_set(void*, KilnEntity e, uint32_t attr, int32_t value) {
    const KilnCombatApi* c = combat();
    if (!c) return KILN_ERR_UNAVAILABLE;
    if (attr == KILN_ATTR_HEALTH) {
        int32_t applied = 0;
        return c->set_health(e, value, &applied);
    }
    const uint32_t id = attr_id(c, attr);
    if (!id) return KILN_ERR_UNAVAILABLE;
    KilnAttributeValue v{};
    v.size = sizeof v;
    return c->attribute_set(e, id, value, &v);
}
// kiln.world's generation of an entity (any thread; a creatureState key's b, as creatureState's binder checks it)
bool generation(void*, KilnEntity e, uint32_t* out) {
    const auto* w = table<KilnWorldApi>(KILN_WORLD_SERVICE, KILN_WORLD_VERSION, offsetof(KilnWorldApi, entity_open) + sizeof(void*));
    if (!w || !w->entity_open) return false;
    KilnObjectRef ref{};
    ref.size = sizeof ref;
    if (w->entity_open(g_owner, 1, KILN_WORLD_SERVER, 0, e, &ref) != KILN_OK) return false;
    *out = ref.generation;
    return true;
}
// the Kiln identity stamp of the session playing entity e now (Kiln.Players StampOf over kiln.players' table get, as
// Kiln.Players reads it: what GateKey.Of(EntityRef) of a player sends; any thread, the last Pre snapshot)
kiln::entitystamp::Source g_stamps;
bool session_stamp(void*, KilnEntity e, uint64_t* out) { return g_stamps.now(e, kiln::entitystamp::kPlayers, out); }
size_t live_chars(void*, kiln::gate_players::LiveChar* out, size_t cap) {
    const KilnCharactersApi* c = characters();
    size_t n = 0;
    for (uint32_t slot = 0; slot < 16 && n < cap; ++slot) {
        KilnPlayer p{};
        if (!kiln::players::by_slot(slot, &p) || p.state != KILN_PLAYER_IN_GAME) continue;
        KilnCharacterInfo info{};
        info.size = sizeof info;
        uint64_t a = 0, b = 0;
        if (c && c->by_slot(slot, &info) == KILN_OK && char_matches_player(info, p)) {
            kiln::gate_players::words_of(info.id, &a, &b);
        } else if (p.account_id) {
            a = p.account_id;
            b = 0;
        } else {
            continue;
        }
        uint64_t pl = p.entity;
        uint64_t st = 0;
        if (session_stamp(nullptr, p.entity, &st) && st) pl = st;
        out[n++] = kiln::gate_players::LiveChar{a, b, p.entity, pl, p.handle};
    }
    return n;
}
uint64_t step(void*) { return g_step.load(std::memory_order_relaxed); }

// ---- kiln.internal.players.gate: other DLLs' old APIs ----
void KILN_CALL t_knowledge_done(KilnOwner owner, KilnEntity target, uint32_t id, uint32_t value, uint32_t op, uint32_t ok, KilnStr why) {
    kiln::gate_players::knowledge_done(owner, target, id, value, op, ok != 0,
                                       std::string_view(why.ptr ? why.ptr : "", why.ptr ? why.len : 0));
}
void KILN_CALL t_rules_set(KilnOwner owner, KilnEntity e, const KilnRulesPlayer* before, const KilnRulesPlayer* after) {
    if (before && after) kiln::gate_players::rules_set(owner, e, *before, *after);
}
const KilnPlayersGateInternalApi kTable = {
    {sizeof(KilnPlayersGateInternalApi), KILN_PLAYERS_GATE_INTERNAL_VERSION},
    &t_knowledge_done,
    &t_rules_set,
};

}  // namespace

void main(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    g_stamps.init(api);
    api->register_service(owner, KilnStr{KILN_PLAYERS_GATE_INTERNAL_SERVICE, sizeof(KILN_PLAYERS_GATE_INTERNAL_SERVICE) - 1}, &kTable);
}

void ready() {
    if (g_started || !g_api) return;
    const auto* gate = static_cast<const KilnGateInternalApi*>(
        g_api->service(KilnStr{KILN_GATE_INTERNAL_SERVICE, sizeof(KILN_GATE_INTERNAL_SERVICE) - 1}, KILN_GATE_INTERNAL_VERSION));
    const auto* acts = static_cast<const KilnGateActionsInternalApi*>(g_api->service(
        KilnStr{KILN_GATE_ACTIONS_INTERNAL_SERVICE, sizeof(KILN_GATE_ACTIONS_INTERNAL_SERVICE) - 1}, KILN_GATE_ACTIONS_INTERNAL_VERSION));
    kiln::gate_players::Backend b;
    b.entity_of = &entity_of, b.key_of = &key_of, b.progression = &progression, b.nodes = &nodes, b.submit = &submit;
    b.knowledge = &know_list, b.knowledge_get = &know_get, b.knowledge_change = &know_change, b.knowledge_done = &know_done;
    b.knowledge_tell = &know_tell, b.loaded = &loaded;
    b.rules_get = &rules_get, b.rules_set = &rules_set, b.step = &step;
    b.rules_effective = &rules_effective, b.rules_below_gate = &rules_below_gate;
    b.rules_set_gate_field = &rules_set_gate_field, b.rules_set_gate_layer = &rules_set_gate_layer;
    b.rules_get_gate_layer = &rules_get_gate_layer;
    b.rules_external_rev = &rules_external_rev, b.live_chars = &live_chars, b.handle_of = &handle_of;
    b.combat_get = &combat_get, b.combat_set = &combat_set, b.generation = &generation, b.session_stamp = &session_stamp;
    std::string why;
    g_started = kiln::gate_players::start(gate, acts, g_owner, b, &why);
    const std::string line = g_started ? "players: playerState is a kind of the Gate (progression, knowledge, rules; a character's health and attributes: it claims creatureState of its entity)"
                                       : "players: the Gate did not take playerState (" + why + "); its old APIs work as before";
    g_api->log(g_owner, g_started ? KILN_LOG_INFO : KILN_LOG_WARN, KilnStr{line.data(), line.size()});
}

void sync_rules() {
    if (g_started) kiln::gate_players::sync_rules();
}

void pre(uint64_t s) {
    g_step.store(s, std::memory_order_relaxed);
    if (g_started) kiln::gate_players::pump();
}

void session_end() {
    // takes the answers that came, then drops the binder's knowledge polls: later answers are no one's
    if (g_started) kiln::gate_players::session_end();
    std::lock_guard l(g_know_mu);
    g_know_answers.clear();
}

}  // namespace kiln::gate_players_live

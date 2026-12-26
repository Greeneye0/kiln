// SPDX-License-Identifier: MIT
// gate: binder playerState (the production Backend: kiln.progression in this DLL, kiln.characters, kiln.knowledge, kiln.rules)
//
// The playerState binder's game access in kiln-players.dll (gate_players.h): which entity a character plays (kiln.characters'
// CharacterId per player slot, kiln.players' slot -> entity), its progression (kiln.progression, this DLL), its knowledge
// (kiln.knowledge's table) and its rules (kiln.rules' table, set_by under kiln-players' owner). Also the table other service
// DLLs tell their old APIs' changes through (kiln.internal.players.gate, kiln_players_gate_internal.h).
#include "gate_players_live.h"

#include <array>
#include <atomic>
#include <cstring>
#include <string>

#include "gate_players.h"
#include "../../core/src/entity_stamp.h"
#include "kiln_players_gate_internal.h"
#include "progression.h"
#include "player_input.h"
#include "../characters/kiln_characters.h"
#include "../quests/kiln_knowledge.h"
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
    return table<KilnCharactersApi>(KILN_CHARACTERS_SERVICE, KILN_CHARACTERS_VERSION, offsetof(KilnCharactersApi, by_slot) + sizeof(void*));
}
const KilnKnowledgeApi* knowledge() {
    return table<KilnKnowledgeApi>(KILN_KNOWLEDGE_SERVICE, KILN_KNOWLEDGE_VERSION, offsetof(KilnKnowledgeApi, revoke) + sizeof(void*));
}
const KilnRulesApi* rules() {
    return table<KilnRulesApi>(KILN_RULES_SERVICE, KILN_RULES_VERSION, offsetof(KilnRulesApi, set_by) + sizeof(void*));
}

// True when `info` describes the exact live session in `p` (never a stale character left in the slot by a previous
// connection while kiln.characters catches up).
bool char_matches_player(const KilnCharacterInfo& info, const KilnPlayer& p) {
    static_assert(KILN_CHARACTER_LIVE == 0x01u && KILN_CHARACTER_SIMULATED == 0x02u);
    return kiln::gate_players::char_matches_player(info.flags, info.handle, info.id, p.handle);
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
KilnResult nodes(void*, KilnEntity e, std::vector<KilnSkillNodeState>* out) {
    std::array<KilnSkillNodeState, 512> buf{};
    uint32_t n = 0;
    const KilnResult rc = kiln::progression::nodes(e, buf.data(), static_cast<uint32_t>(buf.size()), &n);
    if (rc != KILN_OK && rc != KILN_ERR_BUFFER_TOO_SMALL) return rc;
    out->assign(buf.begin(), buf.begin() + std::min<uint32_t>(n, static_cast<uint32_t>(buf.size())));
    return KILN_OK;
}
KilnResult submit(void*, const KilnProgressionRequest& rq, uint64_t* id) { return kiln::progression::submit_gate(g_owner, rq, id); }
KilnResult know_list(void*, KilnEntity e, std::vector<uint32_t>* ids) {
    const KilnKnowledgeApi* k = knowledge();
    if (!k) return KILN_ERR_UNAVAILABLE;
    std::vector<KilnKnowledgeEntry> buf(4096);
    uint32_t n = 0;
    const KilnResult rc = k->list(e, buf.data(), static_cast<uint32_t>(buf.size()), &n);
    if (rc != KILN_OK && rc != KILN_ERR_BUFFER_TOO_SMALL) return rc;
    ids->clear();
    for (uint32_t i = 0; i < std::min<uint32_t>(n, static_cast<uint32_t>(buf.size())); ++i)
        if (buf[i].value) ids->push_back(buf[i].id);
    return KILN_OK;
}
KilnResult know_change(void*, KilnEntity e, uint32_t id, uint32_t value, bool revoke, uint64_t* request) {
    const KilnKnowledgeApi* k = knowledge();
    if (!k) return KILN_ERR_UNAVAILABLE;
    return revoke ? k->revoke(g_owner, e, id, 0, request) : k->grant(g_owner, e, id, value ? value : 1, request);
}
int know_done(void*, uint64_t request, std::string* why) {
    const KilnKnowledgeApi* k = knowledge();
    if (!k) return 2;
    KilnKnowledgeResult r{};
    r.size = sizeof r;
    if (k->result(request, &r) != KILN_OK) return 0;  // still waiting
    if (r.status == KILN_OK) return 1;
    *why = r.reason;
    return 2;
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
uint64_t step(void*) { return g_step.load(std::memory_order_relaxed); }

// ---- kiln.internal.players.gate: other DLLs' old APIs ----
void KILN_CALL t_knowledge_done(KilnOwner owner, KilnEntity target, uint32_t id, uint32_t value, uint32_t revoke, uint32_t ok, KilnStr why) {
    kiln::gate_players::knowledge_done(owner, target, id, value, revoke != 0, ok != 0,
                                       std::string_view(why.ptr ? why.ptr : "", why.ptr ? why.len : 0));
}
void KILN_CALL t_rules_set(KilnOwner owner, KilnEntity e, const KilnRulesPlayer* before, const KilnRulesPlayer* after) {
    if (before && after) kiln::gate_players::rules_set(owner, e, *before, *after);
}
const KilnPlayersGateInternalApi kTable = {
    {sizeof(KilnPlayersGateInternalApi), KILN_PLAYERS_GATE_INTERNAL_VERSION},
    &t_knowledge_done,
    &t_rules_set,
    &kiln::playerstate::input::movement_clock,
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
    b.knowledge = &know_list, b.knowledge_change = &know_change, b.knowledge_done = &know_done;
    b.rules_get = &rules_get, b.rules_set = &rules_set, b.step = &step;
    b.combat_get = &combat_get, b.combat_set = &combat_set, b.generation = &generation, b.session_stamp = &session_stamp;
    std::string why;
    g_started = kiln::gate_players::start(gate, acts, g_owner, b, &why);
    const std::string line = g_started ? "players: playerState is a kind of the Gate (progression, knowledge, rules; a character's health and attributes: it claims creatureState of its entity)"
                                       : "players: the Gate did not take playerState (" + why + "); its old APIs work as before";
    g_api->log(g_owner, g_started ? KILN_LOG_INFO : KILN_LOG_WARN, KilnStr{line.data(), line.size()});
}

void pre(uint64_t s) {
    g_step.store(s, std::memory_order_relaxed);
    if (g_started) kiln::gate_players::pump();
}

void session_end() {
    if (g_started) kiln::gate_players::session_end();
}

}  // namespace kiln::gate_players_live

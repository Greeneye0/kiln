// SPDX-License-Identifier: MIT
// gate: binder knowledge (the knowledge catalog's identity: names of knowledge ids, the NPC roster and the journal's ids, which no registry or view entry carries as Kiln ids; read once at the world's first step)
// kiln.knowledge's catalog: names for knowledge ids and queries, the NPC roster and the journal, read from the game's
// own data at the world's first step (tick thread):
//  - NpcCollection through the NpcRegistry singleton (the array npc_unlock_state_server walks; its unlock bit i is
//    NPC i, entries 64 to 127 on Kiln's second page where it is installed, roster.cpp): "npc:<debugName>[.unlock]" ->
//    the NPC's unlockRequirement. The 4,096 below is a guard against a damaged collection, not a capacity.
//  - JournalRegistryResource through g38_journal::JournalRegistry (the quest array trigger_quest_rewards walks):
//    "quest:0x<entryId>" -> the quest's "rewarded" player knowledge, ".step<n>.visible|.done" -> the step's queries.
//  - GameKnowledgeQueryResourceDb through kiln.assets (the game's own resource of its type, never a mod's new one):
//    "query:<name>" -> the named query.
//  - "line:<template>/<init|option|transition|farewell><k>" through kiln.gamedata's template reflection, on demand.
// Every layout is the running build's, by name (questbuild.h Layout, since 0.2.0-dev.32.15): a part that does not read
// leaves its list empty, with the reason in the log and the service's reason.
// Texts (quest names, dialogue) are loca tags: client data, not on a dedicated server.
#include <algorithm>
#include <bit>
#include <cctype>
#include <cstddef>
#include <cstdio>
#include <cstdlib>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

#include "knowledge_internal.h"
#include "nlohmann/json.hpp"
#include "questbuild.h"
#include "services/kiln_assets.h"
#include "services/kiln_gamedata.h"

namespace kiln::knowledge {
namespace {

std::mutex g_cat_mu;
bool g_ready = false;
int g_attempts = 0;
std::vector<CatNpc> g_npcs;
std::vector<CatQuest> g_quests;
std::vector<CatQuery> g_queries;
std::unordered_map<uint32_t, size_t> g_query_by_id;
std::unordered_map<std::string, KilnKnowledgeName> g_names;  // lower-case name -> meaning
std::unordered_map<uint32_t, std::string> g_know_names, g_query_names;
std::unordered_map<std::string, uint32_t> g_line_cache;     // lower-case "line:..." -> id (0: not found)
uintptr_t g_npcreg = 0;
int64_t o_npcs = -1, o_npc_version = -1, o_npc_state = -1, o_journal = -1;

// The query db is the one resource of its type (the game looks it up by type: no code of the build names its GUID)
constexpr const char* kQueryDbName = "keen::GameKnowledgeQueryResourceDb";
// The API's query kinds are Kiln's (questbuild.h), the game's numbers are mapped by name (qb::decode_query)
constexpr bool same(int a, int b) { return a == b; }
static_assert(same(KILN_KNOW_CMP_GREATER, qb::kCmpGreater) && same(KILN_KNOW_CMP_LESS, qb::kCmpLess) &&
              same(KILN_KNOW_CMP_EQUALS, qb::kCmpEquals) && same(KILN_KNOW_Q_EXTERN, qb::kQueryExtern) &&
              same(KILN_KNOW_Q_BOOL, qb::kQueryBool) && same(KILN_KNOW_Q_COUNT, qb::kQueryCount) &&
              same(KILN_KNOW_Q_FLAG, qb::kQueryFlag));
// The largest element Kiln copies to read (a guard on the layout; the game's are 12 to 136 bytes)
constexpr size_t kMaxElement = 512;

std::string lower(std::string s) {
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}
std::string hex8(uint32_t v) {
    char b[16];
    std::snprintf(b, sizeof b, "0x%08x", v);
    return b;
}
bool cst(const char* name, int64_t* out) { return g_api->constant(kstr(name), out) == KILN_OK; }

bool read_string(uintptr_t field, std::string* out) {
    uintptr_t base = 0;
    uint32_t n = 0;
    if (!blob(field, &base, &n) || n > 4096) return false;
    out->assign(n, '\0');
    return n == 0 || (base && copy_guarded(out->data(), reinterpret_cast<const void*>(base), n));
}
}  // namespace

KilnKnowledgeQuery game_query(uintptr_t at) {
    const qb::Layout& L = qb::layout();
    uint8_t raw[64] = {};
    qb::Query k;
    if (!L.query_ok() || L.query_size > sizeof raw || !copy_guarded(raw, reinterpret_cast<const void*>(at), L.query_size) ||
        !qb::decode_query(L, raw, &k))
        return KilnKnowledgeQuery{};
    return KilnKnowledgeQuery{k.id, k.value, k.cmp, k.type, k.explicit_player, 0};
}

namespace {
KilnKnowledgeName make_name(uint32_t cat, uint32_t index, const KilnKnowledgeQuery& q) {
    KilnKnowledgeName n{};
    n.size = sizeof n;
    n.kind = q.type == KILN_KNOW_Q_EXTERN ? KILN_KNOW_NAME_QUERY : KILN_KNOW_NAME_KNOWLEDGE;
    n.id = q.id;
    n.catalog = cat;
    n.index = index;
    n.query = q;
    return n;
}
void add_name(const std::string& name, const KilnKnowledgeName& n) {
    g_names.emplace(lower(name), n);
    auto& rev = n.kind == KILN_KNOW_NAME_QUERY ? g_query_names : g_know_names;
    rev.emplace(n.id, name);
}

// The game's own resource of `type`, as the game finds it (by type; no code of the build names its GUID). kiln.assets
// lists the game's and the mods' new resources of a type alike: a mod's new one (resource_is_new) is never taken for
// the game's, so a mod that adds one does not turn this off. None, or more than one of the game's: false, with why.
bool game_resource(const KilnAssetsApi* A, uint32_t type, const char* name, KilnAssetKey* out, std::string* why) {
    if (!A->resource_list) {
        *why = "kiln.assets (resource_list) is not available";
        return false;
    }
    size_t count = 0;
    A->resource_list(type, nullptr, 0, &count);
    std::vector<KilnAssetKey> keys(count);
    if (count && A->resource_list(type, keys.data(), keys.size(), &count) != KILN_OK) count = 0;
    keys.resize(std::min(count, keys.size()));
    const bool knows_new = A->resource_is_new != nullptr;  // the callers check header.size >= sizeof(KilnAssetsApi)
    size_t games = 0;
    const int at =
        qb::game_resource(keys.size(), [&](size_t i) { return knows_new && A->resource_is_new(&keys[i]) == 1; }, &games);
    if (at < 0) {
        *why = std::to_string(games) + " of the game's own " + name + " resources (one expected; " +
               std::to_string(keys.size() - games) + " added by mods)";
        return false;
    }
    *out = keys[static_cast<size_t>(at)];
    return true;
}

void build_npcs(uintptr_t npcreg) {
    if (!npcreg || o_npcs < 0) return;  // no NpcRegistry (its feature's reason stands): the layout is not asked
    const qb::Layout& L = qb::layout();
    if (!L.has(qb::kPartNpcs) || L.npc_size > kMaxElement) {
        KW("catalog: no NPC roster: %s", L.refusal(qb::kPartNpcs).c_str());
        return;
    }
    uintptr_t field = 0, base = 0;
    uint32_t n = 0;
    if (!rd(npcreg + o_npcs, &field) || !field || !blob(field + L.npcs_array, &base, &n) || !base) return;
    if (n > 4096) {  // a corruption guard, never a capacity: named, not an empty roster that looks fine
        static uint32_t said = 0;
        if (said != n) {
            said = n;
            KE("catalog: the NpcRegistry's collection reads %u entries (more than 4096): damaged, or not the game's layout; the roster "
               "is not listed and no unlock state is answered", n);
            knowledge_reason("the NPC roster is damaged (" + std::to_string(n) + " entries, more than 4096): not listed");
        }
        return;
    }
    std::vector<uint8_t> raw(L.npc_size);
    for (uint32_t i = 0; i < n; ++i) {
        const uintptr_t e = base + uint64_t{i} * L.npc_size;
        CatNpc c;
        c.npc.size = sizeof c.npc;
        if (!copy_guarded(raw.data(), reinterpret_cast<const void*>(e), raw.size())) break;
        std::memcpy(&c.npc.npc_id, raw.data() + L.npc_id, 4);
        std::memcpy(&c.npc.name, raw.data() + L.npc_name, 4);
        c.npc.crafting_assistant = raw[L.npc_assistant];
        c.npc.unlock = game_query(e + L.npc_unlock);
        std::memcpy(&c.npc.workshop, raw.data() + L.npc_workshop, 4);
        std::memcpy(&c.npc.item, raw.data() + L.npc_item, 4);
        c.npc.unlocked = 0xff;
        read_string(e + L.npc_debug_name, &c.name);
        if (c.name.empty()) c.name = hex8(c.npc.npc_id);
        if (c.npc.unlock.id) {
            const KilnKnowledgeName kn = make_name(KILN_KNOW_CAT_NPCS, i, c.npc.unlock);
            add_name("npc:" + c.name + ".unlock", kn);
            g_names.emplace(lower("npc:" + c.name), kn);
        }
        g_npcs.push_back(std::move(c));
    }
    g_npcreg = npcreg;
}

void build_journal(uintptr_t journal) {
    if (!journal || o_journal < 0) return;  // no JournalRegistry (its feature's reason stands): the layout is not asked
    const qb::Layout& L = qb::layout();
    if (!L.has(qb::kPartJournal) || L.quest_size > kMaxElement || L.step_size > kMaxElement || L.reward_size > kMaxElement) {
        KW("catalog: no journal: %s", L.refusal(qb::kPartJournal).c_str());
        return;
    }
    uintptr_t field = 0, base = 0;
    uint32_t n = 0;
    if (!rd(journal + o_journal, &field) || !field || !blob(field + L.journal_quests, &base, &n) || !base || n > 4096)
        return;
    std::vector<uint8_t> raw(L.quest_size), sr(L.step_size), rr(L.reward_size);
    for (uint32_t i = 0; i < n; ++i) {
        const uintptr_t e = base + uint64_t{i} * L.quest_size;
        if (!copy_guarded(raw.data(), reinterpret_cast<const void*>(e), raw.size())) break;
        CatQuest q;
        KilnJournalQuest& j = q.quest;
        j.size = sizeof j;
        std::memcpy(&j.entry_id, raw.data() + L.quest_entry_id, 4);
        std::memcpy(&j.name, raw.data() + L.quest_name, 4);
        std::memcpy(&j.priority, raw.data() + L.quest_priority, 4);
        j.tutorial = raw[L.quest_tutorial];
        j.source = raw[L.quest_source];
        j.type = raw[L.quest_type];
        j.main = raw[L.quest_main];
        j.all_players = raw[L.quest_all_players];
        uintptr_t eb = 0, rb = 0;
        uint32_t en = 0, rn = 0;
        if (blob(e + L.quest_entries, &eb, &en) && eb && en < 256) {
            for (uint32_t k = 0; k < en; ++k) {
                const uintptr_t s = eb + uint64_t{k} * L.step_size;
                if (!copy_guarded(sr.data(), reinterpret_cast<const void*>(s), sr.size())) break;
                KilnJournalStep st{};
                st.size = sizeof st;
                std::memcpy(&st.entry_id, sr.data() + L.step_entry_id, 4);
                std::memcpy(&st.name, sr.data() + L.step_name, 4);
                std::memcpy(&st.text, sr.data() + L.step_text, 4);
                std::memcpy(&st.map_marker, sr.data() + L.step_marker, 4);
                st.visible = game_query(s + L.step_visible);
                st.done = game_query(s + L.step_done);
                uintptr_t pb = 0;
                uint32_t pn = 0;
                if (blob(s + L.step_progress, &pb, &pn)) st.progress_steps = pn;
                std::memcpy(&st.item_icon, sr.data() + L.step_icon, 4);
                st.recommended_level = sr[L.step_level];
                q.steps.push_back(st);
            }
        }
        j.steps = static_cast<uint32_t>(q.steps.size());
        if (blob(e + L.quest_rewards, &rb, &rn) && rb && rn < 256) {
            j.rewards = rn;
            for (uint32_t k = 0; k < rn && k < 4; ++k) {
                if (!copy_guarded(rr.data(), reinterpret_cast<const void*>(rb + uint64_t{k} * L.reward_size), rr.size())) break;
                std::memcpy(&j.reward_item[k], rr.data() + L.reward_item, 4);
                std::memcpy(&j.reward_xp[k], rr.data() + L.reward_xp, 4);
            }
        }
        const std::string qn = "quest:" + hex8(j.entry_id);
        add_name(qn, make_name(KILN_KNOW_CAT_QUESTS, i,
                               KilnKnowledgeQuery{j.entry_id, 1, KILN_KNOW_CMP_EQUALS, KILN_KNOW_Q_BOOL, 1 /*player*/, 0}));
        for (size_t k = 0; k < q.steps.size(); ++k) {
            const KilnJournalStep& st = q.steps[k];
            char suffix[48];
            if (st.visible.id) {
                std::snprintf(suffix, sizeof suffix, ".step%zu.visible", k + 1);
                const KilnKnowledgeName kn = make_name(KILN_KNOW_CAT_QUESTS, i, st.visible);
                g_names.emplace(lower(qn + suffix), kn);
                if (kn.kind == KILN_KNOW_NAME_KNOWLEDGE) g_know_names.emplace(kn.id, qn + suffix);
            }
            if (st.done.id) {
                std::snprintf(suffix, sizeof suffix, ".step%zu.done", k + 1);
                const KilnKnowledgeName kn = make_name(KILN_KNOW_CAT_QUESTS, i, st.done);
                g_names.emplace(lower(qn + suffix), kn);
                if (kn.kind == KILN_KNOW_NAME_KNOWLEDGE) g_know_names.emplace(kn.id, qn + suffix);
            }
        }
        g_quests.push_back(std::move(q));
    }
}

void build_queries() {
    const auto* A = static_cast<const KilnAssetsApi*>(g_api->service(kstr(KILN_ASSETS_SERVICE), 1));
    if (!A || A->header.size < sizeof(KilnAssetsApi) || !A->resource_data) {
        KW("catalog: kiln.assets (resource_data) is not available: no query names");
        return;
    }
    const qb::Layout& L = qb::layout();
    if (!L.has(qb::kPartQueries) || L.qres_size > kMaxElement) {
        KW("catalog: no query names: %s", L.refusal(qb::kPartQueries).c_str());
        return;
    }
    // the game's own GameKnowledgeQueryResourceDb (a mod's new one of that type is not it); none, or more than one of the
    // game's (which is it?): no query is named
    KilnAssetKey key{};
    std::string why;
    if (!game_resource(A, qb::fnv1a(kQueryDbName, std::strlen(kQueryDbName)), kQueryDbName, &key, &why)) {
        KW("catalog: %s: no query names", why.c_str());
        return;
    }
    const void* p = nullptr;
    size_t len = 0;
    if (A->resource_data(&key, &p, &len) != KILN_OK || !p || len < L.qdb_queries + L.blob_count + sizeof(uint32_t)) {
        KW("catalog: %s is not loaded: no query names", kQueryDbName);
        return;
    }
    const uintptr_t res = reinterpret_cast<uintptr_t>(p);
    uintptr_t base = 0;
    uint32_t n = 0;
    if (!blob(res + L.qdb_queries, &base, &n) || !base || n > 100000) return;
    std::vector<uint8_t> raw(L.qres_size);
    for (uint32_t i = 0; i < n; ++i) {
        const uintptr_t e = base + uint64_t{i} * L.qres_size;
        if (e + L.qres_size > res + len || !copy_guarded(raw.data(), reinterpret_cast<const void*>(e), raw.size())) break;
        CatQuery q;
        std::memcpy(&q.id, raw.data() + L.qres_id, 4);
        std::memcpy(&q.index, raw.data() + L.qres_index, 4);
        q.type = raw[L.qres_type];
        q.player = raw[L.qres_player];
        std::memcpy(&q.knowledge, raw.data() + L.qres_knowledge, 4);
        read_string(e + L.qres_name, &q.name);
        if (!q.id) continue;
        g_query_by_id.emplace(q.id, g_queries.size());
        if (!q.name.empty()) {
            KilnKnowledgeName kn{};
            kn.size = sizeof kn;
            kn.kind = KILN_KNOW_NAME_QUERY;
            kn.id = q.id;
            kn.catalog = KILN_KNOW_CAT_QUERIES;
            kn.index = static_cast<uint32_t>(g_queries.size());
            kn.query = KilnKnowledgeQuery{q.id, 0, KILN_KNOW_CMP_EQUALS, KILN_KNOW_Q_EXTERN, 0, 0};
            add_name("query:" + q.name, kn);
        }
        g_queries.push_back(std::move(q));
    }
}

}  // namespace

void catalog_build(uintptr_t npcreg, uintptr_t journal) {
    ensure_layout();  // read at on_ready already; a no-op then
    std::lock_guard lock(g_cat_mu);
    if (g_ready) return;
    if (o_npcs < 0) {
        cst("quests/npcreg.npcs", &o_npcs);
        cst("quests/npcreg.version", &o_npc_version);
        cst("quests/npcreg.state", &o_npc_state);
        cst("quests/journal.quests", &o_journal);
    }
    g_npcs.clear();
    g_quests.clear();
    g_queries.clear();
    g_query_by_id.clear();
    g_names.clear();
    g_know_names.clear();
    g_query_names.clear();
    build_npcs(npcreg);
    build_journal(journal);
    build_queries();
    ++g_attempts;
    // ready when every source answered, or after a few tries with what there is (the server runs on either way)
    const bool complete = !g_npcs.empty() && !g_quests.empty() && !g_queries.empty();
    if (!complete && g_attempts < 4) return;
    g_ready = true;
    size_t unlocks = 0, steps = 0;
    for (const CatNpc& n : g_npcs) unlocks += n.npc.unlock.id != 0;
    for (const CatQuest& q : g_quests) steps += q.steps.size();
    // the unlocked count through the roster's pages: page 0 is the game's value, page 1 Kiln's (roster.cpp); an entry
    // past what the pages cover is not counted (it is unknown, not locked)
    uint64_t pages[2] = {};
    uint32_t npages = 0, count = 0;
    uint16_t ver = 0;
    int unlocked = -1;
    if (npc_unlock_pages_server(pages, &npages, &ver, &count)) {
        const size_t covered = std::min<size_t>(g_npcs.size(), size_t{npages} * 64);
        unlocked = 0;
        for (size_t i = 0; i < covered; ++i) unlocked += static_cast<int>((pages[i / 64] >> (i % 64)) & 1);
    }
    KI("catalog: %zu NPCs (%zu with an unlock requirement; NpcRegistry: %d unlocked, version %u), %zu quests (%zu steps), "
       "%zu named queries, %zu names",
       g_npcs.size(), unlocks, unlocked, ver, g_quests.size(), steps, g_queries.size(), g_names.size());
    if (g_npcs.size() > roster_limit()) {
        // listed, but no entry's state is answered (unlocked 0xff, Unlocked null), not even below 64: the game's value then
        // holds two entries in a bit
        KE("catalog: unsupported roster: %zu entries, more than this side's maximum %u (another loader's collection?); the entries are "
           "listed, no unlock state is answered", g_npcs.size(), roster_limit());
        knowledge_reason("unsupported roster: " + std::to_string(g_npcs.size()) + " entries, more than this side's maximum " +
                         std::to_string(roster_limit()) + ": no unlock state is answered");
    }
}

void catalog_clear() {
    std::lock_guard lock(g_cat_mu);
    g_ready = false;
    g_attempts = 0;
    g_npcs.clear();
    g_quests.clear();
    g_queries.clear();
    g_query_by_id.clear();
    g_names.clear();
    g_know_names.clear();
    g_query_names.clear();
    g_line_cache.clear();
    g_npcreg = 0;
}

bool catalog_ready() {
    std::lock_guard lock(g_cat_mu);
    return g_ready;
}

uint32_t catalog_count(uint32_t cat) {
    std::lock_guard lock(g_cat_mu);
    switch (cat) {
    case KILN_KNOW_CAT_NPCS: return static_cast<uint32_t>(g_npcs.size());
    case KILN_KNOW_CAT_QUESTS: return static_cast<uint32_t>(g_quests.size());
    case KILN_KNOW_CAT_QUERIES: return static_cast<uint32_t>(g_queries.size());
    default: return 0;
    }
}

// The staff runs on the server world's workers. Never return a pointer or keep the lock across a handler.
bool catalog_has_summon_tool(uint32_t npc, uint32_t item) {
    if (!npc || !item) return false;
    std::lock_guard lock(g_cat_mu);
    for (const auto& n : g_npcs)
        if (n.npc.npc_id == npc && n.npc.item == item) return true;
    return false;
}

// The vectors are only rebuilt by catalog_build / catalog_clear on the tick thread; callers are on the tick thread.
const CatNpc* catalog_npc(uint32_t index) {
    std::lock_guard lock(g_cat_mu);
    return index < g_npcs.size() ? &g_npcs[index] : nullptr;
}
const CatQuest* catalog_quest(uint32_t index) {
    std::lock_guard lock(g_cat_mu);
    return index < g_quests.size() ? &g_quests[index] : nullptr;
}
const CatQuery* catalog_query_by_id(uint32_t id) {
    std::lock_guard lock(g_cat_mu);
    auto it = g_query_by_id.find(id);
    return it == g_query_by_id.end() ? nullptr : &g_queries[it->second];
}
const CatQuery* catalog_query_at(uint32_t index) {
    std::lock_guard lock(g_cat_mu);
    return index < g_queries.size() ? &g_queries[index] : nullptr;
}

bool catalog_resolve(const std::string& lower_name, KilnKnowledgeName* out) {
    std::lock_guard lock(g_cat_mu);
    auto it = g_names.find(lower_name);
    if (it == g_names.end()) return false;
    *out = it->second;
    return true;
}

std::string catalog_name_of(uint32_t id, uint32_t kind) {
    std::lock_guard lock(g_cat_mu);
    const auto& m = kind == KILN_KNOW_NAME_QUERY ? g_query_names : g_know_names;
    auto it = m.find(id);
    return it == m.end() ? std::string() : it->second;
}

std::string catalog_entry_name(uint32_t cat, uint32_t index) {
    std::lock_guard lock(g_cat_mu);
    switch (cat) {
    case KILN_KNOW_CAT_NPCS: return index < g_npcs.size() ? "npc:" + g_npcs[index].name : std::string();
    case KILN_KNOW_CAT_QUESTS: return index < g_quests.size() ? "quest:" + hex8(g_quests[index].quest.entry_id) : std::string();
    case KILN_KNOW_CAT_QUERIES: return index < g_queries.size() ? "query:" + g_queries[index].name : std::string();
    default: return {};
    }
}

bool npc_unlock_pages_server(uint64_t pages[2], uint32_t* npages, uint16_t* version, uint32_t* count) {
    if (!g_npcreg || o_npc_state < 0 || o_npc_version < 0) return false;
    return npc_unlock_pages(g_npcreg, pages, npages, version, count);
}

// "line:<template name>/<init|option|transition|farewell><k>" (k from 0, in the template's NpcDialog order)
bool catalog_resolve_line(const std::string& name, uint32_t* out_id) {
    const std::string key = lower(name);
    {
        std::lock_guard lock(g_cat_mu);
        if (auto it = g_line_cache.find(key); it != g_line_cache.end()) {
            *out_id = it->second;
            return it->second != 0;
        }
    }
    const size_t slash = name.find('/', 5);
    if (slash == std::string::npos) return false;
    const std::string tmpl = name.substr(5, slash - 5);
    std::string rest = lower(name.substr(slash + 1));
    const char* list = nullptr;
    size_t pre = 0;
    for (auto [p, l] : {std::pair{"option", "dialogOptions"}, std::pair{"init", "initLines"},
                        std::pair{"transition", "transitionLines"}, std::pair{"farewell", "farewellLines"}})
        if (rest.starts_with(p)) {
            list = l;
            pre = std::strlen(p);
            break;
        }
    if (!list || pre >= rest.size()) return false;
    char* end = nullptr;
    const unsigned long k = std::strtoul(rest.c_str() + pre, &end, 10);
    if (!end || *end) return false;
    const auto* GD = static_cast<const KilnGamedataApi*>(g_api->service(kstr(KILN_GAMEDATA_SERVICE), 1));
    uint32_t id = 0;
    // the members used here (find, fields) are from the table's first version: a kiln.content older than this build,
    // whose table is shorter than today's, still answers
    if (GD && GD->header.size >= offsetof(KilnGamedataApi, fields) + sizeof(GD->fields)) {
        KilnGdEntry e{};
        e.size = sizeof e;
        if (GD->find(KILN_GD_TEMPLATES, KilnStr{tmpl.data(), tmpl.size()}, &e) == KILN_OK) {
            const std::string prefix = std::string("NpcDialog.dialogResource.") + list + "[" + std::to_string(k) + "]";
            std::string buf(1 << 16, '\0');
            size_t len = 0;
            KilnResult rc = GD->fields(KILN_GD_TEMPLATES, e.id, KilnStr{prefix.data(), prefix.size()}, 200, buf.data(),
                                       buf.size(), &len);
            if (rc == KILN_ERR_BUFFER_TOO_SMALL && len > buf.size() && len < (16u << 20)) {
                buf.assign(len + 1, '\0');
                rc = GD->fields(KILN_GD_TEMPLATES, e.id, KilnStr{prefix.data(), prefix.size()}, 200, buf.data(),
                                buf.size(), &len);
            }
            if (rc == KILN_OK) {
                try {
                    const auto j = nlohmann::json::parse(buf.substr(0, len));
                    for (const auto& f : j) {
                        const std::string path = f.value("path", "");
                        if (path.find(prefix + ".optionId") != 0) continue;
                        const auto& v = f["value"];
                        if (v.is_number_unsigned()) id = static_cast<uint32_t>(v.get<uint64_t>());
                        else if (v.is_number_integer()) id = static_cast<uint32_t>(v.get<int64_t>());
                        else if (v.is_string()) id = static_cast<uint32_t>(std::strtoull(v.get<std::string>().c_str(), nullptr, 0));
                        if (id) break;
                    }
                } catch (...) {
                    id = 0;
                }
            }
        }
    }
    std::lock_guard lock(g_cat_mu);
    g_line_cache[key] = id;
    *out_id = id;
    return id != 0;
}

// Where the registry's GameKnowledgeResource comes from: the resource service's resident copy of the game's own resource
// of its type (what kiln.assets serves and overrides) or something else. Decides how mod knowledge objects can be added
// (docs).
std::string knowledge_resource_origin(uintptr_t res) {
    const auto* A = static_cast<const KilnAssetsApi*>(g_api->service(kstr(KILN_ASSETS_SERVICE), 1));
    if (!A || A->header.size < sizeof(KilnAssetsApi) || !A->resource_data) return "kiln.assets not available";
    KilnAssetKey key{};
    std::string why;
    if (!game_resource(A, qb::kTypeKnowledge, "keen::GameKnowledgeResource", &key, &why)) return why;
    const void* p = nullptr;
    size_t len = 0;
    if (A->resource_data(&key, &p, &len) != KILN_OK || !p) return "the resource service's GameKnowledgeResource is not loaded";
    char b[160];
    std::snprintf(b, sizeof b, "%s the resource service's GameKnowledgeResource (%p, %zu bytes)",
                  reinterpret_cast<uintptr_t>(p) == res ? "is" : "is NOT", p, len);
    return b;
}

}  // namespace kiln::knowledge

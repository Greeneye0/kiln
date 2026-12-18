// SPDX-License-Identifier: MIT
// gate: binder playerState (the joined client's journal: reads of the client world's own knowledge copy through the game's journal code; nothing written or sent)
// kiln.knowledge's joined-client journal reads (0.2.0-dev.33.18, kiln#329 for sdfox945's Embervale Minimap):
// local_watch / local_read / local_unwatch of kiln_knowledge.h. A client, hosting or joined, keeps its own copy of the
// knowledge its journal shows (the client world's G38Knowledge singleton). In the client world's Post step this asks
// the client's own journal evaluator (quests/LocalQueryEval, the function the game's journal and quest pages call)
// about each watched query, again whenever the copy's version (quests/LocalKnowledgeVersion) or the world changes.
// The watch book itself is game-free (local_journal_core.h, tests/local_journal_test.cpp). Read-only: nothing is
// written to game memory and nothing is sent to the server. Static proof of the symbols:
// tests/local_journal_sigdb_test.py; RE: docs/re/quests.md "The joined client's journal".
#include <windows.h>

#include <atomic>
#include <cstdint>
#include <cstring>

#include "game_functions/quests.g.h"
#include "knowledge_internal.h"
#include "local_journal_core.h"
#include "questbuild.h"

namespace kiln::knowledge {
namespace {

namespace gf = kiln::gate::functions;

constexpr char kKnowledgeName[] = "G38Knowledge";

local::Book& book() {
    static local::Book b;
    return b;
}
std::atomic<bool> g_local_symbols{false};
std::atomic<bool> g_local_fault_logged{false};

// The game's journal result: error byte +0, flags +8 (0x04: the requirement holds; 0x01 is the save-game mark, set
// either way). opts: {u32 mode, u8 use the mode}: the modes the game's own callers pass (0 journal pages, 2 player
// quests), with the mode on as Embervale Minimap proved live (mode 0, use 1).
uint8_t eval_one(uintptr_t knowledge, const KilnKnowledgeQuery& q, uint32_t mode, void*) {
    alignas(8) uint8_t q12[64] = {};
    if (!qb::encode_query(qb::layout(), qb::Query{q.id, q.compare_value, q.compare, q.type, q.player_only}, q12,
                          sizeof q12))
        return KILN_KNOW_LOCAL_UNKNOWN;
    alignas(8) uint8_t out[16] = {};
    alignas(8) uint8_t opts[8] = {};
    std::memcpy(opts, &mode, 4);
    opts[4] = 1;
    const auto r = gf::quests::localQueryEval::call(g_owner, out, reinterpret_cast<void*>(knowledge), q12, opts);
    if (!r.ok()) {
        if (!g_local_fault_logged.exchange(true))
            KW("the client's journal evaluator failed (query 0x%08x type %u, status %d): joined-client journal reads "
               "are off",
               q.id, q.type, static_cast<int>(r.status));
        return local::kFault;
    }
    if (out[0] != 0) return KILN_KNOW_LOCAL_UNKNOWN;
    return (out[8] & 0x04) ? KILN_KNOW_LOCAL_MET : KILN_KNOW_LOCAL_UNMET;
}

void KILN_CALL on_client_post(const KilnTickInfo*, void*) {
    local::Book& b = book();
    if (b.idle()) return;
    local::Frame f;
    if (!g_local_symbols.load(std::memory_order_acquire)) {
        f.why_off = KILN_KNOW_LOCAL_WHY_NO_SYMBOLS;
    } else if (qb::layout_set() && !qb::layout().query_ok()) {
        f.why_off = KILN_KNOW_LOCAL_WHY_NO_LAYOUT;
    } else {
        f.world = g_api->world(KILN_WORLD_CLIENT);
        f.knowledge = f.world && qb::layout_set() ? g_api->singleton(f.world, kstr(kKnowledgeName)) : 0;
        if (f.knowledge) {
            const auto v = gf::quests::localKnowledgeVersion::call(g_owner, reinterpret_cast<void*>(f.knowledge));
            f.version_ok = v.ok();
            f.version = v.ok() ? v.value : 0;
            if (!v.ok()) f.why_off = KILN_KNOW_LOCAL_WHY_FAULTED;
        }
    }
    b.step(f, &eval_one, nullptr);
}

}  // namespace

KilnResult KILN_CALL local_watch(KilnOwner owner, const KilnKnowledgeQuery* queries, uint32_t count, uint32_t mode,
                                 uint64_t* out_id) {
    return book().add(owner, queries, count, mode, out_id);
}
KilnResult KILN_CALL local_read(uint64_t id, uint8_t* states, uint32_t cap, KilnKnowledgeLocalInfo* out) {
    return book().read(id, states, cap, out);
}
KilnResult KILN_CALL local_unwatch(uint64_t id) { return book().remove(id); }
void local_journal_owner_gone(KilnOwner owner) { book().drop_owner(owner); }

void local_journal_main() {
    if (!g_api->side || g_api->side() != KILN_SIDE_CLIENT) {
        book().set_off(KILN_KNOW_LOCAL_WHY_NOT_CLIENT);
        return;
    }
    const bool symbols = g_api->feature(kstr("quests.local_journal")) && gf::quests::localQueryEval::is_resolved() &&
                         gf::quests::localKnowledgeVersion::is_resolved();
    g_local_symbols.store(symbols, std::memory_order_release);
    if (!symbols) {
        book().set_off(KILN_KNOW_LOCAL_WHY_NO_SYMBOLS);
        KI("joined-client journal reads off: feature quests.local_journal is off on this build");
        return;
    }
    KilnHandle h = 0;
    if (g_api->subscribe_world_tick(g_owner, KILN_WORLD_CLIENT, KILN_TICK_POST, &on_client_post, nullptr, &h) != KILN_OK) {
        g_local_symbols.store(false, std::memory_order_release);
        book().set_off(KILN_KNOW_LOCAL_WHY_NO_SYMBOLS);
        KW("joined-client journal reads off: no client world step");
        return;
    }
    KI("joined-client journal reads on (quests.local_journal)");
}

bool local_journal_on() {
    return g_local_symbols.load(std::memory_order_acquire) && !g_local_fault_logged.load(std::memory_order_acquire);
}

}  // namespace kiln::knowledge

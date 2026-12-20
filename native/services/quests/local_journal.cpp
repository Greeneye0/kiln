// SPDX-License-Identifier: MIT
// gate: binder playerState (the joined client's journal: reads of the client world's own knowledge copy through the game's journal code; nothing written or sent)
// kiln.knowledge's joined-client journal reads (0.2.0-dev.33.17, kiln#329 for sdfox945's Embervale Minimap):
// local_watch / local_read / local_unwatch of kiln_knowledge.h. A client, hosting or joined, keeps its own copy of the
// knowledge its journal shows (the client world's G38Knowledge singleton). In the client world's Post step this asks
// the client's own journal evaluator (quests/LocalQueryEval, the function the game's journal and quest pages call)
// about each watched query, again whenever the copy's version (quests/LocalKnowledgeVersion) or the world changes. The
// client world's lifecycle (subscribe_world) tells the book a new world from an old one at the same address (STARTED's
// session) and makes the watches NO_WORLD when it stops (STOPPING), since the step does not run in the main menu.
// The watch book itself is game-free (local_journal_core.h, tests/local_journal_test.cpp). Read-only: nothing is
// written to game memory and nothing is sent to the server. Static proof of the symbols:
// tests/local_journal_sigdb_test.py; RE: docs/re/quests.md "The joined client's journal".
#include <windows.h>

#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstring>

#include "game_functions/quests.g.h"
#include "knowledge_internal.h"
#include "local_journal_core.h"
#include "questbuild.h"
#include "services/kiln_caps.h"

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
std::atomic<bool> g_poll_session{false};

// A fault of the game's journal code (either function): logged once, and the capability row goes off with it.
void local_fault(const char* what, uint32_t id, uint32_t type, int status) {
    if (g_local_fault_logged.exchange(true)) return;
    if (id)
        KW("the client's %s failed (query 0x%08x type %u, status %d): joined-client journal reads are off until the "
           "game restarts",
           what, id, type, status);
    else
        KW("the client's %s failed (status %d): joined-client journal reads are off until the game restarts", what,
           status);
    static const KilnCapsApi* c = static_cast<const KilnCapsApi*>(g_api->service(kstr(KILN_CAPS_SERVICE), 1));
    static const char kWhy[] = "kiln.knowledge: the client's journal code faulted; joined-client journal reads are off";
    if (c && c->report)
        c->report(g_owner, kstr("quests.local_journal"), KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
                  KilnStr{kWhy, sizeof kWhy - 1});
}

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
        local_fault("journal evaluator", q.id, q.type, static_cast<int>(r.status));
        return local::kFault;
    }
    if (out[0] != 0) return KILN_KNOW_LOCAL_UNKNOWN;
    return (out[8] & 0x04) ? KILN_KNOW_LOCAL_MET : KILN_KNOW_LOCAL_UNMET;
}

// The core can accept a world subscription without a destroy hook, and a tick fault ends delivery
// without STOPPING. Check the any-thread session snapshot even when world events are subscribed.
local::Frame poll_session() noexcept {
    KilnSessionInfo s{};
    s.size = sizeof s;
    try {
        if (g_api->session(&s) != KILN_OK || s.state == KILN_SESSION_NONE || !s.sessions[KILN_WORLD_CLIENT]) return {};
    } catch (...) {
        return {};
    }
    local::Frame f;
    f.world = s.worlds[KILN_WORLD_CLIENT];
    f.session = s.sessions[KILN_WORLD_CLIENT];
    return f;
}

// Sample once at entry and once after a non-empty batch, before publishing any of it. Neither the version
// getter nor the evaluator runs under the book lock.
local::Frame sample_frame(void*) {
    local::Frame f;
    if (!book().client_session(f.session)) return f;
    if (!g_local_symbols.load(std::memory_order_acquire)) {
        f.why_off = KILN_KNOW_LOCAL_WHY_NO_SYMBOLS;
    } else if (qb::layout_set() && !qb::layout().query_ok()) {
        f.why_off = KILN_KNOW_LOCAL_WHY_NO_LAYOUT;
    } else {
        if (g_poll_session.load(std::memory_order_acquire)) {
            const auto now = poll_session();
            // Keep the subscribed session on a failed or conflicting sample. The empty world
            // invalidates its reads without treating a stale sample as a new STARTED event.
            if (f.session && f.session != now.session) return f;
            f = now;
        } else f.world = g_api->world(KILN_WORLD_CLIENT);
        f.knowledge = f.world && qb::layout_set() ? g_api->singleton(f.world, kstr(kKnowledgeName)) : 0;
        if (f.knowledge) {
            const auto v = gf::quests::localKnowledgeVersion::call(g_owner, reinterpret_cast<void*>(f.knowledge));
            f.version_ok = v.ok();
            f.version = v.ok() ? v.value : 0;
            if (!v.ok()) {
                local_fault("knowledge version getter", 0, 0, static_cast<int>(v.status));
                f.why_off = KILN_KNOW_LOCAL_WHY_FAULTED;
            }
        }
    }
    return f;
}

void KILN_CALL on_client_post(const KilnTickInfo*, void*) {
    book().post(&sample_frame, &eval_one, nullptr);
}

// The client world's lifecycle: STARTED gives the new world's session (a world at the old address is still a new one),
// STOPPING ends what was read at once (the main menu has no client step to notice). Any thread.
void KILN_CALL on_world(const KilnWorldEvent* e, void*) {
    if (!e || e->size < offsetof(KilnWorldEvent, session) + sizeof(e->session) || e->kind != KILN_WORLD_CLIENT) return;
    if (e->event == KILN_WORLD_STARTED) book().world_started(e->session);
    else if (e->event == KILN_WORLD_STOPPING) book().world_stopped(e->session);
}

}  // namespace

KilnResult KILN_CALL local_watch(KilnOwner owner, const KilnKnowledgeQuery* queries, uint32_t count, uint32_t mode,
                                 uint64_t* out_id, KilnResult (*check_owner)(KilnOwner)) {
    return book().add(owner, queries, count, mode, out_id, check_owner);
}
KilnResult KILN_CALL local_read(uint64_t id, uint8_t* states, uint32_t cap, KilnKnowledgeLocalInfo* out) {
    if (g_poll_session.load(std::memory_order_acquire)) book().refresh_session(&poll_session);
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
    // Both subscriptions can allocate in the core. Handle an exception like a failed registration.
    KilnHandle h = 0;
    bool ticking = false;
    try {
        ticking = g_api->subscribe_world_tick && g_api->subscribe_world_tick(
            g_owner, KILN_WORLD_CLIENT, KILN_TICK_POST, &on_client_post, nullptr, &h) == KILN_OK;
    } catch (...) {}
    if (!ticking) {
        g_local_symbols.store(false, std::memory_order_release);
        book().set_off(KILN_KNOW_LOCAL_WHY_NO_SYMBOLS);
        KW("joined-client journal reads off: no client world step");
        return;
    }
    const bool can_poll = g_api->size >= offsetof(KilnApi, session) + sizeof(g_api->session) && g_api->session;
    g_poll_session.store(can_poll, std::memory_order_release);
    KilnHandle w = 0;
    bool events = false;
    try {
        events = g_api->subscribe_world && g_api->subscribe_world(g_owner, &on_world, nullptr, &w) == KILN_OK;
    } catch (...) {}
    if (!events) {
        if (can_poll) {
            KW("joined-client journal: no client world lifecycle events, checking the session at each read and step");
        } else {
            KW("joined-client journal: no lifecycle events or session lookup, only world and knowledge addresses available");
        }
    }
    KI("joined-client journal reads on (quests.local_journal)");
}

}  // namespace kiln::knowledge

// SPDX-License-Identifier: MIT
// kiln.knowledge's joined-client journal book (local_journal_core.h, 0.2.0-dev.33.17, kiln#329) on the host: watches,
// whole-pass publishing, revisions, world changes, faults, owner unloads, limits and the step budget; with ASan/UBSan
// and with TSan (readers on other threads while the client step publishes).
#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <thread>
#include <vector>

#include "local_journal_core.h"

using namespace kiln::knowledge;

static std::atomic<int> g_checks{0};
#define CHECK(cond)                                                                 \
    do {                                                                            \
        ++g_checks;                                                                 \
        if (!(cond)) {                                                              \
            std::fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond);    \
            std::exit(1);                                                           \
        }                                                                           \
    } while (0)

namespace {

KilnKnowledgeQuery q(uint32_t id, uint8_t type = KILN_KNOW_Q_BOOL, uint8_t cmp = KILN_KNOW_CMP_EQUALS) {
    KilnKnowledgeQuery x{};
    x.id = id;
    x.compare_value = 1;
    x.compare = cmp;
    x.type = type;
    return x;
}

// The fake game: a set of "met" ids per knowledge version; ids above 0x9000 the game cannot answer.
struct Game {
    std::atomic<uint32_t> calls{0};
    uint32_t met_below = 0;   // ids < met_below are met
    bool fault = false;
    local::Book* book = nullptr;
    uint64_t remove_on_call = 0;  // a watch the evaluator removes while the pass runs
    bool stop_on_call = false;    // the client world's STOPPING arrives (another thread) while the pass runs
};
uint8_t eval(uintptr_t knowledge, const KilnKnowledgeQuery& query, uint32_t mode, void* user) {
    auto* g = static_cast<Game*>(user);
    g->calls.fetch_add(1);
    if (knowledge != 0x5000 || mode > KILN_KNOW_MODE_PERSONAL) return 9;  // nonsense: read as UNKNOWN
    if (g->fault) return local::kFault;
    if (g->remove_on_call) {
        g->book->remove(g->remove_on_call);
        g->remove_on_call = 0;
    }
    if (g->stop_on_call) {
        g->book->world_stopped();
        g->stop_on_call = false;
    }
    if (query.id > 0x9000) return KILN_KNOW_LOCAL_UNKNOWN;
    return query.id < g->met_below ? KILN_KNOW_LOCAL_MET : KILN_KNOW_LOCAL_UNMET;
}

local::Frame in_world(uint32_t version, uintptr_t world = 0x4000, uint32_t session = 0) {
    local::Frame f;
    f.world = world;
    f.session = session;
    f.knowledge = 0x5000;
    f.version_ok = true;
    f.version = version;
    return f;
}

KilnKnowledgeLocalInfo info_of(const local::Book& b, uint64_t id, std::vector<uint8_t>* states = nullptr,
                               KilnResult* rc = nullptr) {
    KilnKnowledgeLocalInfo info{};
    info.size = sizeof info;
    std::vector<uint8_t> tmp(8192, 0xee);
    const KilnResult r = b.read(id, tmp.data(), static_cast<uint32_t>(tmp.size()), &info);
    if (rc) *rc = r;
    if (states) states->assign(tmp.begin(), tmp.begin() + (r == KILN_OK ? info.count : 0));
    return info;
}

void arguments() {
    local::Book b;
    uint64_t id = 7;
    const KilnKnowledgeQuery one[1] = {q(0x10)};
    CHECK(b.add(1, nullptr, 1, 0, &id) == KILN_ERR_INVALID_ARGUMENT && id == 0);
    CHECK(b.add(1, one, 0, 0, &id) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(b.add(1, one, 1, 3, &id) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(b.add(1, one, 1, 0, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    const KilnKnowledgeQuery zero[1] = {q(0)};
    CHECK(b.add(1, zero, 1, 0, &id) == KILN_ERR_INVALID_ARGUMENT);
    const KilnKnowledgeQuery bad_type[1] = {q(5, 4)};
    CHECK(b.add(1, bad_type, 1, 0, &id) == KILN_ERR_INVALID_ARGUMENT);
    const KilnKnowledgeQuery bad_cmp[1] = {q(5, KILN_KNOW_Q_BOOL, 3)};
    CHECK(b.add(1, bad_cmp, 1, 0, &id) == KILN_ERR_INVALID_ARGUMENT);
    std::vector<KilnKnowledgeQuery> many(local::kMaxQueries + 1, q(0x10));
    CHECK(b.add(1, many.data(), static_cast<uint32_t>(many.size()), 0, &id) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(b.add(1, many.data(), local::kMaxQueries, 0, &id) == KILN_OK && id != 0);
    // the extern kind and every mode are accepted
    const KilnKnowledgeQuery ext[1] = {q(0x77, KILN_KNOW_Q_EXTERN, KILN_KNOW_CMP_GREATER)};
    uint64_t id2 = 0;
    CHECK(b.add(1, ext, 1, KILN_KNOW_MODE_PERSONAL, &id2) == KILN_OK && id2 != id);
    // read arguments
    KilnKnowledgeLocalInfo info{};
    info.size = sizeof info - 1;
    CHECK(b.read(id2, nullptr, 0, &info) == KILN_ERR_INVALID_ARGUMENT);
    info.size = sizeof info;
    CHECK(b.read(id2, nullptr, 1, &info) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(b.read(id2, nullptr, 0, &info) == KILN_OK && info.count == 1 && info.mode == KILN_KNOW_MODE_PERSONAL);
    CHECK(b.read(999, nullptr, 0, &info) == KILN_ERR_NOT_FOUND);
    uint8_t two[2] = {0xee, 0xee};
    CHECK(b.read(id, two, 2, &info) == KILN_ERR_BUFFER_TOO_SMALL && two[0] == KILN_KNOW_LOCAL_UNKNOWN &&
          two[1] == KILN_KNOW_LOCAL_UNKNOWN && info.count == local::kMaxQueries);
    CHECK(b.remove(id) == KILN_OK && b.remove(id) == KILN_ERR_NOT_FOUND);
    std::puts("PASS arguments");
}

void passes_and_revisions() {
    local::Book b;
    Game g;
    const KilnKnowledgeQuery qs[4] = {q(1), q(2), q(3), q(0x9001)};
    uint64_t id = 0;
    CHECK(b.add(1, qs, 4, KILN_KNOW_MODE_SHARED, &id) == KILN_OK);
    std::vector<uint8_t> st;
    auto info = info_of(b, id, &st);
    CHECK(info.status == KILN_KNOW_LOCAL_NO_WORLD && info.revision == 0 && info.passes == 0);
    CHECK(st == std::vector<uint8_t>(4, KILN_KNOW_LOCAL_UNKNOWN));
    // in a world, the knowledge not there yet: reading
    local::Frame f = in_world(10);
    f.knowledge = 0;
    f.version_ok = false;
    b.step(f, &eval, &g);
    CHECK(g.calls == 0 && info_of(b, id).status == KILN_KNOW_LOCAL_READING);
    // the first pass: published whole, revision 1
    g.met_below = 3;
    b.step(in_world(10), &eval, &g);
    CHECK(g.calls == 4);
    info = info_of(b, id, &st);
    CHECK(info.status == KILN_KNOW_LOCAL_READY && info.revision == 1 && info.passes == 1 && info.knowledge_version == 10);
    CHECK(st == (std::vector<uint8_t>{KILN_KNOW_LOCAL_MET, KILN_KNOW_LOCAL_MET, KILN_KNOW_LOCAL_UNMET, KILN_KNOW_LOCAL_UNKNOWN}));
    // the same version: no call
    b.step(in_world(10), &eval, &g);
    CHECK(g.calls == 4 && info_of(b, id).revision == 1);
    // a new version with the same answers: a pass, no new revision
    b.step(in_world(11), &eval, &g);
    info = info_of(b, id);
    CHECK(g.calls == 8 && info.revision == 1 && info.passes == 2 && info.knowledge_version == 11);
    // a new version with a new answer: a new revision
    g.met_below = 4;
    b.step(in_world(12), &eval, &g);
    info = info_of(b, id, &st);
    CHECK(g.calls == 12 && info.revision == 2 && st[2] == KILN_KNOW_LOCAL_MET);
    // the world goes (main menu): states back to unknown, a new revision, no call
    b.step(local::Frame{}, &eval, &g);
    info = info_of(b, id, &st);
    CHECK(g.calls == 12 && info.status == KILN_KNOW_LOCAL_NO_WORLD && info.revision == 3 && info.passes == 0);
    CHECK(st == std::vector<uint8_t>(4, KILN_KNOW_LOCAL_UNKNOWN));
    b.step(local::Frame{}, &eval, &g);
    CHECK(info_of(b, id).revision == 3);  // nothing was known: no new revision
    // another world (same version number): read again
    b.step(in_world(12, 0x4100), &eval, &g);
    info = info_of(b, id);
    CHECK(g.calls == 16 && info.status == KILN_KNOW_LOCAL_READY && info.revision == 4);
    // a world swap while in game, no menu between: the old states go, the new world is read in the same step
    b.step(in_world(12, 0x4200), &eval, &g);
    info = info_of(b, id);
    CHECK(g.calls == 20 && info.status == KILN_KNOW_LOCAL_READY && info.passes == 1 && info.revision == 6);
    // an answer out of range reads unknown
    local::Frame odd = in_world(13);
    odd.knowledge = 0x5001;
    b.step(odd, &eval, &g);
    CHECK(info_of(b, id, &st).status == KILN_KNOW_LOCAL_READY &&
          st == std::vector<uint8_t>(4, KILN_KNOW_LOCAL_UNKNOWN));
    std::puts("PASS passes and revisions");
}

void faults_and_off() {
    local::Book b;
    Game g;
    const KilnKnowledgeQuery qs[2] = {q(1), q(2)};
    uint64_t id = 0;
    CHECK(b.add(1, qs, 2, 0, &id) == KILN_OK);
    g.met_below = 5;
    b.step(in_world(1), &eval, &g);
    CHECK(info_of(b, id).revision == 1);
    g.fault = true;
    b.step(in_world(2), &eval, &g);
    std::vector<uint8_t> st;
    auto info = info_of(b, id, &st);
    CHECK(info.status == KILN_KNOW_LOCAL_OFF && info.why == KILN_KNOW_LOCAL_WHY_FAULTED && info.revision == 2);
    CHECK(st == std::vector<uint8_t>(2, KILN_KNOW_LOCAL_UNKNOWN));
    const uint32_t calls = g.calls;
    g.fault = false;
    b.step(in_world(3), &eval, &g);
    CHECK(g.calls == calls);  // never again
    uint64_t id2 = 0;
    CHECK(b.add(1, qs, 2, 0, &id2) == KILN_ERR_UNAVAILABLE && id2 == 0);
    b.set_off(KILN_KNOW_LOCAL_WHY_NOT_CLIENT);
    CHECK(info_of(b, id).why == KILN_KNOW_LOCAL_WHY_FAULTED);  // a fault stays the reason
    // a version getter fault (the frame says FAULTED) is the same
    local::Book c;
    CHECK(c.add(1, qs, 2, 0, &id) == KILN_OK);
    local::Frame f = in_world(1);
    f.why_off = KILN_KNOW_LOCAL_WHY_FAULTED;
    c.step(f, &eval, &g);
    CHECK(info_of(c, id).why == KILN_KNOW_LOCAL_WHY_FAULTED && c.add(1, qs, 2, 0, &id2) == KILN_ERR_UNAVAILABLE);
    // a dedicated server: watches are accepted and read OFF with the reason, nothing is called
    local::Book d;
    d.set_off(KILN_KNOW_LOCAL_WHY_NOT_CLIENT);
    CHECK(d.add(1, qs, 2, 0, &id) == KILN_OK);
    const uint32_t before = g.calls;
    d.step(in_world(1), &eval, &g);
    info = info_of(d, id);
    CHECK(g.calls == before && info.status == KILN_KNOW_LOCAL_OFF && info.why == KILN_KNOW_LOCAL_WHY_NOT_CLIENT);
    std::puts("PASS faults and off");
}

void owners_and_limits() {
    local::Book b;
    Game g;
    const KilnKnowledgeQuery qs[1] = {q(1)};
    std::vector<uint64_t> ids;
    for (uint32_t i = 0; i < local::kMaxWatchesPerOwner; ++i) {
        uint64_t id = 0;
        CHECK(b.add(5, qs, 1, 0, &id) == KILN_OK);
        ids.push_back(id);
    }
    uint64_t extra = 0;
    CHECK(b.add(5, qs, 1, 0, &extra) == KILN_ERR_BUFFER_TOO_SMALL && extra == 0);
    uint64_t other = 0;
    CHECK(b.add(6, qs, 1, 0, &other) == KILN_OK);
    CHECK(b.drop_owner(5) == local::kMaxWatchesPerOwner && b.drop_owner(5) == 0);
    KilnResult rc = KILN_OK;
    info_of(b, ids[0], nullptr, &rc);
    CHECK(rc == KILN_ERR_NOT_FOUND);
    info_of(b, other, nullptr, &rc);
    CHECK(rc == KILN_OK);
    CHECK(b.add(5, qs, 1, 0, &extra) == KILN_ERR_REVOKED);  // owners are never reused
    // the book's total
    local::Book t;
    std::vector<KilnKnowledgeQuery> big(local::kMaxQueries, q(1));
    for (uint32_t i = 0; i < local::kMaxQueriesTotal / local::kMaxQueries; ++i) {
        uint64_t id = 0;
        CHECK(t.add(100 + i, big.data(), local::kMaxQueries, 0, &id) == KILN_OK);
    }
    CHECK(t.add(200, qs, 1, 0, &extra) == KILN_ERR_BUFFER_TOO_SMALL);
    CHECK(t.drop_owner(100) == 1 && t.add(200, qs, 1, 0, &extra) == KILN_OK);
    std::puts("PASS owners and limits");
}

void budget_and_removal() {
    local::Book b;
    Game g;
    g.book = &b;
    std::vector<KilnKnowledgeQuery> big(local::kMaxQueries, q(1));
    uint64_t a = 0, c = 0;
    CHECK(b.add(1, big.data(), local::kMaxQueries, 0, &a) == KILN_OK);
    CHECK(b.add(1, big.data(), local::kMaxQueries, 0, &c) == KILN_OK);
    b.step(in_world(1), &eval, &g);
    CHECK(g.calls == local::kBudget);
    CHECK((info_of(b, a).passes == 1) != (info_of(b, c).passes == 1));
    b.step(in_world(1), &eval, &g);
    CHECK(g.calls == 2 * local::kBudget && info_of(b, a).passes == 1 && info_of(b, c).passes == 1);
    // a watch removed while its pass runs: the result is dropped, nothing breaks
    const KilnKnowledgeQuery qs[3] = {q(1), q(2), q(3)};
    local::Book r;
    Game h;
    h.book = &r;
    uint64_t gone = 0, kept = 0;
    CHECK(r.add(1, qs, 3, 0, &gone) == KILN_OK && r.add(1, qs, 3, 0, &kept) == KILN_OK);
    h.remove_on_call = gone;
    r.step(in_world(1), &eval, &h);
    KilnResult rc = KILN_OK;
    info_of(r, gone, nullptr, &rc);
    CHECK(rc == KILN_ERR_NOT_FOUND && info_of(r, kept).passes == 1);
    std::puts("PASS budget and removal");
}

// The client world's lifecycle (review of 0.2.0-dev.33.17): a new world at the old address and version number is read
// again (its session), STOPPING makes the watches NO_WORLD at once (the main menu has no client step), a pass that was
// running when the world stopped publishes nothing, faults stop every game call, and watches take turns for the budget.
void lifecycle_and_turns() {
    local::Book b;
    Game g;
    g.book = &b;
    const KilnKnowledgeQuery qs[2] = {q(1), q(2)};
    uint64_t id = 0;
    CHECK(b.add(1, qs, 2, 0, &id) == KILN_OK);
    g.met_below = 2;
    b.step(in_world(5, 0x4000, 1), &eval, &g);
    auto info = info_of(b, id);
    CHECK(g.calls == 2 && info.status == KILN_KNOW_LOCAL_READY && info.revision == 1);
    // STOPPING: NO_WORLD now, states UNKNOWN, a new revision; no game call
    b.world_stopped();
    std::vector<uint8_t> st;
    info = info_of(b, id, &st);
    CHECK(g.calls == 2 && info.status == KILN_KNOW_LOCAL_NO_WORLD && info.revision == 2 && info.passes == 0);
    CHECK(st == std::vector<uint8_t>(2, KILN_KNOW_LOCAL_UNKNOWN));
    b.world_stopped();
    CHECK(info_of(b, id).revision == 2);  // nothing was known: no new revision
    // the next world at the same address, the same knowledge and the same version number: read again (session 2)
    g.met_below = 3;
    b.step(in_world(5, 0x4000, 2), &eval, &g);
    info = info_of(b, id, &st);
    CHECK(g.calls == 4 && info.status == KILN_KNOW_LOCAL_READY && info.revision == 3 &&
          st == std::vector<uint8_t>(2, KILN_KNOW_LOCAL_MET));
    // without a STOPPING (an older core or a missed event) the session alone tells the worlds apart
    b.step(in_world(5, 0x4000, 3), &eval, &g);
    info = info_of(b, id);
    CHECK(g.calls == 6 && info.status == KILN_KNOW_LOCAL_READY && info.passes == 1 && info.revision == 5);
    // the world stops while a pass runs: the pass publishes nothing
    g.stop_on_call = true;
    b.step(in_world(6, 0x4000, 3), &eval, &g);
    info = info_of(b, id, &st);
    CHECK(info.status == KILN_KNOW_LOCAL_NO_WORLD && info.passes == 0 && st == std::vector<uint8_t>(2, KILN_KNOW_LOCAL_UNKNOWN));
    // round robin: a full-budget watch and a small one, the version moving every step: both get read
    local::Book r;
    Game h;
    std::vector<KilnKnowledgeQuery> big(local::kBudget, q(1));
    uint64_t a = 0, c = 0;
    CHECK(r.add(1, big.data(), local::kBudget, 0, &a) == KILN_OK && r.add(1, qs, 2, 0, &c) == KILN_OK);
    for (uint32_t v = 1; v <= 4; ++v) r.step(in_world(v), &eval, &h);
    CHECK(info_of(r, a).passes >= 1 && info_of(r, c).passes >= 1 && h.calls == 2 * local::kBudget + 2 * 2);
    // a fault stops every game call: faulted() is what the client step checks first
    CHECK(!r.faulted());
    h.fault = true;
    r.step(in_world(9), &eval, &h);
    CHECK(r.faulted() && info_of(r, a).why == KILN_KNOW_LOCAL_WHY_FAULTED);
    local::Book v;
    CHECK(v.add(1, qs, 2, 0, &id) == KILN_OK);
    local::Frame f = in_world(1);
    f.why_off = KILN_KNOW_LOCAL_WHY_FAULTED;  // the version getter faulted
    v.step(f, &eval, &g);
    CHECK(v.faulted());
    local::Book d;
    d.set_off(KILN_KNOW_LOCAL_WHY_NOT_CLIENT);
    CHECK(!d.faulted());  // a permanent reason is not a fault: nothing is called anyway (no client step on a server)
    std::puts("PASS lifecycle and turns");
}

// Readers on other threads while the client step publishes: every read is one whole pass (all met or all unmet), and
// revisions never go back.
void threads() {
    local::Book b;
    std::vector<KilnKnowledgeQuery> qs;
    for (uint32_t i = 1; i <= 512; ++i) qs.push_back(q(i));
    uint64_t id = 0;
    CHECK(b.add(1, qs.data(), 512, 0, &id) == KILN_OK);
    std::atomic<bool> stop{false};
    std::atomic<uint32_t> reads{0};
    auto reader = [&] {
        uint64_t last = 0;
        std::vector<uint8_t> st;
        while (!stop.load()) {
            const auto info = info_of(b, id, &st);
            CHECK(info.revision >= last);
            last = info.revision;
            if (info.status == KILN_KNOW_LOCAL_READY)
                for (uint8_t s : st) CHECK(s == st[0] && s != KILN_KNOW_LOCAL_UNKNOWN);
            reads.fetch_add(1);
        }
    };
    std::thread r1(reader), r2(reader);
    std::thread owner([&] {
        while (!stop.load()) {
            uint64_t x = 0;
            const KilnKnowledgeQuery one[1] = {q(1)};
            if (b.add(9, one, 1, 0, &x) == KILN_OK) b.remove(x);
        }
    });
    Game g;
    for (uint32_t v = 1; v <= 400; ++v) {
        g.met_below = (v & 1) ? 1000 : 0;  // all met, then all unmet
        b.step(in_world(v), &eval, &g);
    }
    while (reads.load() < 200) std::this_thread::yield();
    stop = true;
    r1.join();
    r2.join();
    owner.join();
    CHECK(info_of(b, id).revision == 400);
    std::puts("PASS threads");
}

}  // namespace

int main() {
    static_assert(sizeof(KilnKnowledgeLocalInfo) == 40, "KilnKnowledgeLocalInfo is 40 bytes");
    arguments();
    passes_and_revisions();
    faults_and_off();
    owners_and_limits();
    budget_and_removal();
    lifecycle_and_turns();
    threads();
    std::printf("local_journal_test: %d checks passed\n", g_checks.load());
    return 0;
}

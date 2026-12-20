// SPDX-License-Identifier: MIT
// kiln.knowledge's joined-client journal book (local_journal_core.h, 0.2.0-dev.33.17, kiln#329) on the host: watches,
// whole-pass publishing, revisions, world changes, faults, owner unloads and the step budget; with ASan/UBSan and with
// TSan (readers on other threads while the client step publishes). Capacity: the former refusals (a 4097th query in a
// watch, a 65th watch of one mod, a 65537th query in all) are gone; a watch bigger than one step's budget is read over
// several steps and still published whole from one knowledge version, every step asks the game at most kBudget times,
// and watches take turns so none waits for ever. A test name argument runs only those tests (the .sh runs them all).
#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <functional>
#include <new>
#include <string>
#include <thread>
#include <vector>

#include "local_journal_core.h"

// Every allocation of the process, counted (memory held must come back), and one that can be made to fail: the book
// sits behind the C ABI (local_watch, the client step), so a std::bad_alloc must never leave it.
std::atomic<long> g_news{0}, g_deletes{0};
std::atomic<long> g_fail_in{-1};  // >= 0: that many allocations go through, the next one throws (once)
void* operator new(std::size_t n) {
    if (g_fail_in.load(std::memory_order_relaxed) >= 0 && g_fail_in.fetch_sub(1) == 0) throw std::bad_alloc();
    g_news.fetch_add(1, std::memory_order_relaxed);
    if (void* p = std::malloc(n ? n : 1)) return p;
    throw std::bad_alloc();
}
void operator delete(void* p) noexcept {
    if (p) g_deletes.fetch_add(1, std::memory_order_relaxed);
    std::free(p);
}
void operator delete(void* p, std::size_t) noexcept { operator delete(p); }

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

long live() { return g_news.load() - g_deletes.load(); }

KilnKnowledgeQuery q(uint32_t id, uint8_t type = KILN_KNOW_Q_BOOL, uint8_t cmp = KILN_KNOW_CMP_EQUALS) {
    KilnKnowledgeQuery x{};
    x.id = id;
    x.compare_value = 1;
    x.compare = cmp;
    x.type = type;
    return x;
}

// n queries with ids 1 .. 0x8000 over and over (all answerable by the fake game)
std::vector<KilnKnowledgeQuery> many(uint32_t n) {
    std::vector<KilnKnowledgeQuery> v;
    v.reserve(n);
    for (uint32_t i = 0; i < n; ++i) v.push_back(q(1 + i % 0x8000));
    return v;
}

// The fake game: a set of "met" ids per knowledge version; ids above 0x9000 the game cannot answer.
struct Game {
    std::atomic<uint32_t> calls{0};
    uint32_t met_below = 0;   // ids < met_below are met
    bool fault = false;
    uint32_t fault_at = 0;    // not 0: the call with this number faults
    local::Book* book = nullptr;
    uint64_t remove_on_call = 0;  // a watch the evaluator removes while the pass runs
    bool stop_on_call = false;    // the client world's STOPPING arrives (another thread) while the pass runs
    uint32_t on_call_at = 0;      // not 0: on_call runs (once) inside the call with this number
    std::function<void()> on_call;
};
uint8_t eval(uintptr_t knowledge, const KilnKnowledgeQuery& query, uint32_t mode, void* user) {
    auto* g = static_cast<Game*>(user);
    const uint32_t n = g->calls.fetch_add(1) + 1;
    if (knowledge != 0x5000 || mode > KILN_KNOW_MODE_PERSONAL) return 9;  // nonsense: read as UNKNOWN
    if (g->fault || (g->fault_at && n == g->fault_at)) return local::kFault;
    if (g->remove_on_call) {
        g->book->remove(g->remove_on_call);
        g->remove_on_call = 0;
    }
    if (g->stop_on_call) {
        g->book->world_stopped();
        g->stop_on_call = false;
    }
    if (g->on_call_at && n == g->on_call_at && g->on_call) {
        auto f = std::move(g->on_call);
        g->on_call = nullptr;
        f();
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

// The info and (when asked) every state of one read: both from the same local_read call.
KilnKnowledgeLocalInfo info_of(const local::Book& b, uint64_t id, std::vector<uint8_t>* states = nullptr,
                               KilnResult* rc = nullptr) {
    KilnKnowledgeLocalInfo info{};
    info.size = sizeof info;
    KilnResult r = b.read(id, nullptr, 0, &info);
    if (r == KILN_OK && states) {
        std::vector<uint8_t> tmp(info.count, 0xee);
        r = b.read(id, tmp.data(), info.count, &info);
        states->assign(tmp.begin(), tmp.begin() + (r == KILN_OK ? info.count : 0));
    } else if (states) {
        states->clear();
    }
    if (rc) *rc = r;
    return info;
}

std::vector<uint8_t> all(size_t n, uint8_t s) { return std::vector<uint8_t>(n, s); }

// One client step that asks the game at most kBudget times (the per-step protection); the calls it made.
uint32_t step(local::Book& b, Game& g, const local::Frame& f) {
    const uint32_t before = g.calls;
    b.step(f, &eval, &g);
    const uint32_t made = g.calls - before;
    CHECK(made <= local::kBudget);
    return made;
}

// Steps until the watch has `want` full passes (0: never within max); every step within the budget.
uint32_t steps_to_pass(local::Book& b, uint64_t id, Game& g, const local::Frame& f, uint32_t want, uint32_t max = 64) {
    for (uint32_t s = 1; s <= max; ++s) {
        step(b, g, f);
        if (info_of(b, id).passes >= want) return s;
    }
    return 0;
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
    // a bad query anywhere in a long list (past the former 4096) is still refused, and nothing is held
    std::vector<KilnKnowledgeQuery> late = many(local::kMaxQueries + 2);
    late.back() = q(0);
    CHECK(b.add(1, late.data(), static_cast<uint32_t>(late.size()), 0, &id) == KILN_ERR_INVALID_ARGUMENT && id == 0);
    std::vector<KilnKnowledgeQuery> lots(local::kMaxQueries + 1, q(0x10));
    CHECK(b.add(1, lots.data(), static_cast<uint32_t>(lots.size()), 0, &id) == KILN_OK && id != 0);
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
          two[1] == KILN_KNOW_LOCAL_UNKNOWN && info.count == local::kMaxQueries + 1);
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

// The former 4096-per-watch refusal: a 4097th query is accepted, and a watch far past one step's budget (65537 queries)
// is read over several steps, every one within the budget, and published once, whole.
void limit_per_watch() {
    local::Book b;
    Game g;
    g.met_below = 0x10000;
    std::vector<KilnKnowledgeQuery> qs = many(local::kMaxQueries + 1);
    uint64_t id = 0;
    CHECK(b.add(1, qs.data(), static_cast<uint32_t>(qs.size()), 0, &id) == KILN_OK && id != 0);
    std::vector<uint8_t> st;
    auto info = info_of(b, id, &st);
    CHECK(info.count == local::kMaxQueries + 1 && info.status == KILN_KNOW_LOCAL_NO_WORLD &&
          st == all(local::kMaxQueries + 1, KILN_KNOW_LOCAL_UNKNOWN));
    CHECK(steps_to_pass(b, id, g, in_world(1), 1) == 2);  // kBudget, then 1
    info = info_of(b, id, &st);
    CHECK(info.status == KILN_KNOW_LOCAL_READY && info.passes == 1 && info.revision == 1 && info.knowledge_version == 1);
    CHECK(st == all(local::kMaxQueries + 1, KILN_KNOW_LOCAL_MET) && g.calls == local::kMaxQueries + 1);
    std::vector<KilnKnowledgeQuery> big = many(local::kMaxQueriesTotal + 1);
    uint64_t id2 = 0;
    CHECK(b.add(1, big.data(), static_cast<uint32_t>(big.size()), 0, &id2) == KILN_OK);
    const uint32_t before = g.calls;
    CHECK(steps_to_pass(b, id2, g, in_world(1), 1) == (local::kMaxQueriesTotal + 1 + local::kBudget - 1) / local::kBudget);
    info = info_of(b, id2, &st);
    CHECK(info.status == KILN_KNOW_LOCAL_READY && info.passes == 1 && info.revision == 1 &&
          st == all(local::kMaxQueriesTotal + 1, KILN_KNOW_LOCAL_MET));
    CHECK(g.calls - before == local::kMaxQueriesTotal + 1);  // each query once: the first watch was up to date
    CHECK(info_of(b, id).passes == 1);
    std::puts("PASS limit per watch");
}

// The former 64-watches-per-owner refusal: a 65th (and 100th) watch is accepted; unloading ends them all and the owner
// cannot come back.
void limit_per_owner() {
    local::Book b;
    Game g;
    g.met_below = 2;
    const KilnKnowledgeQuery qs[1] = {q(1)};
    std::vector<uint64_t> ids;
    for (uint32_t i = 0; i < local::kMaxWatchesPerOwner + 36; ++i) {
        uint64_t id = 0;
        CHECK(b.add(5, qs, 1, 0, &id) == KILN_OK && id != 0);
        ids.push_back(id);
    }
    uint64_t other = 0;
    CHECK(b.add(6, qs, 1, 0, &other) == KILN_OK);
    CHECK(step(b, g, in_world(1)) == local::kMaxWatchesPerOwner + 37);  // all in one step: they fit the budget
    for (uint64_t id : ids) CHECK(info_of(b, id).status == KILN_KNOW_LOCAL_READY);
    CHECK(b.drop_owner(5) == local::kMaxWatchesPerOwner + 36 && b.drop_owner(5) == 0);
    KilnResult rc = KILN_OK;
    info_of(b, ids[0], nullptr, &rc);
    CHECK(rc == KILN_ERR_NOT_FOUND);
    info_of(b, ids.back(), nullptr, &rc);
    CHECK(rc == KILN_ERR_NOT_FOUND);
    info_of(b, other, nullptr, &rc);
    CHECK(rc == KILN_OK);
    uint64_t extra = 0;
    CHECK(b.add(5, qs, 1, 0, &extra) == KILN_ERR_REVOKED && extra == 0);  // owners are never reused
    std::puts("PASS limit per owner");
}

// The former 65536-queries-in-all refusal: a 65537th query is accepted, and every watch is read, the step budget
// holding every step.
void limit_total() {
    local::Book t;
    Game g;
    g.met_below = 0x10000;
    std::vector<KilnKnowledgeQuery> big = many(local::kMaxQueries);
    std::vector<uint64_t> ids;
    for (uint32_t i = 0; i < local::kMaxQueriesTotal / local::kMaxQueries; ++i) {
        uint64_t id = 0;
        CHECK(t.add(100 + i, big.data(), local::kMaxQueries, 0, &id) == KILN_OK);
        ids.push_back(id);
    }
    const KilnKnowledgeQuery qs[1] = {q(1)};
    uint64_t extra = 0;
    CHECK(t.add(200, qs, 1, 0, &extra) == KILN_OK && extra != 0);
    ids.push_back(extra);
    uint32_t steps = 0;
    for (; steps < 40 && g.calls < local::kMaxQueriesTotal + 1; ++steps) CHECK(step(t, g, in_world(1)) > 0);
    CHECK(g.calls == local::kMaxQueriesTotal + 1 && steps == local::kMaxQueriesTotal / local::kBudget + 1);
    for (uint64_t id : ids) {
        const auto info = info_of(t, id);
        CHECK(info.status == KILN_KNOW_LOCAL_READY && info.passes == 1 && info.revision == 1);
    }
    CHECK(step(t, g, in_world(1)) == 0);  // all up to date
    std::puts("PASS limit total");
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

// A watch bigger than a step is read over several steps; a reader sees the last whole pass (or UNKNOWN before the
// first) until the new one is complete; unchanged answers make a pass but no revision.
void big_watch_whole() {
    local::Book b;
    Game g;
    const uint32_t n = 2 * local::kBudget + 5;
    std::vector<KilnKnowledgeQuery> qs = many(n);
    uint64_t id = 0;
    CHECK(b.add(1, qs.data(), n, 0, &id) == KILN_OK);
    g.met_below = 0x10000;
    std::vector<uint8_t> st;
    CHECK(step(b, g, in_world(1)) == local::kBudget);
    auto info = info_of(b, id, &st);
    CHECK(info.status == KILN_KNOW_LOCAL_READING && info.passes == 0 && info.revision == 0 && st == all(n, KILN_KNOW_LOCAL_UNKNOWN));
    CHECK(step(b, g, in_world(1)) == local::kBudget);
    info = info_of(b, id, &st);
    CHECK(info.status == KILN_KNOW_LOCAL_READING && info.passes == 0 && info.revision == 0 && st == all(n, KILN_KNOW_LOCAL_UNKNOWN));
    CHECK(step(b, g, in_world(1)) == 5);
    info = info_of(b, id, &st);
    CHECK(info.status == KILN_KNOW_LOCAL_READY && info.passes == 1 && info.revision == 1 && info.knowledge_version == 1 &&
          st == all(n, KILN_KNOW_LOCAL_MET));
    CHECK(step(b, g, in_world(1)) == 0);  // up to date
    // a new version with the same answers: the old pass stays readable while the new one runs, then a pass, no revision
    CHECK(step(b, g, in_world(2)) == local::kBudget);
    info = info_of(b, id, &st);
    CHECK(info.status == KILN_KNOW_LOCAL_READY && info.passes == 1 && info.knowledge_version == 1 && st == all(n, KILN_KNOW_LOCAL_MET));
    CHECK(steps_to_pass(b, id, g, in_world(2), 2) == 2);
    info = info_of(b, id, &st);
    CHECK(info.passes == 2 && info.revision == 1 && info.knowledge_version == 2 && st == all(n, KILN_KNOW_LOCAL_MET));
    // new answers: all of the old pass until the new one is whole, then all of the new one
    g.met_below = 0;
    for (int i = 0; i < 2; ++i) {
        step(b, g, in_world(3));
        info = info_of(b, id, &st);
        CHECK(info.revision == 1 && info.knowledge_version == 2 && st == all(n, KILN_KNOW_LOCAL_MET));
    }
    step(b, g, in_world(3));
    info = info_of(b, id, &st);
    CHECK(info.passes == 3 && info.revision == 2 && info.knowledge_version == 3 && st == all(n, KILN_KNOW_LOCAL_UNMET));
    CHECK(g.calls == 3 * n);
    std::puts("PASS big watch whole");
}

// The knowledge version moves while a big watch is being read: what was read for the old version is dropped and the
// pass starts again, so a published pass never mixes versions; while the version moves every step the watch keeps its
// last whole pass. Reused version numbers after an intervening change require a fresh pass.
void version_mid_watch() {
    local::Book b;
    Game g;
    const uint32_t n = 2 * local::kBudget + 5;
    std::vector<KilnKnowledgeQuery> qs = many(n);
    uint64_t id = 0;
    CHECK(b.add(1, qs.data(), n, 0, &id) == KILN_OK);
    g.met_below = 0x10000;  // version 1: all met
    CHECK(step(b, g, in_world(1)) == local::kBudget);
    g.met_below = 0;  // version 2: none met
    CHECK(steps_to_pass(b, id, g, in_world(2), 1) == 3);
    std::vector<uint8_t> st;
    auto info = info_of(b, id, &st);
    CHECK(info.status == KILN_KNOW_LOCAL_READY && info.knowledge_version == 2 && info.revision == 1 &&
          st == all(n, KILN_KNOW_LOCAL_UNMET));  // nothing of version 1's first slice
    CHECK(g.calls == local::kBudget + n);
    // the version moves every step: no torn pass, the last whole one stays
    for (uint32_t v = 3; v < 13; ++v) {
        g.met_below = (v & 1) ? 0x10000 : 0;
        step(b, g, in_world(v));
        info = info_of(b, id, &st);
        CHECK(info.status == KILN_KNOW_LOCAL_READY && info.passes == 1 && info.knowledge_version == 2 &&
              st == all(n, KILN_KNOW_LOCAL_UNMET));
    }
    // it holds still: read in full at the version it holds at
    g.met_below = 0x10000;
    CHECK(steps_to_pass(b, id, g, in_world(13), 2) == 3);
    info = info_of(b, id, &st);
    CHECK(info.knowledge_version == 13 && info.revision == 2 && st == all(n, KILN_KNOW_LOCAL_MET));
    // Half way into version 14, back to 13. The old 13 remains readable during a fresh pass.
    CHECK(step(b, g, in_world(14)) == local::kBudget);
    CHECK(step(b, g, in_world(13)) == local::kBudget);
    info = info_of(b, id);
    CHECK(info.knowledge_version == 13 && info.passes == 2);
    CHECK(steps_to_pass(b, id, g, in_world(13), 3) == 2);
    CHECK(info_of(b, id).revision == 2 && step(b, g, in_world(13)) == 0);
    // a watch that never had a whole pass stays READING with UNKNOWN states while the version moves
    local::Book c;
    Game h;
    CHECK(c.add(1, qs.data(), n, 0, &id) == KILN_OK);
    for (uint32_t v = 1; v < 9; ++v) {
        h.met_below = (v & 1) ? 0x10000 : 0;
        step(c, h, in_world(v));
        info = info_of(c, id, &st);
        CHECK(info.status == KILN_KNOW_LOCAL_READING && info.passes == 0 && info.revision == 0 && st == all(n, KILN_KNOW_LOCAL_UNKNOWN));
    }
    std::puts("PASS version mid watch");
}

// Mixed sizes and orders: a watch bigger than the budget never holds up the others and is never held up by them; the
// work done is exactly one evaluation per query and pass.
void fair_turns() {
    for (int order = 0; order < 3; ++order) {
        local::Book b;
        Game g;
        g.met_below = 0x10000;
        const uint32_t n = 3 * local::kBudget;
        std::vector<KilnKnowledgeQuery> big = many(n);
        std::vector<KilnKnowledgeQuery> small = many(10);
        uint64_t l = 0, s1 = 0, s2 = 0;
        auto add_big = [&] { CHECK(b.add(1, big.data(), n, 0, &l) == KILN_OK); };
        auto add_small = [&](uint64_t* id) { CHECK(b.add(2, small.data(), 10, 0, id) == KILN_OK); };
        if (order == 0) { add_big(); add_small(&s1); add_small(&s2); }
        if (order == 1) { add_small(&s1); add_big(); add_small(&s2); }
        if (order == 2) { add_small(&s1); add_small(&s2); add_big(); }
        uint32_t s_ready = 0, l_ready = 0;
        for (uint32_t s = 1; s <= 8; ++s) {
            CHECK(step(b, g, in_world(1)) > 0 || (s_ready && l_ready));
            if (!s_ready && info_of(b, s1).passes == 1 && info_of(b, s2).passes == 1) s_ready = s;
            if (!l_ready && info_of(b, l).passes == 1) l_ready = s;
        }
        CHECK(s_ready && s_ready <= 2);
        CHECK(l_ready && l_ready <= 4);  // 3 steps' budget plus what the small ones took
        CHECK(g.calls == n + 20);
        std::vector<uint8_t> st;
        CHECK(info_of(b, l, &st).revision == 1 && st == all(n, KILN_KNOW_LOCAL_MET));
    }
    // two big watches both finish
    local::Book b;
    Game g;
    g.met_below = 0x10000;
    std::vector<KilnKnowledgeQuery> big = many(2 * local::kBudget + 1);
    uint64_t a = 0, c = 0;
    CHECK(b.add(1, big.data(), 2 * local::kBudget + 1, 0, &a) == KILN_OK &&
          b.add(1, big.data(), 2 * local::kBudget + 1, 0, &c) == KILN_OK);
    for (int s = 0; s < 6; ++s) step(b, g, in_world(1));
    CHECK(info_of(b, a).passes == 1 && info_of(b, c).passes == 1 && g.calls == 2 * (2 * local::kBudget + 1));
    std::puts("PASS fair turns");
}

// A mod that ends and starts a big watch every step (its list changes each frame) cannot keep another watch from being
// read: the watch that waited longest goes first.
void no_starvation() {
    local::Book b;
    Game g;
    g.met_below = 0x10000;
    std::vector<KilnKnowledgeQuery> small = many(10);
    std::vector<KilnKnowledgeQuery> big = many(local::kBudget);  // the old most a watch could hold
    uint64_t o = 0, m = 0;
    CHECK(b.add(1, small.data(), 10, 0, &o) == KILN_OK);
    CHECK(b.add(2, big.data(), local::kBudget, 0, &m) == KILN_OK);
    for (uint32_t v = 1; v <= 8; ++v) {
        CHECK(b.remove(m) == KILN_OK && b.add(2, big.data(), local::kBudget, 0, &m) == KILN_OK);
        step(b, g, in_world(v));
    }
    auto info = info_of(b, o);
    CHECK(info.status == KILN_KNOW_LOCAL_READY && info.knowledge_version >= 7);
    // the same with a watch past the budget
    std::vector<KilnKnowledgeQuery> bigger = many(local::kBudget + 100);
    for (uint32_t v = 9; v <= 16; ++v) {
        CHECK(b.remove(m) == KILN_OK && b.add(2, bigger.data(), local::kBudget + 100, 0, &m) == KILN_OK);
        step(b, g, in_world(v));
    }
    info = info_of(b, o);
    CHECK(info.status == KILN_KNOW_LOCAL_READY && info.knowledge_version >= 15);
    std::puts("PASS no starvation");
}

// More watches waiting than a step can serve. Even with a watch passed over, the step fills its budget in turn
// order and the passed-over one goes first next step.
void many_watches() {
    local::Book b;
    Game g;
    g.met_below = 0x10000;
    const KilnKnowledgeQuery one[1] = {q(1)};
    std::vector<KilnKnowledgeQuery> full = many(local::kBudget);
    std::vector<uint64_t> ids;
    uint64_t id = 0;
    CHECK(b.add(1, one, 1, 0, &id) == KILN_OK);
    ids.push_back(id);
    CHECK(b.add(1, full.data(), local::kBudget, 0, &id) == KILN_OK);  // does not fit after the first: passed over
    ids.push_back(id);
    for (uint32_t i = 0; i < local::kBudget + 102; ++i) {
        CHECK(b.add(2, one, 1, 0, &id) == KILN_OK);
        ids.push_back(id);
    }
    CHECK(step(b, g, in_world(1)) == local::kBudget);
    // served: the first, then the 1-query watches in id order until the budget is spent (one past the first kBudget)
    CHECK(info_of(b, ids[0]).passes == 1 && info_of(b, ids[1]).passes == 0);
    CHECK(info_of(b, ids[local::kBudget]).passes == 1 && info_of(b, ids[local::kBudget + 1]).passes == 0);
    CHECK(step(b, g, in_world(1)) == local::kBudget);  // the passed-over watch, whole
    CHECK(info_of(b, ids[1]).passes == 1 && info_of(b, ids[local::kBudget + 1]).passes == 0);
    CHECK(step(b, g, in_world(1)) == 103);  // the rest: 4198 one-query watches less the 4095 of the first step
    for (uint64_t x : ids) CHECK(info_of(b, x).status == KILN_KNOW_LOCAL_READY);
    CHECK(step(b, g, in_world(1)) == 0);
    std::puts("PASS many watches");
}

// The game's evaluator runs outside the book's lock: whatever it (or another thread at that moment) calls on the book
// works, and a client step entered again from inside a step does nothing.
void reentrancy() {
    local::Book b;
    Game g;
    g.book = &b;
    g.met_below = 0x10000;
    const KilnKnowledgeQuery qs[3] = {q(1), q(2), q(3)};
    uint64_t a = 0, c = 0, added = 0;
    CHECK(b.add(1, qs, 3, 0, &a) == KILN_OK && b.add(1, qs, 3, 0, &c) == KILN_OK);
    uint32_t nested = 99;
    g.on_call_at = 2;
    g.on_call = [&] {
        const uint32_t before = g.calls;
        b.step(in_world(1), &eval, &g);
        nested = g.calls - before;
    };
    CHECK(step(b, g, in_world(1)) == 6 && nested == 0);
    CHECK(info_of(b, a).passes == 1 && info_of(b, c).passes == 1 && info_of(b, a).revision == 1);
    // read, add and remove from inside
    KilnResult read_rc = KILN_ERR_INTERNAL, add_rc = KILN_ERR_INTERNAL, remove_rc = KILN_ERR_INTERNAL;
    g.on_call_at = g.calls + 1;
    g.on_call = [&] {
        info_of(b, a, nullptr, &read_rc);
        add_rc = b.add(1, qs, 3, 0, &added);
        remove_rc = b.remove(c);
    };
    step(b, g, in_world(2));
    CHECK(read_rc == KILN_OK && add_rc == KILN_OK && remove_rc == KILN_OK);
    KilnResult rc = KILN_OK;
    info_of(b, c, nullptr, &rc);
    CHECK(rc == KILN_ERR_NOT_FOUND && info_of(b, a).passes == 2);
    step(b, g, in_world(2));
    CHECK(info_of(b, added).status == KILN_KNOW_LOCAL_READY);
    // inside a big watch's slice
    const uint32_t n = 2 * local::kBudget + 1;
    std::vector<KilnKnowledgeQuery> big = many(n);
    uint64_t l = 0;
    CHECK(b.add(1, big.data(), n, 0, &l) == KILN_OK);
    nested = 99;
    g.on_call_at = g.calls + 10;
    g.on_call = [&] {
        const uint32_t before = g.calls;
        b.step(in_world(2), &eval, &g);
        nested = g.calls - before;
    };
    CHECK(steps_to_pass(b, l, g, in_world(2), 1) == 3 && nested == 0);
    std::vector<uint8_t> st;
    CHECK(info_of(b, l, &st).revision == 1 && st == all(n, KILN_KNOW_LOCAL_MET));
    std::puts("PASS reentrancy");
}

// Removal and unload between and during a big watch's slices: nothing is published for it afterwards, its memory goes,
// the others carry on, and an unloaded owner cannot add again.
void removal_and_unload() {
    const long base = live();
    {
        local::Book b;
        Game g;
        g.book = &b;
        g.met_below = 0x10000;
        const uint32_t n = 2 * local::kBudget + 5;
        std::vector<KilnKnowledgeQuery> qs = many(n);
        const KilnKnowledgeQuery one[1] = {q(1)};
        uint64_t keep = 0;
        CHECK(b.add(9, one, 1, 0, &keep) == KILN_OK);
        CHECK(step(b, g, in_world(1)) == 1);
        const long before = live();
        uint64_t l = 0;
        CHECK(b.add(7, qs.data(), n, 0, &l) == KILN_OK);
        CHECK(step(b, g, in_world(1)) == local::kBudget);  // the first slice of l: its pass is in flight
        CHECK(b.remove(l) == KILN_OK);
        CHECK(live() == before);  // the watch and its pass in flight are freed
        CHECK(step(b, g, in_world(1)) == 0);
        // removed while a slice is being read
        CHECK(b.add(7, qs.data(), n, 0, &l) == KILN_OK);
        step(b, g, in_world(1));
        g.remove_on_call = l;
        step(b, g, in_world(1));
        KilnResult rc = KILN_OK;
        info_of(b, l, nullptr, &rc);
        CHECK(rc == KILN_ERR_NOT_FOUND && step(b, g, in_world(1)) == 0 && live() == before);
        // its owner unloads while a slice is being read
        CHECK(b.add(8, qs.data(), n, 0, &l) == KILN_OK);
        step(b, g, in_world(1));
        g.on_call_at = g.calls + 7;
        g.on_call = [&] { CHECK(b.drop_owner(8) == 1); };
        step(b, g, in_world(1));
        info_of(b, l, nullptr, &rc);
        uint64_t again = 0;
        CHECK(rc == KILN_ERR_NOT_FOUND && step(b, g, in_world(1)) == 0 && b.add(8, one, 1, 0, &again) == KILN_ERR_REVOKED);
        CHECK(info_of(b, keep).status == KILN_KNOW_LOCAL_READY && info_of(b, keep).passes == 1);
        CHECK(b.remove(keep) == KILN_OK && b.idle());
    }
    CHECK(live() == base);
    std::puts("PASS removal and unload");
}

// A fault in the middle of a big watch's pass: the book is off for the process, nothing of the half-read pass shows,
// nothing calls the game again.
void fault_mid_pass() {
    local::Book b;
    Game g;
    g.met_below = 0x10000;
    const uint32_t n = 3 * local::kBudget;
    std::vector<KilnKnowledgeQuery> qs = many(n);
    uint64_t id = 0;
    CHECK(b.add(1, qs.data(), n, 0, &id) == KILN_OK);
    CHECK(steps_to_pass(b, id, g, in_world(1), 1) == 3);
    g.met_below = 0;
    step(b, g, in_world(2));
    g.fault_at = g.calls + 100;
    step(b, g, in_world(2));
    std::vector<uint8_t> st;
    auto info = info_of(b, id, &st);
    CHECK(b.faulted() && info.status == KILN_KNOW_LOCAL_OFF && info.why == KILN_KNOW_LOCAL_WHY_FAULTED);
    CHECK(info.passes == 0 && info.revision == 2 && st == all(n, KILN_KNOW_LOCAL_UNKNOWN));
    CHECK(g.calls == g.fault_at);
    g.fault_at = 0;
    CHECK(step(b, g, in_world(3)) == 0 && info_of(b, id).revision == 2);
    uint64_t id2 = 0;
    CHECK(b.add(1, qs.data(), n, 0, &id2) == KILN_ERR_UNAVAILABLE && id2 == 0);
    std::puts("PASS fault mid pass");
}

// The client world stops (or another one starts) half way through a big watch: what was read in the old world is never
// published in the new one, even at the same address and version number.
void shutdown_mid_pass() {
    local::Book b;
    Game g;
    g.book = &b;
    const uint32_t n = 2 * local::kBudget + 5;
    std::vector<KilnKnowledgeQuery> qs = many(n);
    uint64_t id = 0;
    CHECK(b.add(1, qs.data(), n, 0, &id) == KILN_OK);
    g.met_below = 0x10000;  // world A: all met
    step(b, g, in_world(5, 0x4000, 1));
    b.world_stopped();
    std::vector<uint8_t> st;
    auto info = info_of(b, id, &st);
    CHECK(info.status == KILN_KNOW_LOCAL_NO_WORLD && info.passes == 0 && info.revision == 0 && st == all(n, KILN_KNOW_LOCAL_UNKNOWN));
    g.met_below = 0;  // world B at the same place, same version number: none met
    uint32_t before = g.calls;
    CHECK(steps_to_pass(b, id, g, in_world(5, 0x4000, 2), 1) == 3);
    info = info_of(b, id, &st);
    CHECK(info.revision == 1 && st == all(n, KILN_KNOW_LOCAL_UNMET) && g.calls - before == n);
    // a new session without a STOPPING (an older core) in the middle of a pass
    g.met_below = 0x10000;
    step(b, g, in_world(6, 0x4000, 2));
    g.met_below = 0;
    before = g.calls;
    CHECK(steps_to_pass(b, id, g, in_world(6, 0x4000, 3), 1) == 3);
    info = info_of(b, id, &st);
    CHECK(st == all(n, KILN_KNOW_LOCAL_UNMET) && info.knowledge_version == 6 && g.calls - before == n);
    // STOPPING arrives while a slice is being read: it publishes nothing
    g.met_below = 0x10000;
    step(b, g, in_world(7, 0x4000, 3));
    g.stop_on_call = true;
    step(b, g, in_world(7, 0x4000, 3));
    info = info_of(b, id, &st);
    CHECK(info.status == KILN_KNOW_LOCAL_NO_WORLD && info.passes == 0 && st == all(n, KILN_KNOW_LOCAL_UNKNOWN));
    // the build is found unusable (set_off) while a slice is being read: nothing more is published
    local::Book c;
    Game h;
    h.book = &c;
    h.met_below = 0x10000;
    CHECK(c.add(1, qs.data(), n, 0, &id) == KILN_OK);
    step(c, h, in_world(1));
    step(c, h, in_world(1));
    h.on_call_at = h.calls + 3;
    h.on_call = [&] { c.set_off(KILN_KNOW_LOCAL_WHY_NO_LAYOUT); };
    step(c, h, in_world(1));
    info = info_of(c, id, &st);
    CHECK(info.status == KILN_KNOW_LOCAL_OFF && info.passes == 0 && st == all(n, KILN_KNOW_LOCAL_UNKNOWN));
    CHECK(step(c, h, in_world(1)) == 0);
    std::puts("PASS shutdown mid pass");
}

// An allocation that fails in add or in a step never leaves the book (behind the C ABI): add answers INTERNAL and holds
// nothing, a step publishes nothing, and the next step carries on.
void allocation_failure() {
    const long base = live();
    {
        local::Book b;
        Game g;
        g.met_below = 0x10000;
        const uint32_t n = 2 * local::kBudget + 1;
        std::vector<KilnKnowledgeQuery> qs = many(n);
        for (uint32_t size : {3u, n}) {
            uint32_t refused = 0;
            for (long k = 0; k < 12; ++k) {
                const long before = live();
                uint64_t id = 9;
                KilnResult rc = KILN_OK;
                bool threw = false;
                g_fail_in = k;
                try {
                    rc = b.add(1, qs.data(), size, 0, &id);
                } catch (...) {
                    threw = true;
                }
                g_fail_in = -1;
                CHECK(!threw);
                if (rc == KILN_OK) {
                    CHECK(id != 0 && b.remove(id) == KILN_OK);
                } else {
                    CHECK(rc == KILN_ERR_INTERNAL && id == 0);
                    ++refused;
                }
                CHECK(live() == before);
            }
            CHECK(refused > 0);
        }
        uint64_t id = 0, small = 0;
        const KilnKnowledgeQuery three[3] = {q(1), q(2), q(3)};
        CHECK(b.add(1, three, 3, 0, &small) == KILN_OK);
        for (long k = 0; k < 4; ++k) {  // a small watch alone (all a step of 0.2.0-dev.33.19 could hold)
            bool threw = false;
            g_fail_in = k;
            try {
                b.step(in_world(1), &eval, &g);
            } catch (...) {
                threw = true;
            }
            g_fail_in = -1;
            CHECK(!threw);
        }
        CHECK(b.add(1, qs.data(), n, 0, &id) == KILN_OK);
        for (long k = 0; k < 8; ++k) {
            bool threw = false;
            g_fail_in = k;
            try {
                b.step(in_world(1), &eval, &g);
            } catch (...) {
                threw = true;
            }
            g_fail_in = -1;
            CHECK(!threw);
        }
        CHECK(steps_to_pass(b, id, g, in_world(1), 1) > 0 && steps_to_pass(b, small, g, in_world(1), 1) > 0);
        std::vector<uint8_t> st;
        CHECK(info_of(b, id, &st).revision == 1 && st == all(n, KILN_KNOW_LOCAL_MET));
    }
    CHECK(live() == base);
    std::puts("PASS allocation failure");
}

// Memory: a pass in flight does not grow with the steps or the passes, and everything comes back when the watch goes.
void memory() {
    const long base = live();
    {
        local::Book b;
        Game g;
        g.met_below = 0x10000;
        const uint32_t n = 4 * local::kBudget + 3;
        std::vector<KilnKnowledgeQuery> qs = many(n);
        const long before = live();
        uint64_t id = 0;
        CHECK(b.add(1, qs.data(), n, 0, &id) == KILN_OK);
        step(b, g, in_world(1));
        const long first = live();
        for (int i = 0; i < 3; ++i) {
            step(b, g, in_world(1));
            CHECK(live() == first);
        }
        CHECK(steps_to_pass(b, id, g, in_world(1), 1) > 0 && live() <= first);
        const long ready = live();
        for (uint32_t v = 2; v < 12; ++v) {
            g.met_below = (v & 1) ? 0x10000 : 0;
            CHECK(steps_to_pass(b, id, g, in_world(v), v) > 0);
        }
        CHECK(live() == ready && info_of(b, id).revision == 11);
        CHECK(b.remove(id) == KILN_OK && live() == before);
    }
    CHECK(live() == base);
    std::puts("PASS memory");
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

// The same with a watch read over several steps: a read's info and states are one publication (the states match the
// version the info names), never part of a pass, and revisions never go back.
void threads_big() {
    local::Book b;
    const uint32_t n = 2 * local::kBudget + 1;
    std::vector<KilnKnowledgeQuery> qs = many(n);
    uint64_t id = 0;
    CHECK(b.add(1, qs.data(), n, 0, &id) == KILN_OK);
    std::atomic<bool> stop{false};
    std::atomic<uint32_t> reads{0};
    auto reader = [&] {
        uint64_t last = 0;
        std::vector<uint8_t> st;
        while (!stop.load()) {
            const auto info = info_of(b, id, &st);
            CHECK(info.revision >= last && info.count == n && st.size() == n);
            last = info.revision;
            if (info.status == KILN_KNOW_LOCAL_READY) {
                const uint8_t want = (info.knowledge_version & 1) ? KILN_KNOW_LOCAL_MET : KILN_KNOW_LOCAL_UNMET;
                for (uint8_t s : st) CHECK(s == want);
            } else {
                for (uint8_t s : st) CHECK(s == KILN_KNOW_LOCAL_UNKNOWN);
            }
            reads.fetch_add(1);
        }
    };
    std::thread r1(reader), r2(reader);
    std::thread owner([&] {
        const KilnKnowledgeQuery one[1] = {q(1)};
        while (!stop.load()) {
            uint64_t x = 0;
            if (b.add(9, one, 1, 0, &x) == KILN_OK) b.remove(x);
        }
    });
    Game g;
    for (uint32_t v = 1; v <= 60; ++v) {
        g.met_below = (v & 1) ? 0x10000 : 0;
        CHECK(steps_to_pass(b, id, g, in_world(v), v, 12) > 0);
    }
    while (reads.load() < 200) std::this_thread::yield();
    stop = true;
    r1.join();
    r2.join();
    owner.join();
    CHECK(info_of(b, id).revision == 60);
    std::puts("PASS threads big");
}

// A stop or a removal during a call also cancels the remaining evaluations. The next
// query might fault on a dead world, or on behalf of an owner who has already gone.
void stop_calls() {
    local::Book b;
    Game g;
    auto qs = many(local::kBudget + 10);
    uint64_t id = 0;
    CHECK(b.add(1, qs.data(), qs.size(), 0, &id) == KILN_OK);
    const auto f = in_world(1, 0x4000, 1);
    CHECK(step(b, g, f) == local::kBudget);
    g.on_call_at = g.calls + 1;
    g.on_call = [&] { b.world_stopped(); };
    g.fault_at = g.on_call_at + 1;
    CHECK(step(b, g, f) == 1 && !b.faulted());
    CHECK(info_of(b, id).status == KILN_KNOW_LOCAL_NO_WORLD);
    b.world_stopped();
    CHECK(step(b, g, f) == 0);  // a late Post for the session that just stopped
}

void revoked_calls() {
    local::Book b;
    Game g;
    auto qs = many(4);
    uint64_t a = 0, c = 0, d = 0, keep = 0;
    CHECK(b.add(1, qs.data(), 4, 0, &a) == KILN_OK && b.add(1, qs.data(), 4, 0, &c) == KILN_OK);
    CHECK(b.add(2, qs.data(), 4, 0, &d) == KILN_OK && b.add(3, qs.data(), 1, 0, &keep) == KILN_OK);
    g.on_call_at = 1;
    g.on_call = [&] {
        CHECK(b.drop_owner(1) == 2);
        CHECK(b.remove(d) == KILN_OK);
    };
    CHECK(step(b, g, in_world(1)) == 2);
    CHECK(info_of(b, keep).passes == 1);
}

void off_after_ready() {
    local::Book b;
    Game g;
    auto qs = many(local::kBudget + 3);
    uint64_t id = 0;
    CHECK(b.add(1, qs.data(), qs.size(), 0, &id) == KILN_OK);
    CHECK(steps_to_pass(b, id, g, in_world(1), 1) == 2);
    CHECK(step(b, g, in_world(2)) == local::kBudget);
    g.on_call_at = g.calls + 1;
    g.on_call = [&] { b.set_off(KILN_KNOW_LOCAL_WHY_NO_LAYOUT); };
    step(b, g, in_world(2));
    std::vector<uint8_t> states;
    auto i = info_of(b, id, &states);
    CHECK(i.status == KILN_KNOW_LOCAL_OFF && i.passes == 0 && i.knowledge_version == 0 && i.revision == 2);
    CHECK(states == all(qs.size(), KILN_KNOW_LOCAL_UNKNOWN));
    CHECK(g.calls == g.on_call_at);
}

// The source can change during the last slice. The first answer and the last
// then disagree. Neither the old version nor the new one describes this batch.
void changed_during_read() {
    local::Book b;
    Game g;
    auto qs = many(local::kBudget + 3);
    uint64_t id = 0;
    CHECK(b.add(1, qs.data(), qs.size(), 0, &id) == KILN_OK);
    auto f = in_world(1);
    CHECK(step(b, g, f) == local::kBudget);
    g.on_call_at = g.calls + 2;
    g.on_call = [&] {
        f.version = 2;
        g.met_below = 0x10000;
    };
    step(b, g, f);
    CHECK(info_of(b, id).passes == 0);
    CHECK(steps_to_pass(b, id, g, f, 1) == 2);
    std::vector<uint8_t> states;
    CHECK(info_of(b, id, &states).knowledge_version == 2 && states == all(qs.size(), KILN_KNOW_LOCAL_MET));
    CHECK(b.remove(id) == KILN_OK);
    CHECK(b.add(1, qs.data(), 3, 0, &id) == KILN_OK);
    g.on_call_at = g.calls + 2;
    g.on_call = [&] {
        f.version = 3;
        g.met_below = 0;
    };
    step(b, g, f);
    CHECK(info_of(b, id, &states).passes == 0 && states == all(3, KILN_KNOW_LOCAL_UNKNOWN));
}

void nested_invalidation() {
    for (int change = 0; change < 5; ++change) {
        local::Book b;
        Game g;
        auto qs = many(3);
        uint64_t id = 0;
        CHECK(b.add(1, qs.data(), qs.size(), 0, &id) == KILN_OK);
        const auto f = in_world(1, 0x4000, 1);
        auto next = f;
        if (change == 0) ++next.session;
        if (change == 1) ++next.world;
        if (change == 2) ++next.knowledge;
        if (change == 3) next.version_ok = false;
        if (change == 4) ++next.version;
        g.on_call_at = 2;
        g.on_call = [&] { CHECK(step(b, g, next) == 0); };
        step(b, g, f);
        CHECK(info_of(b, id).passes == 0 && g.calls == 2);
        CHECK(step(b, g, f) == 3 && info_of(b, id).passes == 1);
    }
}

void nested_fault() {
    local::Book b;
    Game g;
    auto qs = many(3);
    uint64_t id = 0;
    CHECK(b.add(1, qs.data(), qs.size(), 0, &id) == KILN_OK);
    g.on_call_at = 1;
    g.on_call = [&] {
        auto fault = in_world(2);
        fault.why_off = KILN_KNOW_LOCAL_WHY_FAULTED;
        CHECK(step(b, g, fault) == 0);
    };
    CHECK(step(b, g, in_world(1)) == 1 && b.faulted());
    CHECK(info_of(b, id).why == KILN_KNOW_LOCAL_WHY_FAULTED && step(b, g, in_world(3)) == 0);
}

// The game's version field is finite. A previously published number is no
// proof of freshness after we have already seen an intervening change.
void reused_version() {
    local::Book b;
    Game g;
    auto qs = many(local::kBudget + 1);
    uint64_t id = 0;
    CHECK(b.add(1, qs.data(), qs.size(), 0, &id) == KILN_OK);
    CHECK(steps_to_pass(b, id, g, in_world(7), 1) == 2);
    CHECK(step(b, g, in_world(8)) == local::kBudget);
    g.met_below = 0x10000;
    CHECK(steps_to_pass(b, id, g, in_world(7), 2, 2) == 2);
    std::vector<uint8_t> states;
    CHECK(info_of(b, id, &states).revision == 2 && states == all(qs.size(), KILN_KNOW_LOCAL_MET));
}

void owner_memory() {
    local::Book b;
    auto one = q(1);
    uint64_t id = 0;
    CHECK(b.add(1, &one, 1, 0, &id) == KILN_OK);
    g_fail_in = 0;
    const auto n = b.drop_owner(1);
    g_fail_in = -1;
    CHECK(n == 1 && b.idle());
    // A registration which already passed the table's owner check must ask the registry again.
    const auto lookup = [](KilnOwner owner) -> KilnResult { return owner == 1 ? KILN_ERR_REVOKED : KILN_OK; };
    CHECK(b.add(1, &one, 1, 0, &id) == KILN_ERR_INTERNAL && id == 0);  // no registry to consult
    CHECK(b.add(1, &one, 1, 0, &id, lookup) == KILN_ERR_REVOKED && id == 0);
    CHECK(b.add(2, &one, 1, 0, &id, lookup) == KILN_OK);
}

void evaluator_exception() {
    local::Book b;
    Game g;
    auto one = q(1);
    uint64_t id = 0;
    CHECK(b.add(1, &one, 1, 0, &id) == KILN_OK);
    g.on_call_at = 1;
    g.on_call = [] { throw 42; };
    bool threw = false;
    try {
        step(b, g, in_world(1));
    } catch (...) {
        threw = true;
    }
    CHECK(!threw && b.faulted() && info_of(b, id).passes == 0);
}

void idle_work() {
    local::Book b;
    Game g;
    const auto f = in_world(1);
    auto one = q(1);
    uint64_t id = 0;
    for (uint32_t i = 0; i < local::kBudget * 3; ++i) CHECK(b.add(1, &one, 1, 0, &id) == KILN_OK);
    for (int i = 0; i < 3; ++i) CHECK(step(b, g, f) == local::kBudget);
    const auto before = g_news.load();
    CHECK(step(b, g, f) == 0 && g_news.load() == before);
    CHECK(b.add(1, &one, 1, 0, &id) == KILN_OK);
    CHECK(step(b, g, f) == 1 && info_of(b, id).passes == 1);
}

// Two 4097-query watches cannot both finish in two steps. If each step only starts a new pass, neither
// ever publishes, even though there is time to finish one and rotate to the other in the next window.
void short_windows() {
    local::Book b;
    Game g;
    auto qs = many(local::kBudget + 1);
    uint64_t a = 0, c = 0;
    CHECK(b.add(1, qs.data(), qs.size(), 0, &a) == KILN_OK && b.add(2, qs.data(), qs.size(), 0, &c) == KILN_OK);
    for (uint32_t version = 1; version <= 8; ++version) {
        g.met_below = version & 1 ? 0x10000 : 0;
        step(b, g, in_world(version));
        step(b, g, in_world(version));
    }
    CHECK(info_of(b, a).passes == 4 && info_of(b, c).passes == 4);
    // A request for the last slice cannot monopolize a new version, or suppress a small watch.
    uint64_t small = 0;
    CHECK(b.add(3, qs.data(), 1, 0, &small) == KILN_OK);
    for (uint32_t version = 9; version <= 20; ++version) step(b, g, in_world(version));
    CHECK(info_of(b, small).knowledge_version >= 18);

    // The same problem recurs with longer reads if each partial pass always goes straight to the back.
    for (uint32_t width : {3u, 5u, 9u}) {
        local::Book t;
        Game h;
        auto big = many((width - 1) * local::kBudget + 1);
        CHECK(t.add(1, big.data(), big.size(), 0, &a) == KILN_OK && t.add(2, big.data(), big.size(), 0, &c) == KILN_OK);
        for (uint32_t version = 1; version <= 4 * width; ++version) {
            h.met_below = version & 1 ? 0x10000 : 0;
            for (uint32_t i = 0; i < width; ++i) step(t, h, in_world(version));
        }
        for (auto id : {a, c}) {
            std::vector<uint8_t> states;
            auto info = info_of(t, id, &states);
            CHECK(info.passes > 1 && info.knowledge_version >= 4 * width - 1);
            CHECK(states == all(big.size(), info.knowledge_version & 1 ? KILN_KNOW_LOCAL_MET : KILN_KNOW_LOCAL_UNMET));
        }
    }
}

// A partial pass always starting on the last step of a version gets turns but never a result.
// Every watch here can finish on its own at each version, although all three cannot fit together.
void mixed_windows() {
    constexpr auto budget = local::kBudget;
    for (uint32_t width : {2u, 3u, 5u}) {
        local::Book b;
        Game g;
        auto qs = many((width - 1) * budget + 1);
        uint64_t small = 0, big = 0, full = 0;
        CHECK(b.add(1, qs.data(), 1, 0, &small) == KILN_OK);
        CHECK(b.add(2, qs.data(), qs.size(), 0, &big) == KILN_OK);
        CHECK(b.add(3, qs.data(), budget, 0, &full) == KILN_OK);
        for (uint32_t v = 1; v <= 24; ++v) {
            g.met_below = v & 1 ? 0x10000 : 0;
            for (uint32_t i = 0; i < width; ++i) step(b, g, in_world(v));
        }
        for (auto id : {small, big, full}) {
            std::vector<uint8_t> states;
            auto info = info_of(b, id, &states);
            CHECK(info.passes > 1 && info.knowledge_version >= 20);
            CHECK(states == all(info.count, info.knowledge_version & 1 ? KILN_KNOW_LOCAL_MET : KILN_KNOW_LOCAL_UNMET));
        }
    }
}

// A crowd of tiny watches fits in the final slice. They should not each take the first
// step of a separate version while the same longer read keeps restarting.
void busy_windows() {
    local::Book b;
    Game g;
    auto qs = many(local::kBudget + 1);
    std::vector<uint64_t> small(128);
    for (auto& id : small) CHECK(b.add(1, qs.data(), 1, 0, &id) == KILN_OK);
    uint64_t big = 0;
    CHECK(b.add(2, qs.data(), qs.size(), 0, &big) == KILN_OK);
    for (uint32_t v = 1; v <= 8; ++v) {
        step(b, g, in_world(v));
        step(b, g, in_world(v));
    }
    CHECK(info_of(b, big).passes > 1 && info_of(b, big).knowledge_version >= 7);
    for (auto id : small) CHECK(info_of(b, id).knowledge_version >= 7);
}

// A changing version can prevent a long read. Once it settles, even a mod replacing an entire
// budget of other work every step must not keep a persistent watch from finishing.
void stable_under_load() {
    local::Book b;
    Game g;
    auto qs = many(local::kMaxQueriesTotal + 1);
    uint64_t big = 0, small = 0, transient = 0;
    CHECK(b.add(1, qs.data(), qs.size(), 0, &big) == KILN_OK);
    CHECK(b.add(2, qs.data(), 12, 0, &small) == KILN_OK);
    auto tick = [&](uint32_t version) {
        if (transient) CHECK(b.remove(transient) == KILN_OK);
        CHECK(b.add(3, qs.data(), local::kBudget, 0, &transient) == KILN_OK);
        step(b, g, in_world(version));
    };
    for (uint32_t v = 1; v <= 30; ++v) tick(v);
    CHECK(!info_of(b, big).passes && info_of(b, small).knowledge_version >= 27);
    g.met_below = 0x10000;
    for (int i = 0; i < 40; ++i) tick(31);
    std::vector<uint8_t> states;
    auto info = info_of(b, big, &states);
    CHECK(info.passes == 1 && info.knowledge_version == 31 && states == all(qs.size(), KILN_KNOW_LOCAL_MET));
    CHECK(info_of(b, small).knowledge_version == 31);
}

// Use a second independent sample, as the real Post does. Recheck every result in the batch before
// publishing any of it, including when the getter faults or a world changes during that second sample.
void confirmation() {
    struct Context : Game {
        local::Frame next = in_world(2, 0x4000, 1);
        unsigned samples = 0;
        bool change_session = false;
    };
    auto finish = [](void* user) -> local::Frame {
        auto& ctx = *static_cast<Context*>(user);
        ++ctx.samples;
        if (ctx.change_session) ctx.book->world_started(2);
        return ctx.next;
    };
    local::Book b;
    Context ctx;
    ctx.book = &b;
    uint32_t session = 0;
    b.world_started(1);
    CHECK(b.client_session(session) && session == 1);
    uint64_t a = 0, c = 0;
    auto one = q(1);
    CHECK(b.add(1, &one, 1, 0, &a) == KILN_OK && b.add(2, &one, 1, 0, &c) == KILN_OK);
    b.step(in_world(1, 0x4000, 1), &eval, &ctx, finish);
    CHECK(ctx.samples == 1 && ctx.calls == 2 && !info_of(b, a).passes && !info_of(b, c).passes);
    b.step(ctx.next, &eval, &ctx, finish);
    CHECK(ctx.samples == 2 && info_of(b, a).passes == 1 && info_of(b, c).passes == 1);
    b.step(ctx.next, &eval, &ctx, finish);
    CHECK(ctx.samples == 2 && ctx.calls == 4);  // no second sample without work
    ctx.change_session = true;
    ctx.next.version = 3;
    b.step(ctx.next, &eval, &ctx, finish);
    CHECK(ctx.samples == 3 && b.client_session(session) && session == 2);
    CHECK(!info_of(b, a).passes && !info_of(b, c).passes && info_of(b, a).revision == 2);
    CHECK(step(b, ctx, ctx.next) == 0);  // the late frame for session 1
    b.world_stopped(1);  // a late event also cannot end the new session
    CHECK(b.client_session(session) && session == 2);
    ctx.change_session = false;
    ctx.next.session = 2;
    b.step(ctx.next, &eval, &ctx, finish);
    CHECK(info_of(b, a).passes == 1 && info_of(b, a).revision == 3);
    b.world_stopped(2);
    CHECK(!b.client_session(session) && info_of(b, a).status == KILN_KNOW_LOCAL_NO_WORLD);
    CHECK(step(b, ctx, ctx.next) == 0);
    b.world_started(3);
    ctx.next.session = 3;
    ctx.next.why_off = KILN_KNOW_LOCAL_WHY_FAULTED;
    b.step(in_world(3, 0x4000, 3), &eval, &ctx, finish);
    CHECK(b.faulted() && !info_of(b, a).passes && !info_of(b, c).passes);
    CHECK(!b.client_session(session) && ctx.samples == 5);
}

// The array belongs to the caller, even if it is destroyed before the first read. A known answer only in
// an early slice still causes one revision when forgotten. A whole UNKNOWN pass causes no revision on forget.
void lifetime_and_forget() {
    local::Book b;
    Game g;
    uint64_t id = 0;
    const uint32_t n = local::kBudget + 3;
    {
        std::vector<KilnKnowledgeQuery> qs(n, q(0x9001));
        qs.front() = q(1);
        CHECK(b.add(1, qs.data(), n, 0, &id) == KILN_OK);
        qs.front() = q(0x9001);
    }
    CHECK(steps_to_pass(b, id, g, in_world(1), 1) == 2);
    std::vector<uint8_t> st;
    CHECK(info_of(b, id, &st).revision == 1 && st.front() == KILN_KNOW_LOCAL_UNMET && st.back() == KILN_KNOW_LOCAL_UNKNOWN);
    CHECK(step(b, g, in_world(2)) == local::kBudget);
    auto missing = in_world(2);
    missing.version_ok = false;
    CHECK(step(b, g, missing) == 0);
    CHECK(info_of(b, id, &st).revision == 2 && st == all(n, KILN_KNOW_LOCAL_UNKNOWN));
    auto odd = in_world(2);
    ++odd.knowledge;  // the test evaluator cannot answer at this address
    CHECK(steps_to_pass(b, id, g, odd, 1) == 2);
    CHECK(info_of(b, id, &st).revision == 3 && st == all(n, KILN_KNOW_LOCAL_UNKNOWN));
    b.world_stopped();
    CHECK(info_of(b, id).revision == 3 && info_of(b, id).passes == 0);
}

// The first version getter, evaluator and confirming getter can all reenter Post. Only the outer Post
// is allowed to call the game. A fault from the getter prevents all future calls.
void post_reentry() {
    struct Client : Game {
        uint32_t samples = 0;
        static local::Frame sample(void* user) {
            auto& c = *static_cast<Client*>(user);
            if (++c.samples == 3) throw std::bad_alloc();
            c.book->post(&sample, &eval, user);
            return in_world(1);
        }
    };
    local::Book b;
    Client c;
    c.book = &b;
    auto qs = many(local::kBudget + 1);
    uint64_t id = 0;
    CHECK(b.add(1, qs.data(), qs.size(), 0, &id) == KILN_OK);
    c.on_call_at = 1;
    c.on_call = [&] { b.post(&Client::sample, &eval, &c); };
    b.post(&Client::sample, &eval, &c);
    CHECK(c.samples == 2 && c.calls == local::kBudget && !info_of(b, id).passes);
    b.post(&Client::sample, &eval, &c);
    CHECK(c.samples == 3 && b.faulted() && info_of(b, id).why == KILN_KNOW_LOCAL_WHY_FAULTED);
    b.post(&Client::sample, &eval, &c);
    CHECK(c.samples == 3 && c.calls == local::kBudget);
}

// Both entry points share one budget. A pre-sampled frame arriving during the initial getter
// may invalidate the outer frame, but cannot run a second batch of queries.
void nested_sample() {
    struct Client : Game {
        uint32_t samples = 0;
        static local::Frame sample(void* user) {
            auto& c = *static_cast<Client*>(user);
            auto f = in_world(1);
            if (++c.samples == 1) c.book->step(f, &eval, user);
            return f;
        }
    };
    local::Book b;
    Client c;
    c.book = &b;
    auto qs = many(local::kBudget + 1);
    uint64_t id = 0;
    CHECK(b.add(1, qs.data(), qs.size(), 0, &id) == KILN_OK);
    b.post(&Client::sample, &eval, &c);
    CHECK(c.samples == 2 && c.calls == local::kBudget && !info_of(b, id).passes);
    c.on_call_at = c.calls + 1;
    c.on_call = [&] { b.post(&Client::sample, &eval, &c); };
    CHECK(step(b, c, in_world(1)) == 1 && c.samples == 2 && info_of(b, id).passes == 1);
}

// If a getter is already in progress, its old sample must not undo a stop or a newer
// observation before the evaluator even starts. No session has been heard at first use.
void stale_first_sample() {
    struct Client : Game {
        bool stop = false;
        uint32_t samples = 0;
        static local::Frame sample(void* user) {
            auto& c = *static_cast<Client*>(user);
            if (++c.samples == 1) {
                if (c.stop) c.book->world_stopped();
                else c.book->step(in_world(2, 0x4001), &eval, user);
            }
            return in_world(1);
        }
    };
    for (bool stop : {true, false}) {
        local::Book b;
        Client c;
        c.book = &b;
        c.stop = stop;
        uint64_t id = 0;
        auto one = q(1);
        CHECK(b.add(1, &one, 1, 0, &id) == KILN_OK);
        b.post(&Client::sample, &eval, &c);
        CHECK(c.calls == 0 && c.samples == 1);
        CHECK(info_of(b, id).status == (stop ? KILN_KNOW_LOCAL_NO_WORLD : KILN_KNOW_LOCAL_READING));
        if (stop) CHECK(step(b, c, in_world(1)) == 0);  // no new session yet
        b.world_started(1);
        CHECK(step(b, c, in_world(2, 0x4001, 1)) == 1 && info_of(b, id).passes == 1);
    }
}

// Two confirmed windows can be separated by a change during evaluation and a second change
// before the next step. The intervening version never had a usable step.
void interrupted_windows() {
    local::Book b;
    Game g;
    auto qs = many(2 * local::kBudget + 1);
    uint64_t a = 0, c = 0;
    CHECK(b.add(1, qs.data(), qs.size(), 0, &a) == KILN_OK);
    CHECK(b.add(2, qs.data(), qs.size(), 0, &c) == KILN_OK);
    for (uint32_t version = 1; version < 25; version += 2) {
        auto f = in_world(version);
        for (int i = 0; i < 3; ++i) step(b, g, f);
        g.on_call_at = g.calls + 1;
        g.on_call = [&] { ++f.version; };
        step(b, g, f);
    }
    CHECK(info_of(b, a).passes > 1 && info_of(b, c).passes > 1);
}

// Both reads have time to finish individually in every long window. Short versions in
// between must not permanently assign all the usable starts to just one of them.
void periodic_windows() {
    for (uint32_t period : {2u, 3u, 4u}) {
        for (uint32_t width : {2u, 3u, 5u}) {
            local::Book b;
            Game g;
            auto qs = many((width - 1) * local::kBudget + 1);
            uint64_t ids[2]{};
            for (auto& id : ids) CHECK(b.add(1, qs.data(), qs.size(), 0, &id) == KILN_OK);
            for (uint32_t v = 1; v <= 16 * period; ++v) {
                g.met_below = v % period ? 0 : 0x10000;
                for (uint32_t i = 0; i < (v % period ? 1 : width); ++i) step(b, g, in_world(v));
            }
            for (auto id : ids) {
                std::vector<uint8_t> states;
                auto info = info_of(b, id, &states);
                CHECK(info.passes > 1 && info.knowledge_version > 8 * period);
                CHECK(info.knowledge_version % period == 0 && states == all(qs.size(), KILN_KNOW_LOCAL_MET));
            }
        }
    }
}

// A one-step watch never needs the retry a larger one does. Rotating once per version
// can therefore give all the long versions to the same one-step watch.
void mixed_periods() {
    constexpr auto budget = local::kBudget;
    auto run = [](const std::vector<uint32_t>& counts, const std::vector<uint32_t>& durations) {
        local::Book b;
        Game g;
        auto qs = many(*std::max_element(counts.begin(), counts.end()));
        std::vector<uint64_t> ids(counts.size());
        for (size_t i = 0; i < counts.size(); ++i)
            CHECK(b.add(i + 1, qs.data(), counts[i], 0, &ids[i]) == KILN_OK);
        const auto versions = 24 * durations.size();
        for (uint32_t v = 1; v <= versions; ++v) {
            g.met_below = v & 1 ? 0x10000 : 0;
            for (uint32_t i = 0; i < durations[(v - 1) % durations.size()]; ++i) step(b, g, in_world(v));
        }
        for (auto id : ids) {
            std::vector<uint8_t> states;
            const auto info = info_of(b, id, &states);
            CHECK(info.passes > 1 && info.knowledge_version > versions / 2);
            CHECK(states == all(info.count, info.knowledge_version & 1 ? KILN_KNOW_LOCAL_MET : KILN_KNOW_LOCAL_UNMET));
        }
    };
    run({1, budget + 1, budget}, {1, 1, 2});
    run({1, budget + 1, 2 * budget + 1}, {2, 1, 1, 3});
    run({1, budget + 1}, {1, 2, 1, 1, 2});
}

// A missing singleton or a new world cancels the answers, but a series of three-step
// opportunities must still allow a three-step watch to finish and the next one to take a turn.
void lifecycle_windows() {
    for (bool sessions : {false, true}) {
        local::Book b;
        Game g;
        auto qs = many(2 * local::kBudget + 1);
        uint64_t ids[2]{};
        uint32_t finished[2]{};
        for (auto& id : ids) CHECK(b.add(1, qs.data(), qs.size(), 0, &id) == KILN_OK);
        for (uint32_t i = 1; i <= 16; ++i) {
            if (sessions) b.world_started(i);
            auto f = in_world(7, 0x4000, sessions ? i : 1);
            g.met_below = i & 1 ? 0x10000 : 0;
            for (int j = 0; j < 3; ++j) step(b, g, f);
            for (int j = 0; j < 2; ++j) {
                std::vector<uint8_t> states;
                if (info_of(b, ids[j], &states).passes) {
                    ++finished[j];
                    CHECK(states == all(qs.size(), i & 1 ? KILN_KNOW_LOCAL_MET : KILN_KNOW_LOCAL_UNMET));
                }
            }
            if (sessions) b.world_stopped(i);
            else {
                f.knowledge = 0;
                f.version_ok = false;
                CHECK(step(b, g, f) == 0);
            }
            for (auto id : ids) {
                std::vector<uint8_t> states;
                CHECK(!info_of(b, id, &states).passes && states == all(qs.size(), KILN_KNOW_LOCAL_UNKNOWN));
            }
        }
        CHECK(finished[0] > 1 && finished[1] > 1);
    }
}

struct Test {
    const char* name;
    void (*run)();
};
const Test kTests[] = {
    {"arguments", arguments},
    {"passes_and_revisions", passes_and_revisions},
    {"faults_and_off", faults_and_off},
    {"limit_per_watch", limit_per_watch},
    {"limit_per_owner", limit_per_owner},
    {"limit_total", limit_total},
    {"budget_and_removal", budget_and_removal},
    {"big_watch_whole", big_watch_whole},
    {"version_mid_watch", version_mid_watch},
    {"fair_turns", fair_turns},
    {"many_watches", many_watches},
    {"no_starvation", no_starvation},
    {"reentrancy", reentrancy},
    {"removal_and_unload", removal_and_unload},
    {"fault_mid_pass", fault_mid_pass},
    {"shutdown_mid_pass", shutdown_mid_pass},
    {"allocation_failure", allocation_failure},
    {"memory", memory},
    {"lifecycle_and_turns", lifecycle_and_turns},
    {"threads", threads},
    {"threads_big", threads_big},
    {"stop_calls", stop_calls},
    {"revoked_calls", revoked_calls},
    {"off_after_ready", off_after_ready},
    {"changed_during_read", changed_during_read},
    {"nested_invalidation", nested_invalidation},
    {"nested_fault", nested_fault},
    {"reused_version", reused_version},
    {"owner_memory", owner_memory},
    {"evaluator_exception", evaluator_exception},
    {"idle_work", idle_work},
    {"short_windows", short_windows},
    {"mixed_windows", mixed_windows},
    {"busy_windows", busy_windows},
    {"stable_under_load", stable_under_load},
    {"confirmation", confirmation},
    {"lifetime_and_forget", lifetime_and_forget},
    {"post_reentry", post_reentry},
    {"nested_sample", nested_sample},
    {"stale_first_sample", stale_first_sample},
    {"interrupted_windows", interrupted_windows},
    {"periodic_windows", periodic_windows},
    {"mixed_periods", mixed_periods},
    {"lifecycle_windows", lifecycle_windows},
};

}  // namespace

int main(int argc, char** argv) {
    static_assert(local::kBudget == 4096, "the shared journal budget is 4096 evaluations per client step");
    static_assert(sizeof(KilnKnowledgeLocalInfo) == 40, "KilnKnowledgeLocalInfo is 40 bytes");
    unsigned groups = 0;
    for (const Test& t : kTests) {
        bool run = argc < 2;
        for (int i = 1; i < argc; ++i) run |= std::strcmp(argv[i], t.name) == 0;
        if (run) {
            t.run();
            ++groups;
        }
    }
    std::printf("local_journal_test: %u groups, %d checks passed\n", groups, g_checks.load());
    return 0;
}

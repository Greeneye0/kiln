// SPDX-License-Identifier: MIT
// Host tests of the build-piece producer's rules (build_core.h) on the real broker (queue.h): tests/run.sh.
// A scripted loop head (the player's row in a placement program: its event array, the attempt's facts) visited step
// after step: an attempt is held before the program sees it, a cancel drops it, an allow or any release hands it back
// exactly once and in capture order, changed facts or another life drop it, the fail-open paths leave the array as the
// game made it, and housekeeping releases, ends and expires what the loop does not take back.
#include <cstdio>
#include <cstring>
#include <future>
#include <map>
#include <set>
#include <thread>
#include <vector>

#include "../build_core.h"

using namespace kiln::decisions;
using build::Facts;

static int g_pass = 0, g_fail = 0;
#define CHECK(x) ((x) ? ++g_pass : (++g_fail, std::printf("FAIL line %d: %s\n", __LINE__, #x)))

// Event pointers of the scripted sequence resource: placements and other events.
constexpr uintptr_t A = 0x10a0, B = 0x10b0, C = 0x10c0, D = 0x10d0;  // placements
constexpr uintptr_t OTHER = 0x2000, OTHER2 = 0x2010;                  // not placements

static Facts facts_of(uint32_t kind, uint32_t item, uint32_t material, double x, double y, double z, float qw = 1.0f) {
    Facts f;
    f.edit_kind = kind, f.item = item, f.material = material;
    const double p[3] = {x, y, z};
    for (int i = 0; i < 3; ++i) {
        const int64_t v = static_cast<int64_t>(p[i] * 4294967296.0);
        std::memcpy(f.transform + 8 * i, &v, sizeof v);
    }
    const float q[4] = {0.0f, 0.0f, 0.0f, qw};
    std::memcpy(f.transform + 0x18, q, sizeof q);
    f.transform[0x30] = 0x5a;  // the bytes after the rotation are compared too
    return f;
}

// One player's loop head, scripted.
struct Ports {
    bool on = true, server = true, hold_ok = true, life = true;
    uint32_t interest = 2;  // 0 none, 1 list, 2 all
    std::set<uint32_t> ids;
    uint32_t e = 7;
    uint64_t ep = 1, st = 10;
    std::map<uint32_t, Row> rows;
    Facts f = facts_of(build::kEditBlock, 501, 77, 10.5, 20.25, -3.0);
    std::vector<uintptr_t> arr = std::vector<uintptr_t>(16);
    uint64_t count = 0, cap = 16;
    int place_calls = 0, facts_calls = 0;

    bool armed() const { return on; }
    bool server_world() const { return server; }
    bool any_interest() const { return interest != 0; }
    uint32_t player() const { return e; }
    build::Window window() { return build::Window{arr.data(), &count, cap}; }
    uint64_t epoch() const { return ep; }
    uint64_t step() const { return st; }
    bool is_place(uintptr_t ev) { return ++place_calls, ev >= A && ev <= D; }
    Facts facts() { return ++facts_calls, f; }
    bool same_life(const KilnEventEntityKey& k) const {
        auto it = rows.find(k.entity);
        return life && it != rows.end() && it->second.key.life_serial == k.life_serial;
    }
    bool interested(uint32_t x) const { return interest == 2 || (interest == 1 && ids.count(x)); }
    bool holding() const { return hold_ok; }
    bool row(uint32_t x, uint64_t, Row* out) const {
        auto it = rows.find(x);
        if (it == rows.end()) return false;
        *out = it->second;
        return true;
    }

    void window_is(std::vector<uintptr_t> v) {
        arr.assign(cap, 0);
        for (size_t i = 0; i < v.size(); ++i) arr[i] = v[i];
        count = v.size();
    }
    std::vector<uintptr_t> seen() const { return std::vector<uintptr_t>(arr.begin(), arr.begin() + static_cast<long>(count)); }
};

static Row row_of(uint32_t e, uint64_t serial) {
    Row r;
    r.key.entity = e;
    r.key.flags = KILN_EVENT_KEY_SPAWN_TIME;
    r.key.spawn_time = 9000 + e;
    r.key.life_serial = serial;
    r.has_position = 1;
    return r;
}

// Housekeeping's view of the world.
struct World {
    Ports* p;
    std::set<uint32_t> dropped_interest;
    bool covers(uint32_t e) const { return !dropped_interest.count(e) && p->interested(e); }
    bool same_life(const KilnEventEntityKey& k) const { return p->same_life(k); }
};

static uint32_t finish_with(Finish& f, void* user) { return build::finish(f, *static_cast<Ports*>(user)); }

static std::vector<KilnDecisionRequestV1> drain_requests(Broker& b, uint64_t step) {
    uint64_t batch = 0;
    uint32_t n = 0, req = 0;
    b.begin_requests(&batch, &n);
    std::vector<KilnDecisionRequestV1> v(n);
    if (n) b.read_requests(batch, v.data(), n, sizeof(KilnDecisionRequestV1), &req);
    b.ack_requests(batch, step);
    return v;
}
static std::map<uint64_t, KilnDecisionOutcomeV1> drain_outcomes(Broker& b, uint64_t step) {
    std::map<uint64_t, KilnDecisionOutcomeV1> m;
    uint64_t batch = 0;
    uint32_t n = 0, req = 0;
    b.begin_outcomes(&batch, &n);
    std::vector<KilnDecisionOutcomeV1> v(n);
    if (n && b.read_outcomes(batch, v.data(), n, sizeof(KilnDecisionOutcomeV1), &req) == KILN_OK)
        for (auto& o : v) m[o.request_id] = o;
    b.ack_outcomes(batch, step);
    return m;
}
static KilnDecisionAnswerV1 answer_of(const KilnDecisionRequestV1& r, bool allow) {
    KilnDecisionAnswerV1 a{};
    a.size = sizeof a;
    a.kind = r.kind;
    a.request_id = r.request_id;
    a.world_epoch = r.world_epoch;
    a.allow = allow;
    return a;
}
static uint32_t answer(Broker& b, const KilnDecisionRequestV1& r, bool allow, uint64_t step) {
    KilnDecisionReceiptV1 rc{};
    return b.answer(answer_of(r, allow), &rc, step) == KILN_OK ? rc.terminal_status : 0;
}

// One step of the game: the broker's and the producer's window_begin, then the loop head's visit.
static uint32_t step_to(Ports& p, Broker& b, build::Holds& h, uint64_t step, std::vector<uintptr_t> window, uint32_t program = build::kEditBlock) {
    p.st = step;
    b.window_begin(p.ep, step);
    World w{&p, {}};
    h.housekeeping(p.ep, step, b, w);
    p.window_is(std::move(window));
    return h.visit(p, b, program);
}

static void test_fast_exits() {
    Broker b;
    build::Holds h;
    Ports p;
    b.attach(9);
    p.rows[7] = row_of(7, 3);

    p.on = false;
    p.window_is({A});
    CHECK(h.visit(p, b, build::kEditBlock) == 0 && p.seen() == std::vector<uintptr_t>{A} && p.place_calls == 0);
    p.on = true;

    // a hosting client's client or prediction world: the game's own placement, nothing read
    p.server = false;
    CHECK(h.visit(p, b, build::kEditBlock) == 0 && p.seen() == std::vector<uintptr_t>{A} && h.stats.foreign.load() == 1 && p.place_calls == 0);
    p.server = true;

    // nobody listens and nothing is held: no lock, no event read
    p.interest = 0;
    CHECK(h.visit(p, b, build::kEditBlock) == 0 && p.seen() == std::vector<uintptr_t>{A} && p.place_calls == 0);

    // someone listens, but for another player: the event stays, nothing is filed
    p.interest = 1;
    p.ids = {8};
    p.window_is({OTHER, A});
    CHECK(h.visit(p, b, build::kEditBlock) == 0 && (p.seen() == std::vector<uintptr_t>{OTHER, A}) && b.counters().filed == 0 && h.size() == 0);
    // a window without a placement is not touched
    p.ids = {7};
    p.window_is({OTHER});
    CHECK(h.visit(p, b, build::kEditBlock) == 0 && p.seen() == std::vector<uintptr_t>{OTHER} && b.counters().filed == 0);
}

static void test_hold_before_the_program() {
    Broker b;
    build::Holds h;
    Ports p;
    b.attach(9);
    p.rows[7] = row_of(7, 3);
    p.window_is({OTHER, A, OTHER2});
    // the placement leaves the array (the program sees no attempt this step: no payment, no undo entry, no world
    // change), the other events stay in their order
    CHECK(h.visit(p, b, build::kEditBlock) == 1);
    CHECK((p.seen() == std::vector<uintptr_t>{OTHER, OTHER2}) && h.size() == 1 && h.stats.filed.load() == 1);
    auto reqs = drain_requests(b, 10);
    CHECK(reqs.size() == 1);
    if (reqs.size() != 1) return;
    const KilnDecisionRequestV1& r = reqs[0];
    CHECK(r.kind == KILN_DECISION_BUILD_PIECE && r.payload_bytes == sizeof(KilnBuildRequestV1) && r.payload_bytes == 328);
    CHECK(r.subject.entity == 7 && r.subject.life_serial == 3 && r.actor.entity == 7 && r.world_epoch == 1);
    CHECK(r.capture_step == 10 && r.deadline_step == 12 && (r.flags & KILN_DECISION_FLAG_HAS_POSITION));
    const KilnBuildRequestV1& q = r.payload.build;
    CHECK(q.edit_kind == build::kEditBlock && q.item_id == 501 && q.material_item_id == 77 && q.placement_flag == 0);
    CHECK(q.position[0] == 10.5 && q.position[1] == 20.25 && q.position[2] == -3.0);
    CHECK(q.rotation[0] == 0.0f && q.rotation[3] == 1.0f && q.payload_bytes == 0 && q.target_entity == 0 && q.lookup_key == 0);
    auto held = h.queue_of(build::kEditBlock, 7);
    CHECK(held.size() == 1 && held[0].event == A && held[0].request_id == r.request_id && held[0].facts.same(p.f));
}

static void test_cancel_drops() {
    Broker b;
    build::Holds h;
    Ports p;
    b.attach(9);
    b.set_finisher(KILN_DECISION_BUILD_PIECE, finish_with, &p);
    p.rows[7] = row_of(7, 3);
    p.window_is({A});
    CHECK(h.visit(p, b, build::kEditBlock) == 1 && p.count == 0);
    auto reqs = drain_requests(b, 10);
    CHECK(reqs.size() == 1 && answer(b, reqs[0], false, 11) == KILN_DECISION_PREVENTED);
    auto outs = drain_outcomes(b, 11);
    CHECK(outs.size() == 1 && outs[reqs[0].request_id].status == KILN_DECISION_PREVENTED &&
          std::strstr(outs[reqs[0].request_id].reason, "canceled") != nullptr);
    // the loop's next visits never see the attempt
    CHECK(step_to(p, b, h, 11, {}) == 0 && p.count == 0 && h.size() == 0 && h.stats.prevented.load() == 1);
    CHECK(step_to(p, b, h, 12, {OTHER}) == 0 && p.seen() == std::vector<uintptr_t>{OTHER});
    // the same answer again: the same status, nothing else
    CHECK(answer(b, reqs[0], true, 12) == KILN_DECISION_PREVENTED && h.stats.handed.load() == 0);
}

static void test_allow_hands_back_once_in_order() {
    Broker b;
    build::Holds h;
    Ports p;
    b.attach(9);
    b.set_finisher(KILN_DECISION_BUILD_PIECE, finish_with, &p);
    p.rows[7] = row_of(7, 3);
    // A at step 10; B at step 11 queued behind A with its own request
    CHECK(step_to(p, b, h, 10, {A}) == 1);
    auto ra = drain_requests(b, 10);
    CHECK(step_to(p, b, h, 11, {OTHER, B}) == 1 && p.seen() == std::vector<uintptr_t>{OTHER});
    auto rb = drain_requests(b, 11);
    CHECK(ra.size() == 1 && rb.size() == 1 && h.size() == 2);
    if (ra.size() != 1 || rb.size() != 1) return;
    // B answered first: it waits for A
    CHECK(answer(b, rb[0], true, 12) == KILN_DECISION_ALLOWED);
    CHECK(step_to(p, b, h, 12, {}) == 0 && p.count == 0 && h.size() == 2);
    // A allowed: both come back in capture order, before this window's own events; C (this window) is held anew
    CHECK(answer(b, ra[0], true, 12) == KILN_DECISION_ALLOWED);
    CHECK(step_to(p, b, h, 12, {OTHER2, C}) == 1);
    CHECK((p.seen() == std::vector<uintptr_t>{A, B, OTHER2}) && h.stats.handed.load() == 2 && h.size() == 1);
    auto rc = drain_requests(b, 12);
    CHECK(rc.size() == 1 && h.queue_of(build::kEditBlock, 7).size() == 1 && h.queue_of(build::kEditBlock, 7)[0].event == C);
    // exactly once: the next visits do not see A or B again
    CHECK(step_to(p, b, h, 13, {}) == 0 && p.count == 0 && h.stats.handed.load() == 2);
    auto outs = drain_outcomes(b, 13);
    CHECK(outs[ra[0].request_id].status == KILN_DECISION_ALLOWED && std::strstr(outs[ra[0].request_id].reason, "released") != nullptr);
}

static void test_two_in_one_window() {
    Broker b;
    build::Holds h;
    Ports p;
    b.attach(9);
    p.rows[7] = row_of(7, 3);
    // the window's first placement is held; the second goes behind it with its own request (order kept)
    p.window_is({A, B});
    CHECK(h.visit(p, b, build::kEditBlock) == 2 && p.count == 0 && b.counters().filed == 2);
    auto q = h.queue_of(build::kEditBlock, 7);
    CHECK(q.size() == 2 && q[0].event == A && q[1].event == B && q[0].request_id < q[1].request_id);
}

static void test_releases_hand_back() {
    // a timeout
    {
        Broker b;
        build::Holds h;
        Ports p;
        b.attach(9);
        p.rows[7] = row_of(7, 3);
        CHECK(step_to(p, b, h, 10, {A}) == 1);
        auto r = drain_requests(b, 10);
        CHECK(step_to(p, b, h, 11, {}) == 0 && p.count == 0);
        CHECK(step_to(p, b, h, 12, {}) == 0 && p.count == 0);  // the deadline (capture + 2): still held
        CHECK(step_to(p, b, h, 13, {}) == 0 && p.seen() == std::vector<uintptr_t>{A});
        auto outs = drain_outcomes(b, 13);
        CHECK(r.size() == 1 && outs[r[0].request_id].status == KILN_DECISION_TIMEOUT_RELEASED && h.size() == 0);
    }
    // the consumer detached: released, handed back
    {
        Broker b;
        build::Holds h;
        Ports p;
        b.attach(9);
        p.rows[7] = row_of(7, 3);
        CHECK(step_to(p, b, h, 10, {A}) == 1);
        CHECK(b.detach(9, 11) == KILN_OK);
        CHECK(step_to(p, b, h, 11, {}) == 0 && p.seen() == std::vector<uintptr_t>{A} && h.size() == 0);
    }
    // nobody listens for the player any more: housekeeping releases the pending hold
    {
        Broker b;
        build::Holds h;
        Ports p;
        b.attach(9);
        p.rows[7] = row_of(7, 3);
        CHECK(step_to(p, b, h, 10, {A}) == 1);
        auto r = drain_requests(b, 10);
        p.interest = 0;
        CHECK(step_to(p, b, h, 11, {}) == 0 && p.seen() == std::vector<uintptr_t>{A} && h.size() == 0);
        auto outs = drain_outcomes(b, 11);
        CHECK(r.size() == 1 && outs[r[0].request_id].status == KILN_DECISION_CAPABILITY_RELEASED);
    }
}

static void test_world_and_life() {
    // the world ended: nothing comes back in the next one
    {
        Broker b;
        build::Holds h;
        Ports p;
        b.attach(9);
        b.set_finisher(KILN_DECISION_BUILD_PIECE, finish_with, &p);
        p.rows[7] = row_of(7, 3);
        CHECK(step_to(p, b, h, 10, {A}) == 1);
        auto r = drain_requests(b, 10);
        CHECK(answer(b, r[0], true, 11) == KILN_DECISION_ALLOWED);
        p.ep = 2;
        CHECK(step_to(p, b, h, 1, {}) == 0 && p.count == 0 && h.size() == 0 && h.stats.ended.load() == 1);
    }
    // the player left before the answer: the answer finds another life
    {
        Broker b;
        build::Holds h;
        Ports p;
        b.attach(9);
        b.set_finisher(KILN_DECISION_BUILD_PIECE, finish_with, &p);
        p.rows[7] = row_of(7, 3);
        CHECK(step_to(p, b, h, 10, {A}) == 1);
        auto r = drain_requests(b, 10);
        p.rows[7] = row_of(7, 4);  // reconnected: the same id, another life
        CHECK(answer(b, r[0], true, 11) == KILN_DECISION_STALE_ENTITY);
        CHECK(step_to(p, b, h, 11, {}) == 0 && p.count == 0 && h.size() == 0);
    }
    // the player left after the allow: dropped, not handed to the new life
    {
        Broker b;
        build::Holds h;
        Ports p;
        b.attach(9);
        b.set_finisher(KILN_DECISION_BUILD_PIECE, finish_with, &p);
        p.rows[7] = row_of(7, 3);
        CHECK(step_to(p, b, h, 10, {A}) == 1);
        auto r = drain_requests(b, 10);
        CHECK(answer(b, r[0], true, 11) == KILN_DECISION_ALLOWED);
        p.rows[7] = row_of(7, 4);
        CHECK(step_to(p, b, h, 11, {}) == 0 && p.count == 0 && h.size() == 0 && h.stats.stale.load() == 1);
    }
    // the player left while pending and nobody answers: housekeeping ends it (StaleEntity), not a release
    {
        Broker b;
        build::Holds h;
        Ports p;
        b.attach(9);
        p.rows[7] = row_of(7, 3);
        CHECK(step_to(p, b, h, 10, {A}) == 1);
        auto r = drain_requests(b, 10);
        p.rows.erase(7);
        CHECK(step_to(p, b, h, 11, {}) == 0 && h.size() == 0);
        auto outs = drain_outcomes(b, 11);
        CHECK(outs[r[0].request_id].status == KILN_DECISION_STALE_ENTITY);
    }
}

static void test_changed_facts_drop() {
    struct Case {
        const char* what;
        void (*change)(Facts&);
    };
    const Case cases[] = {
        {"piece", [](Facts& f) { f.item = 502; }},
        {"material", [](Facts& f) { f.material = 78; }},
        {"position", [](Facts& f) { f.transform[0] ^= 1; }},
        {"rotation", [](Facts& f) { f.transform[0x18] ^= 1; }},
        {"tail", [](Facts& f) { f.transform[0x37] ^= 1; }},
    };
    for (const Case& c : cases) {
        Broker b;
        build::Holds h;
        Ports p;
        b.attach(9);
        b.set_finisher(KILN_DECISION_BUILD_PIECE, finish_with, &p);
        p.rows[7] = row_of(7, 3);
        CHECK(step_to(p, b, h, 10, {A}) == 1);
        auto r = drain_requests(b, 10);
        CHECK(answer(b, r[0], true, 11) == KILN_DECISION_ALLOWED);
        c.change(p.f);
        const bool ok = step_to(p, b, h, 11, {}) == 0 && p.count == 0 && h.size() == 0 && h.stats.changed.load() == 1;
        if (!ok) std::printf("  (changed %s)\n", c.what);
        CHECK(ok);
    }
    // unchanged facts (an unmoved cursor): handed back
    Broker b;
    build::Holds h;
    Ports p;
    b.attach(9);
    p.rows[7] = row_of(7, 3);
    CHECK(step_to(p, b, h, 10, {A}) == 1);
    auto r = drain_requests(b, 10);
    CHECK(answer(b, r[0], true, 11) == KILN_DECISION_ALLOWED);
    p.f = facts_of(build::kEditBlock, 501, 77, 10.5, 20.25, -3.0);
    CHECK(step_to(p, b, h, 11, {}) == 0 && p.seen() == std::vector<uintptr_t>{A});
}

static void test_players_and_programs_apart() {
    Broker b;
    build::Holds h;
    Ports p7, p8;
    b.attach(9);
    p7.rows[7] = row_of(7, 3);
    p8 = p7;
    p8.e = 8;
    p8.rows[8] = row_of(8, 5);
    CHECK(step_to(p7, b, h, 10, {A}) == 1);
    auto r7 = drain_requests(b, 10);
    // player 8's attempt does not wait for player 7's
    CHECK(step_to(p8, b, h, 10, {B}) == 1);
    auto r8 = drain_requests(b, 10);
    CHECK(answer(b, r8[0], true, 11) == KILN_DECISION_ALLOWED);
    CHECK(step_to(p8, b, h, 11, {}) == 0 && p8.seen() == std::vector<uintptr_t>{B});
    CHECK(step_to(p7, b, h, 11, {}) == 0 && p7.count == 0 && h.size() == 1);
    // the prop loop of player 7 has its own queue: not behind the block attempt
    Ports pp = p7;
    pp.f = facts_of(build::kEditProp, 900, 0, 1, 2, 3);
    CHECK(step_to(pp, b, h, 11, {C}, build::kEditProp) == 1);
    auto rp = drain_requests(b, 11);
    CHECK(rp.size() == 1 && rp[0].payload.build.edit_kind == build::kEditProp && rp[0].payload.build.item_id == 900);
    CHECK(answer(b, rp[0], true, 12) == KILN_DECISION_ALLOWED);
    CHECK(step_to(pp, b, h, 12, {}, build::kEditProp) == 0 && pp.seen() == std::vector<uintptr_t>{C});
    CHECK(h.queue_of(build::kEditBlock, 7).size() == 1 && h.queue_of(build::kEditProp, 7).empty());
}

static void test_fail_open() {
    // no consumer: the attempt runs now
    {
        Broker b;
        build::Holds h;
        Ports p;
        p.rows[7] = row_of(7, 3);
        p.window_is({A});
        CHECK(h.visit(p, b, build::kEditBlock) == 0 && p.seen() == std::vector<uintptr_t>{A} && h.size() == 0);
    }
    // outcomes nobody reads (not holding), no metadata row: the attempt runs now
    {
        Broker b;
        build::Holds h;
        Ports p;
        b.attach(9);
        p.rows[7] = row_of(7, 3);
        p.hold_ok = false;
        p.window_is({A});
        CHECK(h.visit(p, b, build::kEditBlock) == 0 && p.seen() == std::vector<uintptr_t>{A});
        p.hold_ok = true;
        p.rows.clear();
        CHECK(h.visit(p, b, build::kEditBlock) == 0 && p.seen() == std::vector<uintptr_t>{A} && h.stats.misses.load() == 1 &&
              b.counters().metadata_misses == 1);
    }
    // the decision queue full: the first attempt runs now; one behind a held attempt waits its turn, unasked
    {
        Broker b;
        build::Holds h;
        Ports p;
        b.attach(9);
        p.rows[7] = row_of(7, 3);
        p.window_is({A});
        CHECK(h.visit(p, b, build::kEditBlock) == 1);
        KilnDecisionRequestV1 filler{};
        filler.size = sizeof filler;
        filler.version = 1;
        filler.kind = KILN_DECISION_DEATH;
        filler.payload_bytes = sizeof(KilnDeathRequestV1);
        filler.subject.entity = 4000;
        for (uint32_t i = 1; i < KILN_DECISIONS_MAX_ACTIVE; ++i) b.file(filler, 1, 10, nullptr);
        CHECK(b.active_count() == KILN_DECISIONS_MAX_ACTIVE);
        p.window_is({B});
        CHECK(h.visit(p, b, build::kEditBlock) == 1 && p.count == 0 && h.stats.dropped.load() == 1 && h.stats.queued.load() == 1);
        auto q = h.queue_of(build::kEditBlock, 7);
        CHECK(q.size() == 2 && q[1].event == B && q[1].request_id == 0);
        Ports o = p;
        o.e = 8;
        o.rows[8] = row_of(8, 1);
        o.window_is({C});
        CHECK(h.visit(o, b, build::kEditBlock) == 0 && o.seen() == std::vector<uintptr_t>{C});  // nobody ahead of it
        // A released by the detach: A, then the unasked B
        CHECK(b.detach(9, 11) == KILN_OK);
        CHECK(step_to(p, b, h, 11, {}) == 0 && (p.seen() == std::vector<uintptr_t>{A, B}) && h.size() == 0);
    }
    // a full queue of attempts: the next one passes, counted
    {
        Broker b;
        build::Holds h;
        Ports p;
        b.attach(9);
        p.rows[7] = row_of(7, 3);
        for (size_t i = 0; i < build::kQueueLimit; ++i) {
            p.window_is({A});
            h.visit(p, b, build::kEditBlock);
        }
        CHECK(h.size() == build::kQueueLimit);
        p.window_is({B});
        CHECK(h.visit(p, b, build::kEditBlock) == 0 && p.seen() == std::vector<uintptr_t>{B} && h.stats.overflow.load() == 1);
    }
}

static void test_array_room_and_expiry() {
    Broker b;
    build::Holds h;
    Ports p;
    b.attach(9);
    b.set_finisher(KILN_DECISION_BUILD_PIECE, finish_with, &p);
    p.rows[7] = row_of(7, 3);
    p.cap = 2;
    CHECK(step_to(p, b, h, 10, {A}) == 1);
    auto r = drain_requests(b, 10);
    CHECK(answer(b, r[0], true, 11) == KILN_DECISION_ALLOWED);
    // a full window: the hand-back waits; the window's own placement goes behind it
    CHECK(step_to(p, b, h, 11, {OTHER, B}) == 1 && p.seen() == std::vector<uintptr_t>{OTHER} && h.stats.full.load() == 1);
    // room again: A comes back (B is pending)
    CHECK(step_to(p, b, h, 12, {}) == 0 && p.seen() == std::vector<uintptr_t>{A} && h.size() == 1);

    // a released attempt the loop does not come back to (the piece was put away) is dropped after two windows
    Broker b2;
    build::Holds h2;
    Ports q;
    b2.attach(9);
    q.rows[7] = row_of(7, 3);
    CHECK(step_to(q, b2, h2, 10, {A}) == 1);
    auto r2 = drain_requests(b2, 10);
    CHECK(answer(b2, r2[0], true, 11) == KILN_DECISION_ALLOWED);
    World w{&q, {}};
    b2.window_begin(1, 11), h2.housekeeping(1, 11, b2, w);
    b2.window_begin(1, 12), h2.housekeeping(1, 12, b2, w);
    CHECK(h2.size() == 1);
    b2.window_begin(1, 13), h2.housekeeping(1, 13, b2, w);
    CHECK(h2.size() == 0 && h2.stats.expired.load() == 1);
    CHECK(step_to(q, b2, h2, 14, {}) == 0 && q.count == 0);
}

static void test_busy_locks() {
    Broker b;
    build::Holds h;
    Ports p;
    b.attach(9);
    p.rows[7] = row_of(7, 3);
    // the producer's own lock busy: the visit changes nothing (the attempt runs now)
    {
        std::promise<void> ready, release;
        std::thread t([&] {
            auto lock = h.lock_for_tests();
            ready.set_value();
            release.get_future().wait();
        });
        ready.get_future().wait();
        p.window_is({A});
        CHECK(h.visit(p, b, build::kEditBlock) == 0 && p.seen() == std::vector<uintptr_t>{A} && h.stats.lock_bypasses.load() == 1);
        release.set_value();
        t.join();
    }
    // the broker's lock busy while an attempt is pending: nothing is lost, the new one goes behind it unasked
    CHECK(h.visit(p, b, build::kEditBlock) == 1 && p.count == 0);
    {
        std::promise<void> ready, release;
        std::thread t([&] {
            auto lock = b.lock_for_tests();
            ready.set_value();
            release.get_future().wait();
        });
        ready.get_future().wait();
        p.window_is({B});
        CHECK(h.visit(p, b, build::kEditBlock) == 1 && p.count == 0 && h.size() == 2 && h.stats.queued.load() == 1);
        release.set_value();
        t.join();
    }
    // the broker's lock busy with nothing ahead: the attempt runs now, nothing is filed
    Broker b2;
    build::Holds h2;
    b2.attach(9);
    {
        std::promise<void> ready, release;
        std::thread t([&] {
            auto lock = b2.lock_for_tests();
            ready.set_value();
            release.get_future().wait();
        });
        ready.get_future().wait();
        p.window_is({C});
        CHECK(h2.visit(p, b2, build::kEditBlock) == 0 && p.seen() == std::vector<uintptr_t>{C} && h2.size() == 0);
        release.set_value();
        t.join();
    }
    CHECK(b2.counters().filed == 0);
}

int main() {
    test_fast_exits();
    test_hold_before_the_program();
    test_cancel_drops();
    test_allow_hands_back_once_in_order();
    test_two_in_one_window();
    test_releases_hand_back();
    test_world_and_life();
    test_changed_facts_drop();
    test_players_and_programs_apart();
    test_fail_open();
    test_array_room_and_expiry();
    test_busy_locks();
    std::printf("build_test: %d PASS, %d FAIL\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}

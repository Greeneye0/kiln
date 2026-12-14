// SPDX-License-Identifier: MIT
// kiln.gameplay.grapple's core (grapple_core.h) on the host: the predicate input per decision, the fold, the registry
// (order, the last explicit answer, faults, a revoked owner, removal from inside a decider) and readers on many
// threads while the list changes (run under TSan by grapple_test.sh). No game.
#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <thread>
#include <vector>

#include "grapple_core.h"

namespace {
int g_fail = 0, g_pass = 0;
void check(bool ok, const char* what) {
    if (ok) {
        ++g_pass;
    } else {
        ++g_fail;
        std::printf("FAIL %s\n", what);
    }
}

using namespace kg::grapple;

// The predicate's table as grapple_sigdb_test.py evaluates it from both pinned exes: type 1 true, type 0 false,
// PullTarget asks one skill for a flying enemy and another otherwise, types 6..255 false.
bool predicate(uint8_t type, bool flying_enemy, bool skill_flying, bool skill_other) {
    switch (type) {
        case 1: return true;
        case 2: return flying_enemy ? skill_flying : skill_other;
        case 4: case 5: return true;
        default: return false;  // 3 (PullSelf) is never handed to the link's decision
    }
}

struct Calls {
    std::vector<int> order;
};

struct User {
    int id;
    uint32_t answer;
    Calls* calls;
};

uint32_t KILN_CALL decide_fn(const KilnGrappleCandidate*, void* user) {
    auto* u = static_cast<User*>(user);
    if (u->calls) u->calls->order.push_back(u->id);
    return u->answer;
}

bool call_plain(const Decider& d, const KilnGrappleCandidate& c, uint32_t* out) {
    *out = d.fn(&c, d.user);
    return true;
}

KilnGrappleCandidate candidate() {
    KilnGrappleCandidate c{};
    c.size = sizeof c;
    c.player = 1;
    c.target = 500;
    c.anchor = 501;
    return c;
}

void inputs() {
    check(input_for(kPullTarget, KILN_GRAPPLE_ORIGINAL) == kPullTarget, "Original keeps PullTarget's type");
    check(input_for(kPullTarget, KILN_GRAPPLE_ACCEPT) == 1, "Accept hands the predicate type 1");
    check(input_for(kPullTarget, KILN_GRAPPLE_REJECT) == 0, "Reject hands the predicate type 0");
    check(input_for(kPullTarget, 77) == kPullTarget, "an unknown answer keeps the type");
    bool others = true;
    for (int t = 0; t < 256; ++t)
        if (t != kPullTarget)
            for (uint32_t d : {KILN_GRAPPLE_ORIGINAL, KILN_GRAPPLE_ACCEPT, KILN_GRAPPLE_REJECT})
                others = others && input_for(static_cast<uint8_t>(t), d) == t;
    check(others, "every other anchor kind keeps its type whatever the decision");
    // the predicate after the link answers exactly result_of(original, decision), for every fact and skill
    bool table = true;
    for (int f = 0; f < 2; ++f)
        for (int s1 = 0; s1 < 2; ++s1)
            for (int s2 = 0; s2 < 2; ++s2)
                for (uint32_t d : {KILN_GRAPPLE_ORIGINAL, KILN_GRAPPLE_ACCEPT, KILN_GRAPPLE_REJECT, 9u}) {
                    const bool original = predicate(kPullTarget, f, s1, s2);
                    table = table && predicate(input_for(kPullTarget, d), f, s1, s2) == result_of(original, d);
                }
    check(table, "the predicate after the link answers the decision, or its own answer for Original");
}

void folds() {
    check(fold(KILN_GRAPPLE_ORIGINAL, KILN_GRAPPLE_ORIGINAL) == KILN_GRAPPLE_ORIGINAL, "nobody spoke: Original");
    check(fold(KILN_GRAPPLE_ACCEPT, KILN_GRAPPLE_REJECT) == KILN_GRAPPLE_REJECT, "the last explicit answer wins");
    check(fold(KILN_GRAPPLE_REJECT, KILN_GRAPPLE_ORIGINAL) == KILN_GRAPPLE_REJECT, "Original after Reject keeps Reject");
    check(fold(KILN_GRAPPLE_ACCEPT, 9) == KILN_GRAPPLE_ACCEPT, "an unknown answer counts as Original");
}

void registry() {
    Registry r;
    check(!r.any(), "an empty registry asks nobody");
    check(r.add(0, &decide_fn, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT, "owner 0 is refused");
    check(r.add(1, nullptr, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT, "a null decider is refused");
    Calls calls;
    User a{1, KILN_GRAPPLE_ACCEPT, &calls}, b{2, KILN_GRAPPLE_ORIGINAL, &calls}, c{3, KILN_GRAPPLE_REJECT, &calls};
    KilnHandle ha = 0, hb = 0, hc = 0;
    check(r.add(10, &decide_fn, &a, &ha) == KILN_OK && ha, "a decider is set");
    check(r.add(11, &decide_fn, &b, &hb) == KILN_OK && hb && hb != ha, "a second decider gets its own handle");
    check(r.add(10, &decide_fn, &c, &hc) == KILN_OK, "an owner may set more than one");
    check(r.any() && r.size() == 3, "three deciders");
    const auto cand = candidate();
    check(r.decide(cand, call_plain) == KILN_GRAPPLE_REJECT, "the last explicit answer wins (Accept, Original, Reject)");
    check((calls.order == std::vector<int>{1, 2, 3}), "deciders are asked in the order they were set");
    check(r.remove(hc) == KILN_OK && r.remove(hc) == KILN_ERR_NOT_FOUND, "clear removes once");
    calls.order.clear();
    check(r.decide(cand, call_plain) == KILN_GRAPPLE_ACCEPT && (calls.order == std::vector<int>{1, 2}),
          "a cleared decider is not asked again");
    check(r.remove_owner(10) == 1 && r.size() == 1, "a revoked owner's deciders go, the others stay");
    calls.order.clear();
    check(r.decide(cand, call_plain) == KILN_GRAPPLE_ORIGINAL && (calls.order == std::vector<int>{2}), "Original alone keeps the game's answer");
    for (int i = 0; i < 12; ++i) (void)r.add(1, &decide_fn, &a, nullptr);
    check(r.size() == 13, "no fixed subscriber count");
}

void drain_only_this_handle() {
    Registry r;
    User a{1, KILN_GRAPPLE_ACCEPT, nullptr}, b{2, KILN_GRAPPLE_REJECT, nullptr};
    KilnHandle first = 0, later = 0;
    (void)r.add(1, &decide_fn, &a, &first);
    (void)r.add(2, &decide_fn, &b, &later);
    std::atomic<bool> inside{false}, release{false};
    uint32_t decision = 0;
    std::thread worker([&] {
        decision = r.decide(candidate(), [&](const Decider& d, const KilnGrappleCandidate& c, uint32_t* out) {
            inside = true;
            while (!release.load()) std::this_thread::yield();
            return call_plain(d, c, out);
        });
    });
    while (!inside.load()) std::this_thread::yield();
    check(r.remove(later, std::chrono::microseconds(0)) == KILN_OK, "unrelated blocked call cannot make clear busy");
    check(r.remove(first, std::chrono::microseconds(0)) == KILN_GAMEPLAY_GRAPPLE_ERR_BUSY, "a call in this handle is busy");
    release = true;
    worker.join();
    check(decision == KILN_GRAPPLE_ACCEPT && !r.any(), "the admitted answer completes but the later handle stays closed");
}

void teardown() {
    for (bool retire : {false, true}) {
        Registry r;
        Calls calls;
        User a{1, KILN_GRAPPLE_ORIGINAL, &calls}, b{2, KILN_GRAPPLE_ACCEPT, &calls};
        KilnHandle later = 0;
        (void)r.add(11, &decide_fn, &a, nullptr);
        (void)r.add(12, &decide_fn, &b, &later);
        auto close = [&](const Decider& d, const KilnGrappleCandidate& c, uint32_t* out) {
            if (d.owner == 11) {
                if (retire) (void)r.remove_owner(12);
                else (void)r.remove(later);
            }
            return call_plain(d, c, out);
        };
        check(r.decide(candidate(), close) == KILN_GRAPPLE_ORIGINAL && calls.order == std::vector<int>{1},
              retire ? "retire closes pending calls in an older list" : "clear closes pending calls in an older list");
        if (retire) check(r.add(12, &decide_fn, &b, nullptr) == KILN_ERR_REVOKED, "revoked owners cannot register again");
    }
}

void unknowns() {
    Registry r;
    Calls calls;
    User a{1, KILN_GRAPPLE_ACCEPT, &calls};
    (void)r.add(1, &decide_fn, &a, nullptr);
    for (auto field : {&KilnGrappleCandidate::player, &KilnGrappleCandidate::target, &KilnGrappleCandidate::anchor}) {
        auto c = candidate();
        c.*field = 0;
        check(r.decide(c, call_plain) == KILN_GRAPPLE_ORIGINAL && calls.order.empty(), "unknown identity skips native deciders");
    }
    auto c = candidate();
    c.player = 1024;  // first non-player entity (EntityId.IsPlayer)
    check(r.decide(c, call_plain) == KILN_GRAPPLE_ORIGINAL && calls.order.empty(), "a non-player cannot authorize a pull");
    c = candidate();
    c.flying_enemy = 2;
    check(r.decide(c, call_plain) == KILN_GRAPPLE_ORIGINAL && calls.order.empty(), "an invalid flying flag keeps the game answer");
}

void faults() {
    Registry r;
    Calls calls;
    User a{1, KILN_GRAPPLE_ACCEPT, &calls}, bad{2, KILN_GRAPPLE_REJECT, &calls}, c{3, KILN_GRAPPLE_ORIGINAL, &calls};
    KilnHandle hbad = 0;
    (void)r.add(1, &decide_fn, &a, nullptr);
    (void)r.add(2, &decide_fn, &bad, &hbad);
    (void)r.add(3, &decide_fn, &c, nullptr);
    uint32_t nfaults = 0;
    auto faulting = [&](const Decider& d, const KilnGrappleCandidate& cand, uint32_t* out) {
        if (d.handle == hbad) return false;  // the guard caught a fault: no answer
        *out = d.fn(&cand, d.user);
        return true;
    };
    check(r.decide(candidate(), faulting, &nfaults) == KILN_GRAPPLE_ORIGINAL && nfaults == 1,
          "a fault keeps the game answer for the whole candidate");
    c.answer = KILN_GRAPPLE_ABORT;
    check(r.decide(candidate(), call_plain) == KILN_GRAPPLE_ORIGINAL, "a composite fault cancels earlier answers");
    check(r.size() == 2 && r.remove(hbad) == KILN_ERR_NOT_FOUND, "the faulting decider is removed");
}

struct SelfRemove {
    Registry* r;
    KilnHandle self;
    KilnResult rc;
    int calls;
};

uint32_t KILN_CALL remove_self(const KilnGrappleCandidate*, void* user) {
    auto* s = static_cast<SelfRemove*>(user);
    ++s->calls;
    s->rc = s->r->remove(s->self);  // from inside the list: must not wait for itself
    return KILN_GRAPPLE_REJECT;
}

void reentrant() {
    Registry r;
    SelfRemove s{&r, 0, -1, 0};
    (void)r.add(1, &remove_self, &s, &s.self);
    std::weak_ptr<Admission> removed;
    const auto t0 = std::chrono::steady_clock::now();
    const uint32_t d = r.decide(candidate(), [&](const Decider& decider, const KilnGrappleCandidate& c, uint32_t* out) {
        removed = decider.gate;
        return call_plain(decider, c, out);
    });
    check(removed.expired(), "a self-cleared handle is reclaimed when the last reader exits without another write");
    const auto took = std::chrono::steady_clock::now() - t0;
    check(d == KILN_GRAPPLE_REJECT && s.rc == KILN_OK, "a decider that clears itself still answers, and the clear succeeds");
    check(took < std::chrono::milliseconds(50), "clearing from inside a decider does not wait for itself");
    (void)r.decide(candidate(), call_plain);
    check(s.calls == 1 && r.size() == 0, "after its clear it is not asked again");
}

std::atomic<uint32_t> g_seen{0};
uint32_t KILN_CALL counting(const KilnGrappleCandidate* c, void*) {
    g_seen.fetch_add(1, std::memory_order_relaxed);
    return c->player & 1 ? KILN_GRAPPLE_ACCEPT : KILN_GRAPPLE_ORIGINAL;
}

void threads() {
    Registry r;
    (void)r.add(1, &counting, nullptr, nullptr);
    std::atomic<bool> stop{false};
    std::atomic<uint32_t> wrong{0};
    std::vector<std::thread> workers;
    for (int w = 0; w < 6; ++w)
        workers.emplace_back([&, w] {
            KilnGrappleCandidate c = candidate();
            c.player = static_cast<KilnEntity>(w + 1);
            while (!stop.load(std::memory_order_relaxed)) {
                const uint32_t d = r.decide(c, call_plain);
                if (d != KILN_GRAPPLE_ORIGINAL && d != KILN_GRAPPLE_ACCEPT) wrong.fetch_add(1);
            }
        });
    for (int i = 0; i < 400; ++i) {
        KilnHandle h = 0;
        (void)r.add(2, &counting, nullptr, &h);
        (void)r.remove(h);
        if (i % 50 == 0) (void)r.remove_owner(3);
    }
    stop = true;
    for (auto& t : workers) t.join();
    check(wrong.load() == 0 && g_seen.load() > 0, "workers deciding while deciders come and go see whole lists");
    check(r.size() == 1 && r.inside() == 0, "the list settles with nobody inside");
}

}  // namespace

int main() {
    inputs();
    folds();
    registry();
    teardown();
    drain_only_this_handle();
    unknowns();
    faults();
    reentrant();
    threads();
    std::printf("%d passed, %d failed\n", g_pass, g_fail);
    return g_fail || !g_pass ? 1 : 0;
}

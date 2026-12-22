// SPDX-License-Identifier: MIT
// Synthetic action and owner numbers. The transport reuses the existing v1 dispatch engine.
// A committed view must outlive every admitted callback even when the last alias disappears.
#include "services/community_site.h"
#include "services/hooks_timing.h"
#include "latch_wait.h"

#include <array>
#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <latch>
#include <thread>
#include <vector>

using kiln::gate::CommunitySite;
namespace {
std::atomic<int> checks{};
void expect(bool good, const char* where) {
    if (!good) { std::fprintf(stderr, "Community observation check failed: %s\n", where); std::abort(); }
    ++checks;
}

struct Reader {
    std::latch captured{1}, resume{1};
    static void pause(void* context) {
        auto& reader = *static_cast<Reader*>(context);
        reader.captured.count_down();
        wait_seen(reader.resume);
    }
};

struct Mock {
    std::atomic<unsigned> originals{}, faults{}, also_disabled{};
    bool unwind = false;
    static void action(void* ctx, uint32_t value) {
        auto& m = *static_cast<Mock*>(ctx);
        ++m.originals;
        if (m.unwind) throw value;
    }
    static void fault(void* ctx, KilnOwner owner, unsigned others) {
        auto& m = *static_cast<Mock*>(ctx);
        expect(owner == 44, "actual subscriber attribution");
        m.also_disabled += others;
        ++m.faults;
    }
    struct Accounts {
        kiln::hooks::timing::Counter bad, peer;
        unsigned lookups = 0;
        static kiln::hooks::timing::Counter* find(void* ctx, std::string_view owner, std::string_view label) noexcept {
            auto& totals = *static_cast<Mock*>(ctx)->accounts;
            ++totals.lookups;
            expect(label == "fixture.observation", "the timer belongs to the physical observation");
            if (owner == "owner:44") return &totals.bad;
            if (owner == "owner:45") return &totals.peer;
            std::abort();
        }
    };
    Accounts* accounts;
    CommunitySite site;
    explicit Mock(Accounts* a = nullptr) : accounts(a), site(this, action, fault, a ? Accounts::find : nullptr) {}
};

void unobserved(bool pinned, bool timed) {
    Mock::Accounts accounts;
    Mock m(timed ? &accounts : nullptr);
    const auto publication = m.site.publish();
    m.unwind = true;
    try {
        m.site.dispatch(0xffffffff, pinned);
        expect(false, "an unobserved action must still propagate its failure");
    } catch (uint32_t item) {
        expect(item == 0xffffffff && m.originals == 1, "forward the full value exactly once even on unwind");
    }
    m.unwind = false;
    expect(m.site.dispatch(71, pinned) == publication && m.originals == 2 && !m.faults,
           "fresh unobserved action after unwind keeps the captured generation");
    expect(!accounts.lookups, "no synthetic subscriber for an unobserved action");
}

struct Observer {
    std::atomic<unsigned> hits{}, closed{}, disabled{}, last{};
    bool fail = false;
    bool throws = false;
    Mock* mock = nullptr;
    KilnOwner owner = 0;
    KilnHandle ticket = 0;
    bool self_retire = false;
    static int32_t notify(void* context, uint32_t value) {
        auto& sub = *static_cast<Observer*>(context);
        expect(sub.closed == 0, "callback lifetime");
        ++sub.hits;
        sub.last = value;
        if (sub.self_retire) {
            expect(sub.mock->site.close(sub.owner, sub.ticket), "unsubscribe inside an invocation");
            sub.mock->site.publish();
            expect(sub.closed == 0, "no synchronous destruction of self");
        }
        if (sub.throws) throw value;
        return sub.fail ? 0 : 1;
    }
    static void destroy(void* context) {
        auto& sub = *static_cast<Observer*>(context);
        expect(++sub.closed == 1, "one release");
    }
    static void disable(void* context) {
        auto& sub = *static_cast<Observer*>(context);
        expect(!sub.mock->site.ready(sub.owner, sub.ticket), "fault closes before disable notification");
        ++sub.disabled;
    }
    void stage(Mock& m, KilnOwner who, int priority = 0) {
        owner = who;
        mock = &m;
        ticket = m.site.stage(owner, priority, {this, notify, destroy, disable});
        expect(ticket != 0 && !m.site.ready(owner, ticket), "ownership before readiness");
    }
    void remove() { expect(mock->site.close(owner, ticket), "close active handle"); }
};

void alias_lifetime(bool reverse) {
    Observer a, b;
    Mock m;
    expect(!m.site.stage(0, 0, {&a, Observer::notify, Observer::destroy, nullptr}), "owner zero refused");
    (reverse ? b : a).stage(m, reverse ? 2 : 1);
    (reverse ? a : b).stage(m, reverse ? 1 : 2);
    m.site.dispatch(31);
    expect(m.originals == 1 && !a.hits && !b.hits, "private setup is not visible");
    const auto generation = m.site.publish();
    expect(generation != 0 && m.site.ready(1, a.ticket) && m.site.ready(2, b.ticket), "ready without an action");
    expect(!m.site.ready(2, a.ticket) && !m.site.close(2, a.ticket), "no borrowed rights");
    m.site.dispatch(0xffffffff);
    expect(m.originals == 2 && a.hits == 1 && b.hits == 1 && a.last == 0xffffffff && b.last == a.last,
           "single original and separate copied records");
    a.remove();
    expect(!m.site.ready(1, a.ticket), "withdrawal takes effect before re-publication");
    m.site.dispatch(35);
    expect(m.originals == 3 && a.hits == 1 && b.hits == 2, "surviving alias independent");
    expect(m.site.publish() > generation && a.closed == 1, "detached generation reclaimed");
    b.remove();
    m.site.publish();
    m.site.dispatch(36);
    expect(b.closed == 1 && m.originals == 4 && b.hits == 2, "inert record still forwards once");
}

void paused_admission(bool fallback) {
    Observer a, b, replacement;
    Mock m;
    a.stage(m, 1);
    b.stage(m, 2);
    const auto original = m.site.publish();
    Reader reader;
    std::thread paused([&] { expect(m.site.dispatch(1, fallback, &reader, Reader::pause) == original,
                                    "a captured publication cannot follow a replacement"); });
    wait_seen(reader.captured);
    a.remove();
    b.remove();
    m.site.publish();
    replacement.stage(m, 1);
    expect(a.ticket != replacement.ticket, "monotonic logical tickets");
    const auto fresh = m.site.publish();
    expect(!m.site.ready(1, a.ticket) && !m.site.close(1, a.ticket), "retained ticket stale");
    expect(m.site.dispatch(2, fallback) == fresh && replacement.hits == 1, "fresh invocation independent of paused reader");
    expect(!a.closed && !b.closed, "publication pinned across retirement");
    reader.resume.count_down();
    paused.join();
    expect(!a.hits && !b.hits && replacement.hits == 1 && replacement.last == 2 && m.originals == 2,
           "no admitted reader invoked an unobserved successor");
    expect(a.closed == 1 && b.closed == 1, "drain releases detached records");
    replacement.remove();
    m.site.publish();
    expect(replacement.closed == 1, "fresh owner drain");
}

void fault_and_unwind(bool throws, bool pinned, bool timed) {
    Observer bad, sibling, peer;
    Mock::Accounts totals;
    Mock m(timed ? &totals : nullptr);
    bad.fail = !throws;
    bad.throws = throws;
    bad.stage(m, 44, 100);
    sibling.stage(m, 44);
    peer.stage(m, 45);
    m.site.publish();
    m.unwind = true;
    try { m.site.dispatch(7); expect(false, "unwind escaped"); }
    catch (uint32_t code) { expect(code == 7 && !peer.hits && !bad.hits, "no observer during unwind"); }
    m.unwind = false;
    m.site.dispatch(8, pinned);
    expect(m.faults == 1 && m.also_disabled == 1 && bad.disabled == 1 && sibling.disabled == 1,
           "one owner fault across aliases");
    expect(bad.hits == 1 && !sibling.hits && peer.hits == 1 && !peer.disabled, "unrelated observer still active");
    m.site.dispatch(9);
    expect(m.originals == 3 && bad.hits == 1 && peer.hits == 2 && m.faults == 1, "no replay");
    peer.self_retire = true;
    m.site.dispatch(10);
    expect(peer.hits == 3 && peer.closed == 1 && bad.closed == 1 && sibling.closed == 1, "retirement after reentrant removal");
    expect(totals.lookups == (timed ? 3u : 0u), "no name lookup at dispatch");
    if (timed) {
        const auto bad_time = totals.bad.read(), peer_time = totals.peer.read();
        expect(bad_time.calls == 1 && bad_time.ticks > 0, "time the fault and skip its disabled sibling");
        expect(peer_time.calls == 3 && peer_time.ticks > 0, "attribute surviving calls after retirement");
    }
}

void cross_site_ownership() {
    Observer left, right, later;
    KilnHandle retired{};
    {
        Mock a, b;
        left.stage(a, 7);
        right.stage(b, 7);
        a.site.publish();
        b.site.publish();
        expect(!b.site.ready(7, left.ticket), "an unrelated site cannot report this ticket ready");
        expect(!b.site.close(7, left.ticket), "same owner cannot close a different site with a local sequence");
        expect(b.site.ready(7, right.ticket), "the other receipt remains live");
        retired = left.ticket;
    }
    Mock replacement;
    later.stage(replacement, 7);
    replacement.site.publish();
    expect(!replacement.site.close(7, retired), "a retired host cannot bind a new one");
    expect(replacement.site.ready(7, later.ticket), "new ticket live");
}

void stress() {
    constexpr unsigned runs = 500;
    std::array<Observer, runs> users;
    Mock m;
    std::atomic<bool> quit{};
    std::vector<std::thread> threads;
    for (int i = 0; i < 4; ++i) threads.emplace_back([&, i] {
        while (!quit.load(std::memory_order_acquire)) m.site.dispatch(42, i == 0);
    });
    for (auto& user : users) {
        user.stage(m, 999);
        m.site.publish();
        m.site.dispatch(42);
        user.remove();
        m.site.publish();
    }
    quit.store(true, std::memory_order_release);
    for (auto& t : threads) t.join();
    m.site.publish();
    for (auto& user : users) expect(user.hits >= 1 && user.closed == 1, "retire every concurrent generation");
}
} // namespace

void community_actions();
int main() {
    for (bool pinned : {false, true})
        for (bool timed : {false, true}) unobserved(pinned, timed);
    for (bool flag : {false, true}) { alias_lifetime(flag); paused_admission(flag); }
    for (bool throws : {false, true})
        for (bool pinned : {false, true})
            for (bool timed : {false, true}) fault_and_unwind(throws, pinned, timed);
    cross_site_ownership();
    stress();
    community_actions();
    std::printf("community observations: %d checks passed\n", checks.load());
}

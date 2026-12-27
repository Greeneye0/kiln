// SPDX-License-Identifier: MIT
// Cost of G1b's parts on the host (-O2, no sanitizers; DESIGN 9.1, 9.2): staging and loading 16,000 saved records (a save's
// share on the tick thread), a pump with 16,000 waiting keys, and the server's view pass (every 250 ms) for 64 peers
// with 10,000 holds and with none. Prints the numbers; fails when a pass is over its budget (5x DESIGN 9.2's targets: host
// runners differ and run loaded). Run by test-gate-net.sh.
#include <time.h>

#include <algorithm>
#include <chrono>
#include <cstdio>
#include <string>
#include <vector>

#include "nlohmann/json.hpp"
#include "../src/services/gate_save.cpp"
#include "../src/services/gate_net.cpp"

namespace {
// The time that this thread has computed, not the time that went by: other work on the machine does not count.
// Work that waits or sleeps computes nothing: Cost has the time by the clock beside it.
struct clk {
    static double now() {
        timespec t{};
        clock_gettime(CLOCK_THREAD_CPUTIME_ID, &t);
        return 1e3 * static_cast<double>(t.tv_sec) + 1e-6 * static_cast<double>(t.tv_nsec);
    }
};
double ms(double a) { return clk::now() - a; }

// What runs on the tick thread again and again: the best of five, since a core that another job shares computes at half its speed.
struct Cost {
    double cpu = 1e9, clock = 1e9;  // ms
    template <typename F>
    explicit Cost(F&& run) {
        for (int i = 0; i < 5; ++i) {
            const auto began = std::chrono::steady_clock::now();
            const double computed = clk::now();
            run();
            cpu = std::min(cpu, ms(computed));
            clock = std::min(clock, std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - began).count());
        }
    }
    bool over(double limit) const { return cpu > limit || clock > limit; }
};

using namespace kiln::gate_save;
struct BenchCore final : kiln::gate_save::Core {
    std::vector<LiveRecord> live;
    std::vector<std::string> registries() override { return {"creatureState"}; }
    bool fields(const std::string& r, FieldTable& t) override {
        t.registry = r;
        t.schema = "0.1.0";
        t.fields = {{7, "attributes.stamina", 2}};
        return true;
    }
    void records(const std::string&, std::vector<LiveRecord>& out) override { out = live; }
    OwnerState owner_state(const std::string&) override { return OwnerState::Loaded; }
    Applied adopt(const std::string&, const Record&, const Key&, std::string&) override { return Applied::Adopted; }
    Applied remove(const std::string&, const Record&, const Key&, std::string&, std::string&) override { return Applied::Kept; }
};
struct BenchHost final : kiln::gate_save::Host {
    bool match_all = true;
    bool persist(const std::string&, const Key& k, std::string& text) override {
        text = "t:6a1f0000-0000-0000-0000-000000000001@" + std::to_string(k.a) + ".0,88.0,-310.2";
        return true;
    }
    Match match(const std::string&, const std::string&, Key& live, std::string&) override {
        live = Key{1, 1, 0};
        return match_all ? Match::Matched : Match::Waiting;
    }
    OwnerState owner_state(const std::string&) override { return OwnerState::Loaded; }
};
}  // namespace

int main() {
    int bad = 0;
    BenchCore core;
    BenchHost host;
    for (uint64_t i = 0; i < 16000; ++i) {
        LiveRecord r;
        r.field = 7;
        r.name = "attributes.stamina";
        r.key = Key{1, 100000 + i, 1};
        r.owner = "perf-mod";
        r.generation = 1;
        r.kind = Kind::Hold;
        r.hold = kHoldMin;
        r.lo.type = kCvFloat;
        r.lo.f = 50;
        r.base = r.lo;
        r.last = r.lo;
        core.live.push_back(r);
    }
    const Cost stage([&] {
        Engine first(core, host);
        first.stage(3011, 0);
    });
    Engine e(core, host);
    const auto staged = e.stage(3011, 0);
    const size_t bytes = staged.empty() ? 0 : staged[0].second.size();
    auto t = clk::now();
    e.load(staged, 3011, 0);
    const double load_ms = ms(t);
    host.match_all = false;
    e.load(staged, 3011, 0);
    const Cost pump([&] { e.pump(1000); });
    std::printf("bench: stage 16000 records %.2f ms (%.2f by the clock, %zu KiB), load and re-arm them %.2f ms, a pump with 16000 "
                "waiting keys %.2f ms (%.2f by the clock)\n",
                stage.cpu, stage.clock, bytes / 1024, load_ms, pump.cpu, pump.clock);
    // DESIGN 9.2 estimates 2-5 ms for a save's staging of 16,000 records (on the tick thread, twice per autosave); this
    // build measures ~2 us a record on a loaded host runner (the DOM encoder of the first version: 6 us). Budget: 50 ms
    // for 16,000 (a few hundred records, the usual world, stay under 1 ms). A load happens once per world.
    if (stage.over(50) || load_ms > 500 || pump.over(25)) {
        std::printf("FAIL bench: staging over 50 ms, a load over 500 ms or a pump over 25 ms\n");
        ++bad;
    }

    using namespace kiln::gate_net;
    Views v;
    std::vector<kiln::gate_net::Key> all;
    t = clk::now();
    for (int peer = 1; peer <= 64; ++peer) v.next(peer, {}, kPeerBytesPerSecond, false);
    const double idle_ms = ms(t);
    std::vector<Entry> entries;
    for (uint64_t i = 0; i < 10000; ++i) {
        Entry en{"creatureState", "attributes.stamina", kiln::gate_net::Key{KILN_GATE_KEY_ENTITY, 1000 + i, 1}, {}};
        Hold h;
        h.mod = "perf-mod";
        h.label = h.mod;
        h.kind = KILN_GATE_MIN;
        h.lo.type = KILN_CV_FLOAT;
        h.lo.f = 50;
        en.holds.push_back(h);
        entries.push_back(std::move(en));
        all.push_back(entries.back().key);
    }
    t = clk::now();
    v.update(entries);
    const double update_ms = ms(t);
    // each peer sees 200 of the held keys (its 64 m), the way an interest set cuts the world down
    std::vector<std::vector<kiln::gate_net::Key>> interest(65);
    for (int peer = 1; peer <= 64; ++peer)
        for (int j = 0; j < 200; ++j) interest[peer].push_back(all[(peer * 157 + j) % all.size()]);
    t = clk::now();
    size_t sent = 0;
    for (int peer = 1; peer <= 64; ++peer) sent += v.next(peer, interest[peer], kJoinSnapshotBytes, true).size();
    const double join_ms = ms(t);
    const Cost steady([&] {
        for (int peer = 1; peer <= 64; ++peer) sent += v.next(peer, interest[peer], kPeerBytesPerSecond, false).size();
    });
    std::printf("bench: view pass, 64 peers, no hold anywhere %.3f ms; 10000 holds: rebuild %.2f ms, 64 join snapshots of 200 "
                "holds %.2f ms, a pass with nothing changed %.2f ms (%.2f by the clock, %zu KiB sent)\n",
                idle_ms, update_ms, join_ms, steady.cpu, steady.clock, sent / 1024);
    // a view pass runs every 250 ms on the tick thread: with nothing changed it must cost next to nothing
    if (idle_ms > 1 || steady.over(5) || join_ms > 40) {
        std::printf("FAIL bench: a view pass over budget (idle 1 ms, unchanged 5 ms, 64 joins 40 ms)\n");
        ++bad;
    }
    return bad;
}

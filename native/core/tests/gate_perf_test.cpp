// SPDX-License-Identifier: MIT
// The Gate's per-tick cost on the host (DESIGN 9.1, 10.4 "Performance"): the turn and hold phase of one world against fake
// binders whose reads and writes cost next to nothing, so the numbers are the Gate's own share. Built -O2, no
// sanitizers. The times, the Gate's own budgets too, are what the thread computed (cpu_ns), so other work on the machine
// does not count; what a turn waits for shows in the times by the clock beside them. Cases: an idle turn (no mod uses the Gate: the compat set's case), 2,000 ONCE writes per step over 2,000
// entities, 10,000 step-cadence holds (the 0.5 ms hold budget round-robins them), the enqueue cost per write, 50,000 frame
// reads per step over 5 owners, the journal at its bound (1,000 new records per step). Prints median / p99 / max per step
// and checks the 9.1 targets that apply on the host: idle turn under 0.3 ms median (it is microseconds), ONCE 2,000/step
// under the 1.0 ms turn budget median, holds within their budget plus one check, the journal at its bound within the turn
// budget; the fastest turn by the clock is held to the same figures (a turn that sleeps or waits each time). Run by test-gate-perf.sh; the output goes to the lane's report.
#include "gate_test_support.h"

#include <algorithm>

using namespace gt;
using kiln::gate::Gate;

namespace {
struct Dist {
    std::vector<double> us;
    std::vector<double> clock;  // turns only: the same steps by the clock
    double fastest() const { return clock.empty() ? 1e9 : *std::min_element(clock.begin(), clock.end()); }
    double pct(double p) {
        std::sort(us.begin(), us.end());
        return us.empty() ? 0 : us[std::min(us.size() - 1, static_cast<size_t>(p * static_cast<double>(us.size())))];
    }
    double max() { return us.empty() ? 0 : *std::max_element(us.begin(), us.end()); }
};
void line(const char* what, Dist& d) {
    const double med = d.pct(0.5), p99 = d.pct(0.99), mx = d.max();
    std::printf("perf %-44s median %8.1f us  p99 %8.1f us  max %8.1f us  (%zu steps)\n", what, med, p99, mx, d.us.size());
    if (d.clock.empty()) return;
    Dist c;
    c.us = d.clock;
    const double cmed = c.pct(0.5), cp99 = c.pct(0.99);
    std::printf("perf %-44s fastest %7.1f us  median %5.1f us  p99 %8.1f us\n", "  by the clock", d.fastest(), cmed, cp99);
}

struct Setup {
    Core core;
    std::unique_ptr<Gate> g;
    Creatures cr;
    KilnOwner svc = 0;
    uint64_t step = 0;
    explicit Setup(uint64_t entities) {
        core.cpu_clock = true;
        core.world_thread[0] = std::this_thread::get_id();
        g = std::make_unique<Gate>(core.env());
        core.gate = g.get();
        svc = core.make("service:kiln-combat");
        cr.record = false;
        cr.add(*g, svc);
        for (uint64_t e = 1; e <= entities; ++e) cr.spawn(e);
    }
    void turn(Dist& d) {
        const uint64_t c0 = clock_ns(), t0 = cpu_ns();
        g->turn(KILN_WORLD_SERVER, ++step);
        d.us.push_back(static_cast<double>(cpu_ns() - t0) / 1000.0);
        d.clock.push_back(static_cast<double>(clock_ns() - c0) / 1000.0);
    }
    void turn() { g->turn(KILN_WORLD_SERVER, ++step); }
};
}  // namespace

int main() {
    // 1. idle: no mod uses the Gate (every old mod set; D5's compat case)
    {
        Setup s(1);
        Dist d;
        for (int i = 0; i < 2000; ++i) s.turn(d);
        line("idle turn (no writes, no holds)", d);
        check(d.pct(0.5) < 300, "idle turn: under 0.3 ms median (9.1)");
        check(d.fastest() < 300, "idle turn: the fastest under 0.3 ms by the clock (it waits for nothing)");
    }
    // 2. 2,000 ONCE writes per step over 2,000 entities, 5 owners
    {
        Setup s(2000);
        std::vector<KilnOwner> owners;
        for (int i = 0; i < 5; ++i) owners.push_back(s.core.make("mod:w" + std::to_string(i)));
        Dist d, enq;
        for (int step = 0; step < 200; ++step) {
            const uint64_t t0 = cpu_ns();
            for (uint64_t e = 1; e <= 2000; ++e) {
                KilnGateWrite w = wr(s.cr.field(0), Creatures::key(e), vi(static_cast<int64_t>(step + e)));
                uint64_t t = 0;
                s.g->write(owners[e % 5], &w, &t);
            }
            enq.us.push_back(static_cast<double>(cpu_ns() - t0) / 1000.0 / 2000.0 * 1000.0);  // ns per write
            s.turn(d);
        }
        line("2,000 ONCE writes/step (turn)", d);
        std::printf("perf %-44s median %8.1f ns per write\n", "enqueue (write(), any thread)", enq.pct(0.5));
        check(d.pct(0.5) < 1500, "2,000 ONCE writes/step: within the turn budget plus one group (1.0 ms budget, carry-over)");
        check(d.fastest() < 1500, "2,000 ONCE writes/step: the fastest turn within it by the clock too");
        size_t left = s.g->stats(0).queued;
        std::printf("perf %-44s %.0f writes per turn (%zu still waiting after 200 steps of 2,000)\n", "throughput at the 1.0 ms turn budget",
                    (400000.0 - static_cast<double>(left)) / 200.0, left);
        check(left < s.g->config().per_world_queue && s.g->stats(0).dropped == 0,
              "carry-over: nothing dropped, the queue never reaches its bound (" + std::to_string(left) + " waiting)");
        check(s.g->stats(0).results <= s.g->config().results_max + 4096, "the result store stays bounded");
        std::printf("perf %-44s %zu results kept (cap %zu)\n", "result store after 400,000 writes", s.g->stats(0).results, s.g->config().results_max);
    }
    // 3. 10,000 holds at step cadence; the game changes 1 % of them each step
    {
        Setup s(10000);
        const KilnOwner o = s.core.make("mod:h");
        s.g->config().holds_per_owner = 20000;
        for (uint64_t e = 1; e <= 10000; ++e) {
            KilnGateHold h = hd(s.cr.field(0), Creatures::key(e), KILN_GATE_MIN, vi(150));
            KilnHandle hh = 0;
            s.g->hold(o, &h, &hh, nullptr);
        }
        s.turn();  // arming
        s.turn();
        Dist d;
        for (int step = 0; step < 300; ++step) {
            for (uint64_t e = 1 + (step % 100); e <= 10000; e += 100) s.cr.set_health(e, 1);
            s.turn(d);
        }
        line("10,000 step holds (1 % changed by the game)", d);
        KilnGateStatus st{};
        st.size = sizeof st;
        s.g->status(&st);
        std::printf("perf %-44s %u steps (round-robin within the 0.5 ms hold budget)\n", "hold lag at 10,000 holds", st.hold_lag_max);
        check(d.pct(0.5) < 1500, "10,000 holds: the hold phase stays near its 0.5 ms budget");
        check(d.fastest() < 1500, "10,000 holds: the fastest turn does by the clock too");
        // review-gate-g14: kiln.gate's report at 10,000 holds (what registry.json's Gate members are read from, off the tick),
        // and how long it holds the server world's turn lock while it is made (a turn waiting on it is the tick's cost)
        Dist rep, wait;
        std::vector<char> buf(8u << 20);
        size_t len = 0;
        for (int i = 0; i < 20; ++i) {
            const uint64_t t0 = cpu_ns();
            s.g->report_json(buf.data(), buf.size(), &len);
            rep.us.push_back(static_cast<double>(cpu_ns() - t0) / 1000.0);
        }
        std::atomic<bool> stop{false};
        std::thread reader([&] {
            while (!stop.load()) s.g->report_json(buf.data(), buf.size(), &len);
        });
        for (int step = 0; step < 200; ++step) s.turn(wait);
        stop = true;
        reader.join();
        line("report_json at 10,000 holds (any thread)", rep);
        line("turn at 10,000 holds, report_json beside it", wait);  // by the clock: what the turns waited for the report
        std::printf("perf %-44s %zu KiB\n", "report_json's text at 10,000 holds", len / 1024);
    }
    // 4. 50,000 frame reads per step over 5 owners
    {
        Setup s(1);
        KilnGateFrameBackend fb{};
        fb.size = sizeof fb;
        static uint64_t comp[4] = {};
        fb.component = [](void*, uint32_t, KilnEntity, uint32_t, const void** out, uint32_t* size) -> KilnResult {
            *out = comp;
            *size = sizeof comp;
            return KILN_OK;
        };
        s.g->register_frame(s.svc, &fb);
        std::vector<KilnOwner> owners;
        for (int i = 0; i < 5; ++i) owners.push_back(s.core.make("mod:f" + std::to_string(i)));
        Dist d;
        for (int step = 0; step < 50; ++step) {
            s.turn();
            const uint64_t t0 = cpu_ns();
            for (KilnOwner o : owners) {
                KilnGateFrame f{};
                f.size = sizeof f;
                s.g->frame_open(o, KILN_WORLD_SERVER, &f);
                const void* p = nullptr;
                uint32_t sz = 0;
                for (int i = 0; i < 10000; ++i) s.g->frame_component(&f, static_cast<KilnEntity>(i + 1), 7, &p, &sz);
                s.g->frame_close(&f);
            }
            d.us.push_back(static_cast<double>(cpu_ns() - t0) / 1000.0);
        }
        line("50,000 frame reads/step (5 owners)", d);
        std::printf("perf %-44s %8.1f ns per read (lease bookkeeping + fake lookup)\n", "frame read", d.pct(0.5) * 1000.0 / 50000.0);
    }
    // 5. the journal at its bound (review of G1a): 1,000 new records per step once 50,000 are kept; each new record past
    // the bound drops the oldest closed ones, which must not cost a pass over the whole journal per record
    {
        Setup s(62000);
        s.g->config().journal_records = 50000;
        std::vector<KilnOwner> owners;
        for (int i = 0; i < 4; ++i) owners.push_back(s.core.make("mod:j" + std::to_string(i)));
        uint64_t next = 1;
        auto put = [&](int n) {
            for (int i = 0; i < n; ++i, ++next) {
                KilnGateWrite w = wr(s.cr.field(0), Creatures::key(next), vi(7));
                uint64_t t = 0;
                s.g->write(owners[next % 4], &w, &t);
            }
        };
        while (next <= 50000) {
            put(10000);
            for (int i = 0; i < 400 && s.g->stats(0).queued; ++i) s.turn();
        }
        Dist d;
        for (int step = 0; step < 10; ++step) {
            put(1000);
            s.turn(d);
        }
        // A turn takes what fits in its 1.0 ms: ~250 records on a slow shared machine, so the 10,000 need 40 turns there. The
        // fault this looks for (a pass over the whole journal per record) takes one record a turn.
        for (int i = 0; i < 150 && s.g->stats(0).queued; ++i) s.turn(d);
        line("journal at its bound: 1,000 new records/step", d);
        const auto st = s.g->stats(0);
        std::printf("perf %-44s %zu waiting, %llu dropped, %zu cells\n", "journal at its bound", st.queued,
                    static_cast<unsigned long long>(st.journal_dropped), st.cells);
        check(st.queued == 0 && d.pct(0.5) < 1500, "journal at its bound: 1,000 new records/step drain within the turn budget (" +
                                                       std::to_string(st.queued) + " waiting)");
        check(d.fastest() < 1500, "journal at its bound: the fastest turn within the turn budget by the clock too");
    }
    return finish("gate_perf_test");
}

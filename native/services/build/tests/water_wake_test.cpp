// SPDX-License-Identifier: MIT
// Host tests of water_wake.h: the lab-only counts of the water simulation's sleeping chunks and their wakes.
#include <cstdio>
#include <cstring>
#include <vector>

#include "../water_wake.h"

using namespace kb::water_wake;

static int g_checks = 0, g_fail = 0;
static void check(bool ok, const char* what) {
    ++g_checks;
    if (!ok) {
        ++g_fail;
        std::printf("FAIL %s\n", what);
    }
}

namespace {
// A made-up simulation and world with the offsets of server 27410843.
struct Game {
    std::vector<uint8_t> sim = std::vector<uint8_t>(0x3e600);
    std::vector<uint8_t> world = std::vector<uint8_t>(0x1800);
    Offsets o{0x40, 0x116c, 0x1308, 0x1020, 0x1048, 0x1098, 0x3e5ec};
    Game() {
        const auto w = reinterpret_cast<uintptr_t>(world.data());
        std::memcpy(sim.data() + 0x40, &w, sizeof w);
        sim[0x3e5ec] = 2;
    }
    void u32(size_t at, uint32_t v) { std::memcpy(world.data() + at, &v, sizeof v); }
    void u64(size_t at, uint64_t v) { std::memcpy(world.data() + at, &v, sizeof v); }
};
bool plain(void* d, const void* s, size_t n) {
    std::memcpy(d, s, n);
    return true;
}
}  // namespace

int main() {
    Game g;
    g.u64(0x1020, 812);
    g.u64(0x1048, 3400);
    g.u64(0x1098, 4);
    g.u32(0x116c, 250);
    g.u32(0x1308, 137);
    const Counts c = read_counts(g.sim.data(), g.o, plain);
    check(c == Counts{2, 812, 3400, 250, 137, 4}, "every count and the mode");

    check(read_counts(nullptr, g.o, plain) == Counts{}, "no simulation: all unknown");
    Offsets old = g.o;  // a build without the set of failed wakes (26430253 / 26430625)
    old.failed = old.reload = old.active = -1;
    check(read_counts(g.sim.data(), old, plain) == Counts{2, -1, 3400, 250, -1, -1}, "unmapped counts stay unknown, the rest read");
    check(read_counts(g.sim.data(), Offsets{}, plain) == Counts{}, "nothing mapped: all unknown, nothing read");
    Offsets no_world = g.o;
    no_world.sim_world = -1;
    check(read_counts(g.sim.data(), no_world, plain) == Counts{2, -1, -1, -1, -1, -1}, "no world offset: only the mode");
    check(read_counts(g.sim.data(), g.o, [](void*, const void*, size_t) { return false; }) == Counts{}, "unreadable memory: all unknown");
    Game closed;
    std::memset(closed.sim.data() + 0x40, 0, 8);
    check(read_counts(closed.sim.data(), closed.o, plain) == Counts{2, -1, -1, -1, -1, -1}, "a null world pointer is not followed");

    Watch w;
    Counts s{2, 10, 20, 0, 0, 0};
    check(w.add(s), "the first sample is worth a line");
    s.active = 11;
    check(!w.add(s), "flowing chunks come and go all the time: no line");
    s.requests = 150, s.failed = 100, s.reload = 2;
    check(w.add(s) && w.over == 0, "100 failed wakes is the limit, not over it");
    s.failed = 101;
    check(w.add(s) && w.over == 1 && w.over_longest == 1, "101 is over it");
    check(!w.add(s) && w.over == 2 && w.over_longest == 2, "unchanged counts: no line, the run grows");
    s.failed = 3, s.reload = 0;
    check(w.add(s) && w.over_run == 0 && w.over_longest == 2, "back under the limit ends the run");
    check(w.max_failed == 101 && w.max_requests == 150 && w.max_reload == 2 && w.samples == 6 && w.reloading == 3, "the peaks and the totals");
    Watch unknown;
    check(unknown.add(Counts{}) && unknown.over == 0 && unknown.max_failed == 0 && unknown.reloading == 0, "unknown counts are never over the limit");

    std::printf("water_wake_test: %d checks, %d failed\n", g_checks, g_fail);
    return g_fail ? 1 : 0;
}

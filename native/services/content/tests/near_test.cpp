// SPDX-License-Identifier: MIT
// kiln.content near memory (nearmem.cpp), host test: no game, no Wine. The policy runs against a simulated address
// space (SimSpace) built from maps of real layouts, so what happens on a native Windows server can be replayed:
//   - the layout of GitHub issue 14: targets 0x152F5D230 and 0x160A80F00 about 3.8 GB above the arena at 0x70000000, a
//     neighbourhood of more than 4096 regions and a few free holes;
//   - the Wine layout of docs/re/content.md section 10: the low 4 GB nearly full, targets 0x1714260 / 0xd7a83f0;
//   - a window with no free hole at all, a hole that is too small, a scan stopped by its budget;
//   - targets at the bottom and the top of the address space.
// run.sh builds and runs it. Exit code 0 = every check passed.
#include <algorithm>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <map>
#include <string>
#include <utility>
#include <vector>

#include "../nearmem.h"

using namespace kc::nearmem;

static int g_fail = 0, g_checks = 0;
#define CHECK(cond, ...)                                                \
    do {                                                                \
        ++g_checks;                                                     \
        if (!(cond)) {                                                  \
            ++g_fail;                                                   \
            std::printf("FAIL %s:%d: %s: ", __FILE__, __LINE__, #cond); \
            std::printf(__VA_ARGS__);                                   \
            std::printf("\n");                                          \
        }                                                               \
    } while (0)

constexpr uintptr_t KB = 0x400, MB = 0x100000, GB = 0x40000000;

// ---------------------------------------------------------------------------------------------- the simulation ----
// Used ranges of an address space (each one a region, as VirtualQuery reports an allocation) and the free gaps between.
static bool g_wine_pages = false;  // query() answers as Wine does (see Region in nearmem.h)

class SimSpace final : public Space {
public:
    Limits lim;
    bool wine_pages = g_wine_pages;
    std::map<uintptr_t, uintptr_t> used;  // base -> size, no overlaps
    std::map<uintptr_t, uintptr_t> ours;  // what reserve() made: where commit may work
    std::vector<std::pair<uintptr_t, uintptr_t>> hidden;  // [from, to) query() calls free and reserve() refuses
    uint64_t clock = 0, queries = 0, reserves = 0, commits = 0, cost_us = 1;
    uintptr_t front_hint = 0;  // the lowest address front() may return
    // Optional stock Wine 9.0 allocator model: requests that fit inside [wine_top_base, wine_top_end) go there
    // bottom-up (Wine's 31 MB top reserved area); larger ones fall back to mmap_top (top-down when mmap_top_down is
    // true, bottom-up when false, as with legacy_va_layout=1). All 0 by default, leaving bottom-up tests untouched.
    uintptr_t wine_top_base = 0, wine_top_end = 0;
    uintptr_t mmap_top = 0;
    bool mmap_top_down = true;
    bool fail_commit = false, refuse_reserve = false;
    std::vector<uintptr_t> asked;  // every address query() was called with

    uintptr_t round(uintptr_t n) const { return (n + lim.granularity - 1) & ~(lim.granularity - 1); }

    Limits limits() override { return lim; }

    bool query(uintptr_t addr, Region* out) override {
        const bool ok = query_true(addr, out);
        if (ok && wine_pages && addr >= lim.lowest) {  // the page asked about is the start of the region, the end is the run's
            const uintptr_t page = addr & ~uintptr_t(0xFFF), end = out->base + out->size;
            out->base = page;
            out->size = end - page;
        }
        return ok;
    }

    bool query_true(uintptr_t addr, Region* out) {
        ++queries;
        clock += cost_us;
        asked.push_back(addr);
        if (addr > lim.highest) return false;
        if (addr < lim.lowest) {
            *out = Region{0, lim.lowest, false, 0};  // never free for an application
            return true;
        }
        auto next = used.upper_bound(addr);
        uintptr_t gap_start = lim.lowest;
        if (next != used.begin()) {
            auto prev = std::prev(next);
            if (addr < prev->first + prev->second) {
                *out = Region{prev->first, prev->second, false, prev->first};
                return true;
            }
            gap_start = prev->first + prev->second;
        }
        const uintptr_t gap_end = next == used.end() ? lim.highest + 1 : next->first;
        *out = Region{gap_start, gap_end - gap_start, true, 0};
        return true;
    }

    bool is_free(uintptr_t at, uintptr_t n) const {
        if (at < lim.lowest || at + n > lim.highest + 1 || at + n < at) return false;
        auto next = used.lower_bound(at);
        if (next != used.end() && next->first < at + n) return false;
        if (next != used.begin()) {
            auto prev = std::prev(next);
            if (prev->first + prev->second > at) return false;
        }
        return true;
    }

    uintptr_t reserve(uintptr_t at, uintptr_t n) override {
        ++reserves;
        n = round(n);
        if (refuse_reserve || at % lim.granularity || !is_free(at, n)) return 0;
        for (auto& [from, to] : hidden)
            if (at < to && at + n > from) return 0;
        used[at] = n;
        ours[at] = n;
        return at;
    }

    bool commit(uintptr_t at, uintptr_t n) override {
        ++commits;
        if (fail_commit) return false;
        auto it = ours.upper_bound(at);
        if (it == ours.begin()) return false;
        --it;
        return at >= it->first && at + n <= it->first + it->second;
    }

    bool is_free_all(uintptr_t at, uintptr_t n) const {
        if (!is_free(at, n)) return false;
        for (const auto& [hf, ht] : hidden)
            if (at < ht && at + n > hf) return false;
        return true;
    }

    uintptr_t find_bottom_up(uintptr_t start, uintptr_t limit_end, uintptr_t n, bool check_hidden) const {
        uintptr_t a = std::max(lim.lowest, (start + lim.granularity - 1) & ~(lim.granularity - 1));
        for (;;) {
            if (a + n < a || a + n > limit_end) return 0;
            bool ok = is_free(a, n);
            uintptr_t bump = 0;
            if (!ok) {
                auto it = used.upper_bound(a);
                if (it != used.begin()) {
                    --it;
                    if (it->first + it->second > a) bump = it->first + it->second;
                }
                if (!bump) {
                    auto next = used.lower_bound(a);
                    if (next != used.end() && next->first < a + n) bump = next->first + next->second;
                }
            }
            if (check_hidden) {
                for (const auto& [hf, ht] : hidden) {
                    if (hf < a + n && ht > a) {
                        ok = false;
                        bump = std::max(bump, ht);
                    }
                }
            }
            if (ok) return a;
            if (!bump) return 0;
            const uintptr_t next_a = (bump + lim.granularity - 1) & ~(lim.granularity - 1);
            if (next_a <= a) return 0;
            a = next_a;
        }
    }

    uintptr_t find_top_down(uintptr_t top_end, uintptr_t n) const {
        uintptr_t hi = std::min(top_end, lim.highest + 1) & ~(lim.granularity - 1);
        while (hi >= n + lim.lowest) {
            const uintptr_t lo = (hi - n) & ~(lim.granularity - 1);
            bool blocked = false;
            uintptr_t max_start = 0;
            auto it = used.lower_bound(lo + n);
            if (it != used.begin()) {
                --it;
                if (it->first + it->second > lo) {
                    blocked = true;
                    max_start = it->first;
                }
            }
            for (const auto& [hf, ht] : hidden) {
                if (hf < lo + n && ht > lo) {
                    blocked = true;
                    max_start = std::max(max_start, hf);
                }
            }
            if (!blocked) return lo;
            const uintptr_t next_hi = max_start & ~(lim.granularity - 1);
            if (next_hi >= hi) break;
            hi = next_hi;
        }
        return 0;
    }

    uintptr_t front(uintptr_t n) override {
        n = round(n);
        if (wine_top_base < wine_top_end && n <= wine_top_end - wine_top_base) {
            if (const uintptr_t p = find_bottom_up(wine_top_base, wine_top_end, n, true)) return p;
        }
        if (mmap_top) {
            if (mmap_top_down) return find_top_down(mmap_top, n);
            return find_bottom_up(mmap_top, lim.highest + 1, n, true);
        }
        return find_bottom_up(front_hint, lim.highest + 1, n, false);
    }

    // Simulates Wine's anon_mmap_alloc(n + granularity) + unmap_extra_space(): allocates n bytes from mmap_top and
    // leaves a 64 KB free scrap between consecutive large allocations.
    uintptr_t mmap_take(uintptr_t n) {
        n = round(n);
        const uintptr_t p = mmap_top_down ? find_top_down(mmap_top, n + lim.granularity)
                                          : find_bottom_up(mmap_top, lim.highest + 1, n + lim.granularity, true);
        if (!p) {
            std::printf("SimSpace: mmap_take(%llx) out of space\n", (unsigned long long)n);
            std::abort();
        }
        take(p, n);
        return p;
    }

    uint64_t now_us() override { return clock; }

    // The game's own allocations ---------------------------------------------------------------------------------
    void take(uintptr_t at, uintptr_t n) {
        n = round(n);
        if (!is_free(at, n)) {
            std::printf("SimSpace: %llx+%llx is not free\n", (unsigned long long)at, (unsigned long long)n);
            std::abort();
        }
        used[at] = n;
    }
    // `count` regions of `size` bytes, back to back from `at`
    void take_run(uintptr_t at, uintptr_t count, uintptr_t size) {
        for (uintptr_t i = 0; i < count; ++i) take(at + i * size, size);
    }
    // everything free in [lo, hi) as regions of `piece` bytes (what the game's pools and heaps do to the space)
    void fill(uintptr_t lo, uintptr_t hi, uintptr_t piece) {
        uintptr_t a = lo;
        while (a < hi) {
            Region r;
            const bool ok = query_true(a, &r);
            if (!ok) break;
            const uintptr_t e = std::min(r.base + r.size, hi);
            if (r.free) {
                for (uintptr_t b = std::max(a, r.base); b < e; b += piece) used[b] = std::min(piece, e - b);
            }
            a = e;
        }
        queries = 0;
        clock = 0;
        asked.clear();
    }
    // The region that holds `at` becomes free (an allocation the game released).
    void open(uintptr_t at) {
        Region r;
        if (query_true(at, &r) && !r.free) used.erase(r.base);
    }
    // [at, at + n) becomes free inside the used region that holds it; the rest of the region stays used.
    void punch(uintptr_t at, uintptr_t n) {
        Region r;
        if (!query_true(at, &r) || r.free) return;
        used.erase(r.base);
        if (at > r.base) used[r.base] = at - r.base;
        if (at + n < r.base + r.size) used[at + n] = r.base + r.size - (at + n);
    }
    // [at, at + n) becomes free across any number of used regions.
    void punch_range(uintptr_t at, uintptr_t n) {
        const uintptr_t end = at + n;
        auto it = used.lower_bound(at);
        if (it != used.begin()) {
            auto prev = std::prev(it);
            if (prev->first + prev->second > at) it = prev;
        }
        while (it != used.end() && it->first < end) {
            const uintptr_t rb = it->first, re = rb + it->second;
            it = used.erase(it);
            if (rb < at) used[rb] = at - rb;
            if (re > end) used[end] = re - end;
        }
    }
};

// ---------------------------------------------------------------------------------------------- harness ----------
struct Logs {
    std::vector<std::pair<int, std::string>> lines;
    int warnings() const {
        int n = 0;
        for (auto& l : lines) n += l.first == 1;
        return n;
    }
    const std::string* warning(size_t i = 0) const {
        for (auto& l : lines)
            if (l.first == 1 && i-- == 0) return &l.second;
        return nullptr;
    }
    bool has(const std::string& s) const {
        for (auto& l : lines)
            if (l.second.find(s) != std::string::npos) return true;
        return false;
    }
};

static NearMemory make(SimSpace& sp, Logs& lg, Config cfg = {}) {
    return NearMemory(sp, std::move(cfg), [&lg](int level, const std::string& s) { lg.lines.emplace_back(level, s); });
}

static bool contains(const std::string* s, const char* part) { return s && s->find(part) != std::string::npos; }

// What every allocation must satisfy, whatever the layout: 16-aligned, both ends within reach of the target, inside
// memory the policy reserved.
static void check_alloc(SimSpace& sp, const Config& cfg, uintptr_t p, uintptr_t target, size_t n, const char* what) {
    CHECK(p != 0, "%s: no memory", what);
    if (!p) return;
    CHECK(p % 16 == 0, "%s: %llx is not 16-aligned", what, (unsigned long long)p);
    const uintptr_t far = std::max(p > target ? p - target : target - p, (p + n) > target ? p + n - target : target - p - n);
    CHECK(far < cfg.reach, "%s: %llx is %llx from the target %llx (reach %llx)", what, (unsigned long long)p, (unsigned long long)far,
          (unsigned long long)target, (unsigned long long)cfg.reach);
    auto it = sp.ours.upper_bound(p);
    CHECK(it != sp.ours.begin() && (--it, p + n <= it->first + it->second), "%s: %llx is not inside a reservation made by the policy", what, (unsigned long long)p);
}

// ---- the scan of dev.21, for contrast (native/services/content/game.cpp before this change): 4096 regions per direction
static uintptr_t legacy_reserve_near(Space& sp, uintptr_t target, size_t size, intptr_t reach) {
    const Limits lim = sp.limits();
    const uintptr_t gran = lim.granularity;
    const uintptr_t lo = target > static_cast<uintptr_t>(reach) + 0x10000 ? target - reach : 0x10000;
    const uintptr_t hi = target + reach;
    for (int dir = 0; dir < 2; ++dir) {
        uintptr_t a = dir == 0 ? (target + gran - 1) & ~(gran - 1) : (target - size) & ~(gran - 1);
        for (int tries = 0; tries < 4096 && a >= lo && a + size <= hi; ++tries) {
            Region r;
            if (!sp.query(a, &r)) break;
            if (r.free) {
                const uintptr_t fbase = (r.base + gran - 1) & ~(gran - 1);
                const uintptr_t fend = r.base + r.size;
                const uintptr_t at = dir == 0 ? std::max(fbase, a) : std::min(a, (fend - size) & ~(gran - 1));
                if (at >= fbase && at + size <= fend)
                    if (uintptr_t p = sp.reserve(at, size)) return p;
            }
            if (dir == 0) a = (r.base + r.size + gran - 1) & ~(gran - 1);
            else {
                if (r.base < size + gran) break;
                a = (r.base - size) & ~(gran - 1);
            }
        }
    }
    return 0;
}

// ---------------------------------------------------------------------------------------------- the layouts ------
constexpr uintptr_t kItem = 0x152F5D230ull, kRecipe = 0x160A80F00ull;  // GitHub issue 14

// The neighbourhood of issue 14, as the game left it: 4 GB of back-to-back 128 KB regions around the item data (more than
// 4096 either way), a hole of 1 MB 768 MB above the item data and one of 512 KB 1.75 GB below it.
static void dense_neighbourhood(SimSpace& sp, uintptr_t* hole_up, uintptr_t* hole_down) {
    const uintptr_t first = 0xD3000000ull, last = 0x1D3000000ull;
    *hole_up = (kItem + 0x30000000ull) & ~uintptr_t(0xFFFF);
    *hole_down = (kItem - 0x70000000ull) & ~uintptr_t(0xFFFF);
    for (uintptr_t a = first; a < last; a += 128 * KB) {
        if ((a >= *hole_up && a < *hole_up + MB) || (a >= *hole_down && a < *hole_down + 512 * KB)) continue;
        sp.take(a, 128 * KB);
    }
}

// ---------------------------------------------------------------------------------------------- the tests ---------

// Issue 14, the arena of dev.21 at 0x70000000 and no other: what the old scan could not do, the new one does.
static void test_issue_dense() {
    std::printf("== issue 14: dense neighbourhood, free holes beyond 4096 regions\n");
    SimSpace sp;
    uintptr_t up = 0, down = 0;
    dense_neighbourhood(sp, &up, &down);
    CHECK(sp.reserve(0x70000000, 128 * MB) == 0x70000000, "the dev.21 arena");
    // the old scan: 4096 regions up are 512 MB of these regions, and 4096 steps down about 1.3 GB: neither hole is reached
    CHECK(legacy_reserve_near(sp, kItem, 0x40000, 0x7F000000) == 0, "dev.21's scan found a hole (the layout does not reproduce the issue)");
    CHECK(legacy_reserve_near(sp, kRecipe, 0x40000, 0x7F000000) == 0, "dev.21's scan found a hole near the recipe");
    Logs lg;
    Config cfg;
    NearMemory nm = make(sp, lg, cfg);
    nm.add(0x70000000, 0);  // no room is no chunk
    CHECK(nm.chunks().empty(), "add of nothing");
    const uintptr_t p = nm.alloc(kItem, 2112);
    check_alloc(sp, cfg, p, kItem, 2112, "item clone");
    CHECK(p >= up && p < up + MB, "the clone is in the hole above the item data (%llx)", (unsigned long long)p);
    CHECK(nm.last_scan().up.regions > 4096, "the walk went on past 4096 regions (%u)", nm.last_scan().up.regions);
    CHECK(nm.arenas().size() == 1, "one arena was made (%zu)", nm.arenas().size());
    CHECK(lg.warnings() == 0, "no warning");
    // the recipe data is 205 MB above: the same chunk serves it, without a second scan
    const uint64_t q = sp.queries;
    const uintptr_t r = nm.alloc(kRecipe, 384);
    check_alloc(sp, cfg, r, kRecipe, 384, "recipe clone");
    CHECK(sp.queries == q, "the recipe took no scan (%llu queries)", (unsigned long long)(sp.queries - q));
    CHECK(nm.chunks().size() == 1, "one chunk for both (%zu)", nm.chunks().size());
}

// Issue 14 with the boot arenas: the game fills the whole space around its data and nothing is left to scan.
static void test_issue_boot_ladder() {
    std::printf("== issue 14: arenas reserved at boot, the game then fills every free address\n");
    SimSpace sp;
    sp.front_hint = 0x20000000;  // the system's next default allocation: in the low region
    sp.take(0x10000000, 0x2000000);  // a module
    Logs lg;
    Config cfg;
    NearMemory nm = make(sp, lg, cfg);
    nm.boot();
    CHECK(nm.arenas().size() == 8, "low arena + 7 above 4 GB (%zu)", nm.arenas().size());
    CHECK(!nm.arenas().empty() && nm.arenas()[0].base == 0x78000000, "the low arena stays at 0x78000000");
    CHECK(nm.arenas().size() > 1 && nm.arenas()[1].base == 0x100000000ull, "the ladder starts at 4 GB (%llx)", (unsigned long long)nm.arenas()[1].base);
    CHECK(lg.has("128 MB set aside at 0000000078000000"), "the boot line of dev.21 is still logged");
    // the game's allocations land everywhere else, back to back
    sp.fill(0x10000, 0x100000000ull, 256 * KB);
    sp.fill(0x100000000ull, 0x700000000ull, 256 * KB);
    const uintptr_t p = nm.alloc(kItem, 2112);
    check_alloc(sp, cfg, p, kItem, 2112, "item clone");
    const uintptr_t r = nm.alloc(kRecipe, 384);
    check_alloc(sp, cfg, r, kRecipe, 384, "recipe clone");
    CHECK(lg.warnings() == 0, "no warning (%s)", lg.warning() ? lg.warning()->c_str() : "");
    // hundreds of definitions: 3000 items of 2112 bytes from different places of the data
    int fail = 0;
    for (int i = 0; i < 3000; ++i) {
        const uintptr_t t = 0x120000000ull + static_cast<uintptr_t>(i) * 0x40000;
        const uintptr_t q = nm.alloc(t, 2112);
        if (!q) ++fail;
        else check_alloc(sp, cfg, q, t, 2112, "many");
    }
    CHECK(fail == 0, "%d of 3000 allocations failed", fail);
    std::printf("   %s\n", nm.report().c_str());
}

// #292: the reporter redacted addresses, but every failed boot had seven arenas, the nearest
// 2.61-2.84 GiB ABOVE the collection. Even 2112 bytes had no aligned space left at world load.
// Exercise both ways to get that gap, below the first big run and at a refused rung.
static void test_buff_cold_start() {
    constexpr uintptr_t high = 0x20000000000ull;
    for (bool missed : {false, true}) {
        for (uintptr_t above : {2673 * MB, 2888 * MB, 2908 * MB}) {
            SimSpace sp;
            Logs lg;
            Config cfg;
            uintptr_t nearest = high;
            if (missed) {
                sp.front_hint = high;
                sp.take(high + cfg.ladder_stride, 4 * cfg.ladder_size);  // all four tries for the second arena
                nearest += 2 * cfg.ladder_stride;
            } else {
                // A default allocation can use a small hole before the first 1 GiB gap.
                sp.take(sp.lim.lowest, high - 3 * GB - sp.lim.lowest);
                for (int i = 0; i < 6; ++i)
                    sp.take(high - i * 512 * MB - sp.lim.granularity, sp.lim.granularity);
            }
            const uintptr_t coll = nearest - above + 0xda60;
            NearMemory nm = make(sp, lg, cfg);
            nm.boot();
            CHECK(sp.commits == 0, "cold-start reservations use no committed pages");
            sp.fill(coll - 2 * GB, coll + 2 * GB + 128 * MB, 320 * KB);
            const auto before = sp.queries;
            check_alloc(sp, cfg, nm.alloc(coll + 110 * MB, 2112), coll + 110 * MB, 2112, "early game-data allocation");
            check_alloc(sp, cfg, nm.alloc(coll, 804816), coll, 804816, "278 game buffs plus 4096 clones");
            check_alloc(sp, cfg, nm.alloc(coll, 101000), coll, 101000, "room for the enlarged lookup table");
            CHECK(sp.queries == before, "boot covers the filled window (missed rung %d, distance %llu MiB)",
                  missed, (unsigned long long)(above / MB));
            if (lg.warning()) std::printf("   %s\n", lg.warning()->c_str());
        }
    }
    // The fixed low arena can reach the nominal preceding rung at 3.5 GiB, yet still
    // come up short of a collection 2.8 GiB below the first high reservation.
    {
        SimSpace sp;
        Logs lg;
        Config cfg;
        sp.front_hint = 7 * GB;
        NearMemory nm = make(sp, lg, cfg);
        nm.boot();
        const uintptr_t coll = sp.front_hint - 2888 * MB;
        sp.fill(coll - 2 * GB, coll + 2 * GB, 4 * MB);
        check_alloc(sp, cfg, nm.alloc(coll, 804816), coll, 804816, "between the low arena and the first high one");
    }
    // Boundary between the low arena and the first high rung: a gap just under 2*reach still
    // fails an 832 KiB buff mirror because from_arena checks the far end of the chunk.
    {
        SimSpace sp;
        Logs lg;
        Config cfg;
        sp.take(0x78000000, 0x10000);  // low arena lands at 0x70000000
        sp.front_hint = 0x16DF80000ull;  // dist(low, start) = 0xFDF80000 < 2*reach (0xFE000000)
        NearMemory nm = make(sp, lg, cfg);
        nm.boot();
        const uintptr_t coll = 0xEF000000ull;  // 0x7F000000 above low, 0x7EF80000 below start (+832 KB >= reach)
        sp.fill(coll - 2 * GB, coll + 2 * GB, 4 * MB);
        check_alloc(sp, cfg, nm.alloc(coll, 804816), coll, 804816, "boundary gap between low arena and first high rung");
    }
    // A missed rung blocked by a 1.4 GiB reservation pushes a single spare to one side;
    // both sides of the blocker must remain within reach of a boot arena.
    {
        SimSpace sp;
        Logs lg;
        Config cfg;
        sp.front_hint = high;
        const uintptr_t rung1 = high + cfg.ladder_stride;
        sp.take(rung1 - 700 * MB, 1400 * MB);
        NearMemory nm = make(sp, lg, cfg);
        nm.boot();
        sp.fill(high + cfg.ladder_size, high + 2 * cfg.ladder_stride, 4 * MB);
        const auto before = sp.queries;
        const uintptr_t coll_lo = high + 2100 * MB;
        const uintptr_t coll_hi = high + 2 * cfg.ladder_stride - 2100 * MB;
        check_alloc(sp, cfg, nm.alloc(coll_lo, 804816), coll_lo, 804816, "missed rung with 1.4 GiB blocker (low side)");
        check_alloc(sp, cfg, nm.alloc(coll_hi, 804816), coll_hi, 804816, "missed rung with 1.4 GiB blocker (high side)");
        CHECK(sp.queries == before, "both sides of a 1.4 GiB missed-rung blocker are served from boot arenas");
    }
    // A missed rung blocked by a 2.2 GiB reservation (> 2*near_reach) must still be bridged from outside the blocker.
    {
        SimSpace sp;
        Logs lg;
        Config cfg;
        sp.front_hint = high;
        const uintptr_t rung1 = high + cfg.ladder_stride;
        sp.take(rung1 - 1100 * MB, 2200 * MB);
        NearMemory nm = make(sp, lg, cfg);
        nm.boot();
        sp.fill(high + cfg.ladder_size, high + 2 * cfg.ladder_stride, 4 * MB);
        const auto before = sp.queries;
        const uintptr_t coll = high + 2 * cfg.ladder_stride - 2700 * MB;
        check_alloc(sp, cfg, nm.alloc(coll, 804816), coll, 804816, "missed rung with 2.2 GiB blocker");
        CHECK(sp.queries == before, "2.2 GiB missed-rung blocker is bridged at boot");
    }
    // Pre-start spare pushed past 2*reach below start by a 1.7 GiB reservation must bridge the remaining gap to start.
    {
        SimSpace sp;
        Logs lg;
        Config cfg;
        sp.front_hint = high;
        sp.take(high - 4200 * MB, 1700 * MB);
        NearMemory nm = make(sp, lg, cfg);
        nm.boot();
        sp.fill(high - 5 * GB, high, 4 * MB);
        const auto before = sp.queries;
        const uintptr_t coll = high - 2100 * MB;
        check_alloc(sp, cfg, nm.alloc(coll, 804816), coll, 804816, "pre-start gap pushed past 2*reach");
        CHECK(sp.queries == before, "bridged pre-start gap serves without a runtime scan");
    }
    // Fragmented pre-start space whose only free hole is 1.25 MiB (< 2 MiB arena_found, >= 1 MiB) still fits the full buff room.
    {
        SimSpace sp;
        Logs lg;
        Config cfg;
        sp.front_hint = high;
        sp.fill(high - 5 * GB, high, 4 * MB);
        sp.punch(high - 3500 * MB, 1280 * KB);
        NearMemory nm = make(sp, lg, cfg);
        nm.boot();
        sp.fill(high - 5 * GB, high, 4 * MB);
        const auto before = sp.queries;
        const uintptr_t coll = high - 2888 * MB;
        check_alloc(sp, cfg, nm.alloc(coll + 110 * MB, 2112), coll + 110 * MB, 2112, "1.25 MiB hole early alloc");
        check_alloc(sp, cfg, nm.alloc(coll, 804816), coll, 804816, "1.25 MiB hole expanded buff room");
        check_alloc(sp, cfg, nm.alloc(coll, 101000), coll, 101000, "1.25 MiB hole buff header");
        CHECK(sp.queries == before, "1.25 MiB pre-start hole reserved at boot");
    }
}

// The Wine layout: the low 4 GB nearly full, the data in it; a clone served by kiln.assets above 4 GB.
static void test_wine() {
    std::printf("== Wine: low 4 GB nearly full\n");
    SimSpace sp;
    sp.front_hint = 0x10030000;
    sp.take(0x400000, 0x1000000);
    Logs lg;
    Config cfg;
    NearMemory nm = make(sp, lg, cfg);
    nm.boot();
    CHECK(!nm.arenas().empty() && nm.arenas()[0].base == 0x78000000, "the arena is where dev.21 put it");
    // 1 GB of pools from 0x10030000, the 490 MB read-only mapping, the 2 GB block above the arena, a few MB of holes
    sp.fill(0x10030000, 0x50030000, 64 * MB);
    sp.fill(0x50030000, 0x78000000, 490 * MB);
    sp.fill(0x80000000ull, 0x100000000ull, 2048 * MB);
    sp.fill(0x10000, 0x10030000, 1 * MB);
    sp.punch(0x10030000 + 5 * 64 * MB + MB, 2 * MB);
    sp.punch(0x50030000 + 100 * MB, 1 * MB);
    {
        // a skill node low in memory, then one 226 MB above it: the arena is 1.87 GB / 1.65 GB away
        uintptr_t t = 0x1714260;
        const uint64_t before = sp.queries;
        uintptr_t p = nm.alloc(t, 2112);
        check_alloc(sp, cfg, p, t, 2112, "wine low");
        CHECK(sp.queries == before, "the low arena served %llx without a scan", (unsigned long long)t);
        t = 0xd7a83f0;
        p = nm.alloc(t, 2112);
        check_alloc(sp, cfg, p, t, 2112, "wine low 2");
        t = 0x1000000;  // beside the first chunk: no scan
        const uint64_t q = sp.queries;
        p = nm.alloc(t, 4000);
        check_alloc(sp, cfg, p, t, 4000, "wine low 3");
        CHECK(sp.queries == q, "a target next to a chunk needs no scan");
    }
    CHECK(lg.warnings() == 0, "no warning");
    // a target above 4 GB, heap around it full: a ladder arena is in reach
    sp.fill(0x100000000ull, 0x400000000ull, 4 * MB);
    const uintptr_t t = 0x250000000ull;
    const uintptr_t p = nm.alloc(t, 2112);
    check_alloc(sp, cfg, p, t, 2112, "wine heap above 4 GB");
    // the low arena candidates: the first free one is taken
    SimSpace sp2;
    sp2.take(0x78000000, 0x10000);
    Logs lg2;
    NearMemory nm2 = make(sp2, lg2, cfg);
    nm2.boot();
    CHECK(nm2.arenas()[0].base == 0x70000000, "0x78000000 taken: the arena is at 0x70000000 (%llx)", (unsigned long long)nm2.arenas()[0].base);
    SimSpace sp3;
    for (uintptr_t a : {0x78000000ull, 0x70000000ull, 0x60000000ull, 0x50000000ull, 0x40000000ull}) sp3.take(a, 0x10000);
    Logs lg3;
    NearMemory nm3 = make(sp3, lg3, cfg);
    nm3.boot();
    CHECK(lg3.has("no room for 128 MB at any of the fixed low addresses"), "the log says that no low arena was possible");
    CHECK(std::count_if(nm3.arenas().begin(), nm3.arenas().end(), [](const auto& a) { return a.base >= 4 * GB; }) == 7,
          "all seven high arenas are made anyway");
    CHECK(nm3.arenas().size() == 8 && nm3.arenas().back().base < 4 * GB, "a small reservation covers the missing low arena");
}

// The ladder leaves no address up to its end out of reach of an arena; it follows the system's front.
static void test_ladder() {
    std::printf("== the ladder\n");
    SimSpace sp;
    Logs lg;
    Config cfg;
    NearMemory nm = make(sp, lg, cfg);
    nm.boot();
    int bad = 0;
    uintptr_t last = 0;
    for (const auto& a : nm.arenas()) last = std::max(last, a.base);
    CHECK(nm.arenas().size() == 8 && last == 0x100000000ull + 6 * cfg.ladder_stride, "7 arenas up to span (%llx)", (unsigned long long)last);
    // every address from the first arena to its end plus the reach has an arena in reach
    for (uintptr_t t = 0x100000000ull; t < last + cfg.reach - 256 * KB; t += 64 * MB) {
        uintptr_t best = ~uintptr_t(0);
        for (const auto& a : nm.arenas()) {
            if (a.base < 0x100000000ull) continue;
            best = std::min(best, std::max(a.base > t ? a.base - t : t - a.base, a.base + 256 * KB > t ? a.base + 256 * KB - t : t - a.base - 256 * KB));
        }
        if (best >= cfg.reach) ++bad;
    }
    CHECK(bad == 0, "%d targets in the ladder's range have no arena in reach", bad);
    // a front above 4 GB: the ladder starts there
    SimSpace sp2;
    sp2.front_hint = 0x180000000ull;
    Logs lg2;
    NearMemory nm2 = make(sp2, lg2, cfg);
    nm2.boot();
    CHECK(nm2.arenas().size() > 1 && nm2.arenas()[1].base == 0x180000000ull, "the ladder starts at the front (%llx)", (unsigned long long)(nm2.arenas().size() > 1 ? nm2.arenas()[1].base : 0));
    // something big reserved above 4 GB (the runtime's heap): the game's blocks go after it, and so does the ladder
    SimSpace sp5;
    sp5.take(0x100000000ull, 0x1000000000ull);  // 64 GB
    sp5.take(0x1100010000ull, 0x10000);  // a gap of 64 KB after it, too small
    Logs lg5;
    NearMemory nm5 = make(sp5, lg5, cfg);
    nm5.boot();
    CHECK(nm5.arenas().size() > 1 && nm5.arenas()[1].base >= 0x1100020000ull, "the ladder starts after the reservation (%llx)", (unsigned long long)(nm5.arenas().size() > 1 ? nm5.arenas()[1].base : 0));
    CHECK(lg5.has("arena(s) of 128 MB set aside above 4 GB, from 00000011"), "said where it starts");
    // a slot taken by something else (the system's own allocation, a module): the next free spot up
    SimSpace sp3;
    sp3.take(0x1E0000000ull, 0x10000);
    Logs lg3;
    NearMemory nm3 = make(sp3, lg3, cfg);
    nm3.boot();
    CHECK(nm3.arenas().size() > 2 && nm3.arenas()[1].base == 0x100000000ull && nm3.arenas()[2].base == 0x1E8000000ull, "a taken slot: the next one (%llx)",
          (unsigned long long)(nm3.arenas().size() > 2 ? nm3.arenas()[2].base : 0));
    // an address space with a small top (a 32-bit process): nothing above 4 GB, no crash
    SimSpace sp4;
    sp4.lim.highest = 0xFFFEFFFF;
    Logs lg4;
    NearMemory nm4 = make(sp4, lg4, cfg);
    nm4.boot();
    CHECK(nm4.arenas().size() == 1, "32-bit space: the low arena only (%zu)", nm4.arenas().size());
    CHECK(lg4.has("no room for the arenas above 4 GB"), "said so");
}

// No free hole in the window at all: the line names everything a person needs.
static void test_no_room() {
    std::printf("== no free hole in the window\n");
    SimSpace sp;
    sp.fill(0x10000, 0x300000000ull, 128 * KB);
    Logs lg;
    Config cfg;
    NearMemory nm = make(sp, lg, cfg);
    CHECK(nm.alloc(kItem, 2112) == 0, "memory from nowhere");
    CHECK(lg.warnings() == 1, "one warning (%d)", lg.warnings());
    const std::string* w = lg.warning();
    CHECK(contains(w, "nothing free within 2 GB of 0000000152F5D230 for 2112 bytes (0 chunks)"), "the dev.21 prefix and the target: %s", w ? w->c_str() : "");
    CHECK(contains(w, "window 00000000D2F5D230 to 00000001D1F5D230") || contains(w, "window 00000000D3F5D230 to 00000001D1F5D230") || contains(w, "window 00000000D2"), "the window: %s", w ? w->c_str() : "");
    CHECK(contains(w, "regions above to the window's edge") && contains(w, "regions below to the window's edge"), "both sides walked to the edge: %s", w ? w->c_str() : "");
    CHECK(contains(w, "none inside the window that can hold a block") && contains(w, "the whole window is reserved or committed"), "why: %s", w ? w->c_str() : "");
    CHECK(contains(w, "no arena was set aside at boot"), "arenas: %s", w ? w->c_str() : "");
    CHECK(nm.last_scan().up.regions > 4096 && nm.last_scan().down.regions > 4096, "regions %u / %u", nm.last_scan().up.regions, nm.last_scan().down.regions);
    std::printf("   %s\n", w ? w->c_str() : "(none)");
    // the neighbourhood is not walked again for each definition, and not logged again
    const uint64_t q = sp.queries;
    CHECK(nm.alloc(kItem + 0x10000, 2112) == 0 && nm.alloc(kItem, 100) == 0, "still nothing");
    CHECK(sp.queries == q, "no second walk (%llu queries)", (unsigned long long)(sp.queries - q));
    CHECK(lg.warnings() == 1, "no second line (%d)", lg.warnings());
    CHECK(nm.refusals() == 2, "two refused without a walk (%llu)", (unsigned long long)nm.refusals());
    // another neighbourhood is walked
    CHECK(nm.alloc(kItem + 100 * MB, 2112) == 0 && lg.warnings() == 2, "another neighbourhood: its own line");
    // after a while it is looked at again: a hole has appeared
    sp.clock += 6'000'000;
    sp.open(kItem + 0x100000);
    const uintptr_t p = nm.alloc(kItem, 2112);
    check_alloc(sp, cfg, p, kItem, 2112, "after the hole opened");
}

static void test_too_small() {
    std::printf("== a hole too small\n");
    SimSpace sp;
    sp.fill(0x10000, 0x300000000ull, 128 * KB);
    const uintptr_t hole = (kItem + 0x20000000ull) & ~uintptr_t(0xFFFF);
    sp.punch(hole, 64 * KB);  // one free run of 64 KB, one granule
    Logs lg;
    Config cfg;
    NearMemory nm = make(sp, lg, cfg);
    // 100000 bytes need 128 KB (two granules)
    CHECK(nm.alloc(kItem, 100000) == 0, "memory from a run of 64 KB for 100000 bytes");
    const std::string* w = lg.warning();
    CHECK(contains(w, "the largest usable one 64 KB") && contains(w, "too small for the 128 KB this request needs"), "%s", w ? w->c_str() : "");
    std::printf("   %s\n", w ? w->c_str() : "(none)");
    // a request that fits in 64 KB uses the run
    const uintptr_t p = nm.alloc(kItem + 0x1000000, 2112);
    check_alloc(sp, cfg, p, kItem + 0x1000000, 2112, "a small request in a 64 KB run");
    CHECK(nm.arenas().size() == 1 && nm.arenas()[0].size == 64 * KB, "the arena is the run (%zu arenas)", nm.arenas().size());
}

static void test_budget() {
    std::printf("== the region budget\n");
    SimSpace sp;
    const uintptr_t hole = (kItem + 0x20000000ull) & ~uintptr_t(0xFFFF);
    for (uintptr_t a = 0xD3000000ull; a < 0x1D3000000ull; a += 128 * KB)
        if (a < hole || a >= hole + MB) sp.take(a, 128 * KB);
    Logs lg;
    Config cfg;
    cfg.scan_budget = 1000;
    NearMemory nm = make(sp, lg, cfg);
    CHECK(nm.alloc(kItem, 2112) == 0, "the budget ends the walk before the hole (4096 regions away)");
    const std::string* w = lg.warning();
    CHECK(contains(w, "stopped by the limit of 1000 regions at") && contains(w, "the window was not seen in full"), "%s", w ? w->c_str() : "");
    std::printf("   %s\n", w ? w->c_str() : "(none)");
    Logs lg2;
    NearMemory full = make(sp, lg2, Config{});
    const uintptr_t p = full.alloc(kItem, 2112);
    check_alloc(sp, Config{}, p, kItem, 2112, "the default budget");
    CHECK(p >= hole && p < hole + MB, "found the hole");
}

static void test_edges() {
    std::printf("== the top and the bottom of the address space\n");
    Config cfg;
    {
        // bottom: the target near 0x10000, the window starts at the lowest address
        SimSpace sp;
        sp.take(0x10000, 0x20000);
        sp.take(0x40000, 0x10000);
        Logs lg;
        NearMemory nm = make(sp, lg, cfg);
        const uintptr_t p = nm.alloc(0x18000, 2112);
        check_alloc(sp, cfg, p, 0x18000, 2112, "bottom");
        CHECK(p >= sp.lim.lowest, "not below the lowest address");
        CHECK(std::all_of(sp.asked.begin(), sp.asked.end(), [&](uintptr_t a) { return a >= sp.lim.lowest - 1 && a <= sp.lim.highest; }), "a query outside the address space");
        CHECK(nm.last_scan().lo == sp.lim.lowest, "window starts at the lowest address (%llx)", (unsigned long long)nm.last_scan().lo);
    }
    {
        // the bottom with nothing free but a hole far above
        SimSpace sp;
        sp.fill(0x10000, 0x90000000ull, 1 * MB);
        Logs lg;
        NearMemory nm = make(sp, lg, cfg);
        CHECK(nm.alloc(0x20000, 2112) == 0, "no room at the bottom");
        CHECK(nm.last_scan().down.regions == 1 && nm.last_scan().down.stop == NearMemory::Side::Edge, "one region below, then the edge");
        CHECK(contains(lg.warning(), "1 regions below to the window's edge"), "%s", lg.warning() ? lg.warning()->c_str() : "");
    }
    {
        // top: the target just under the top, the free space below it
        SimSpace sp;
        const uintptr_t target = 0x7FFFFFFE0000ull;
        sp.take(0x7FFFFFFD0000ull, 0x20000);
        sp.take(0x7FFFFFFB0000ull, 0x20000);
        Logs lg;
        NearMemory nm = make(sp, lg, cfg);
        const uintptr_t p = nm.alloc(target, 2112);
        check_alloc(sp, cfg, p, target, 2112, "top");
        CHECK(p + 2112 <= sp.lim.highest + 1, "not above the top");
        CHECK(std::all_of(sp.asked.begin(), sp.asked.end(), [&](uintptr_t a) { return a <= sp.lim.highest; }), "a query above the top of the address space");
        CHECK(nm.arenas().size() == 1, "one arena");
        // the top with no room: the failure text, no overflow
        SimSpace sp2;
        sp2.fill(0x7FFF00000000ull, 0x7FFFFFFF0000ull, 1 * MB);
        Logs lg2;
        NearMemory nm2 = make(sp2, lg2, cfg);
        CHECK(nm2.alloc(target, 2112) == 0, "no room at the top");
        CHECK(nm2.last_scan().up.stop == NearMemory::Side::Edge, "the upper side ends at the top");
        CHECK(sp2.queries < 100000, "a bounded walk (%llu)", (unsigned long long)sp2.queries);
        // a target above the address space (a bad pointer): no crash, no wrap
        const int warned = lg2.warnings();
        CHECK(nm2.alloc(0xFFFFFFFFFFFFF000ull, 2112) == 0 && lg2.warnings() == warned + 1, "a wild target: nothing, and said so");
    }
    {
        // a 32-bit sized space
        SimSpace sp;
        sp.lim.highest = 0xFFFEFFFF;
        sp.fill(0x10000, 0xF0000000, 1 * MB);
        Logs lg;
        NearMemory nm = make(sp, lg, cfg);
        const uintptr_t t = 0xE0000000;
        const uintptr_t p = nm.alloc(t, 4096);
        check_alloc(sp, cfg, p, t, 4096, "32-bit space");
        CHECK(p + 4096 <= 0xFFFF0000ull, "inside");
    }
}

static void test_nearest() {
    std::printf("== the nearer side first\n");
    SimSpace sp;
    const uintptr_t t = 0x200000000ull;
    sp.fill(0x100000000ull, 0x300000000ull, 256 * KB);
    const uintptr_t up = t + 100 * MB, down = t - 50 * MB;
    sp.open(up);
    sp.open(down);
    Logs lg;
    Config cfg;
    NearMemory nm = make(sp, lg, cfg);
    const uintptr_t p = nm.alloc(t, 2112);
    check_alloc(sp, cfg, p, t, 2112, "nearest");
    CHECK(p < t && t - p < 60 * MB, "the hole 50 MB below, not the one 100 MB above (%llx)", (unsigned long long)p);
    // the block is taken from the end of the run nearest the target
    CHECK(nm.arenas().size() == 1 && nm.arenas()[0].base + nm.arenas()[0].size <= t, "below the target");
}

static void test_arena_use() {
    std::printf("== chunks, arenas that run out, refusals\n");
    SimSpace sp;
    Logs lg;
    Config cfg;
    cfg.low_size = 512 * KB;  // two chunks
    cfg.ladder_span = 0;
    cfg.ladder_size = 512 * KB;
    NearMemory nm = make(sp, lg, cfg);
    nm.boot();
    CHECK(nm.arenas().size() == 2, "low arena + one (%zu)", nm.arenas().size());
    sp.fill(0x10000, 0x100000000ull, 1 * MB);  // the game fills the rest of the space
    // targets in reach of the low arena only; a request of nearly a chunk never shares
    const uintptr_t t = 0x60000000;
    for (int i = 0; i < 2; ++i) check_alloc(sp, cfg, nm.alloc(t, 0x40000 - 16), t, 0x40000 - 16, "chunk");
    CHECK(nm.alloc(t, 0x40000 - 16) == 0, "the low arena is full: no memory");
    CHECK(contains(lg.warning(), "2 arena(s), the nearest at 0000000078000000 is") && contains(lg.warning(), "full"), "arena state named: %s", lg.warning() ? lg.warning()->c_str() : "");
    // add(): a clone's spare room serves the next request in reach
    nm.add(0x6FF00000, 8192);
    const uintptr_t p = nm.alloc(0x6FF01000, 4000);
    CHECK(p >= 0x6FF00000 && p < 0x6FF02000, "the spare room (%llx)", (unsigned long long)p);
    // commit refused
    SimSpace sp2;
    sp2.fail_commit = true;
    Logs lg2;
    NearMemory nm2 = make(sp2, lg2, Config{});
    nm2.boot();
    CHECK(nm2.alloc(0x70001000, 1000) == 0, "the system refuses to commit");
    CHECK(contains(lg2.warning(), "refused to commit"), "%s", lg2.warning() ? lg2.warning()->c_str() : "");
    // reservations refused in runs that fit
    SimSpace sp3;
    sp3.fill(0x10000, 0x300000000ull, 128 * KB);
    sp3.open(kItem + 0x1000000);
    sp3.refuse_reserve = true;
    Logs lg3;
    NearMemory nm3 = make(sp3, lg3, Config{});
    CHECK(nm3.alloc(kItem, 2112) == 0, "reserve refused");
    CHECK(contains(lg3.warning(), "refused 1 reservation(s) in runs that fit"), "%s", lg3.warning() ? lg3.warning()->c_str() : "");
}

// A free run whose end nearest the target is refused: under Wine a query knows nothing of what Linux itself mapped there. Seen on
// a server with 113 mods: 384 MB free within reach, and no memory for the buffs because only that end was tried.
static void test_refused_end() {
    std::printf("== a free run whose near end is refused\n");
    const uintptr_t t = 0x784C5D63DA60;
    for (const bool above : {true, false}) {
        SimSpace sp;
        sp.lim.highest = 0x7FFFFFFEFFFF;
        const uintptr_t run = above ? 0x784C7BFF0000 : 0x784C30000000, size = 384 * MB;
        sp.fill(t - 3 * GB, run, 128 * KB);
        sp.fill(run + size, t + 3 * GB, 128 * KB);
        sp.hidden = {{run, run + 40 * MB}, {run + size - 40 * MB, run + size}};
        Logs lg;
        Config cfg;
        NearMemory nm = make(sp, lg, cfg);
        const uintptr_t p = nm.alloc(t, 804816);
        CHECK(p >= run + 40 * MB && p + 804816 <= run + size - 40 * MB, "a place further in serves it (%llx)", (unsigned long long)p);
        CHECK(lg.warnings() == 0, "%s", lg.warning() ? lg.warning()->c_str() : "");
        CHECK(sp.reserves <= 32, "a bounded number of tries: %llu", (unsigned long long)sp.reserves);
    }
}

// A scan that finds a chunk further off than 1 GB is optional when a chunk of 1-2 GB already serves: it is bounded.
static void test_optional() {
    std::printf("== an optional scan is bounded\n");
    SimSpace sp;
    Config cfg;
    Logs lg;
    NearMemory nm = make(sp, lg, cfg);
    nm.add(0x150000000ull, 4 * MB);            // a chunk 1.5 GB below the target
    sp.take(0x150000000ull, 4 * MB);
    sp.ours[0x150000000ull] = 4 * MB;
    sp.fill(0x100000000ull, 0x300000000ull, 128 * KB);
    const uintptr_t t = 0x1B0000000ull;        // 1.5 GB above the chunk
    const uint64_t q = sp.queries;
    const uintptr_t p = nm.alloc(t, 2112);
    CHECK(p >= 0x150000000ull && p < 0x150400000ull, "the far chunk serves it (%llx)", (unsigned long long)p);
    CHECK(sp.queries - q <= 2ull * cfg.optional_budget + 4, "the courtesy scan is bounded: %llu queries", (unsigned long long)(sp.queries - q));
    CHECK(lg.warnings() == 0, "no warning: a chunk served");
    const uint64_t q2 = sp.queries;
    nm.alloc(t + 0x100000, 2112);
    CHECK(sp.queries == q2, "and not repeated for the neighbourhood");
}

// Windows boot reservations must remain bit-for-bit identical before and after the Wine changes.
static void test_windows_unchanged() {
    std::printf("== Windows layouts: exact boot reservations unchanged\n");
    using Pairs = std::vector<std::pair<uintptr_t, uintptr_t>>;
    const auto snapshot = [](const NearMemory& nm) {
        Pairs out;
        for (const auto& a : nm.arenas()) out.emplace_back(a.base, a.size);
        return out;
    };
    const auto expect = [&](const Pairs& got, const Pairs& want, const char* label) {
        CHECK(got.size() == want.size(), "%s: arena count %zu != %zu", label, got.size(), want.size());
        for (size_t i = 0; i < std::min(got.size(), want.size()); ++i) {
            CHECK(got[i] == want[i], "%s[%zu]: (%llx, %llx) != (%llx, %llx)", label, i,
                  (unsigned long long)got[i].first, (unsigned long long)got[i].second,
                  (unsigned long long)want[i].first, (unsigned long long)want[i].second);
        }
    };
    const Config cfg;
    // 1. Default low front (0x20000000)
    {
        SimSpace sp;
        sp.front_hint = 0x20000000;
        sp.take(0x10000000, 0x2000000);
        Logs lg;
        NearMemory nm = make(sp, lg, cfg);
        nm.boot();
        Pairs want = {{0x78000000, 128 * MB}};
        for (uintptr_t i = 0; i < 7; ++i) want.emplace_back(0x100000000ull + i * cfg.ladder_stride, 128 * MB);
        expect(snapshot(nm), want, "windows default");
    }
    // 2. Native Windows 11 server front (0x2C838B70000): low arena + 7 high arenas + 16 MB pre-start spare
    {
        SimSpace sp;
        sp.front_hint = 0x2C838B70000ull;
        Logs lg;
        NearMemory nm = make(sp, lg, cfg);
        nm.boot();
        Pairs want = {{0x78000000, 128 * MB}};
        for (uintptr_t i = 0; i < 7; ++i) want.emplace_back(0x2C838B70000ull + i * cfg.ladder_stride, 128 * MB);
        want.emplace_back(0x2C838B70000ull - cfg.ladder_stride, 16 * MB);
        expect(snapshot(nm), want, "windows 11 high front");
    }
    // 3. 64 GB runtime reservation above 4 GB
    {
        SimSpace sp;
        sp.take(0x100000000ull, 0x1000000000ull);
        sp.take(0x1100010000ull, 0x10000);
        Logs lg;
        NearMemory nm = make(sp, lg, cfg);
        nm.boot();
        Pairs want = {{0x78000000, 128 * MB}};
        for (uintptr_t i = 0; i < 7; ++i) want.emplace_back(0x1100020000ull + i * cfg.ladder_stride, 128 * MB);
        expect(snapshot(nm), want, "windows 64 GB blocker");
    }
    // 4. 32-bit address space
    {
        SimSpace sp;
        sp.lim.highest = 0xFFFEFFFF;
        Logs lg;
        NearMemory nm = make(sp, lg, cfg);
        nm.boot();
        expect(snapshot(nm), Pairs{{0x78000000, 128 * MB}}, "windows 32-bit");
        CHECK(lg.warnings() == 0, "windows 32-bit: no warning");
    }
    // 5. Wine 11.0 (GE-Proton) server layout: bottom-up front at 0x0F530000, image/modules up to 0x1E1E00000.
    //    Must produce the exact same reservations before and after (low 0x70000000, 7 rungs from 0x1E1E00000,
    //    16 MB midpoint spare at 0x128F00000).
    {
        SimSpace sp;
        sp.front_hint = 0x0F530000;
        sp.take(0x78000000, 0x10000);
        sp.take(0x13F000000ull, 0x1E1E00000ull - 0x13F000000ull);
        Logs lg;
        NearMemory nm = make(sp, lg, cfg);
        nm.boot();
        Pairs want = {{0x70000000, 128 * MB}};
        for (uintptr_t i = 0; i < 7; ++i) want.emplace_back(0x1E1E00000ull + i * cfg.ladder_stride, 128 * MB);
        want.emplace_back(0x128F00000ull, 16 * MB);
        expect(snapshot(nm), want, "wine 11.0 server");
        CHECK(lg.warnings() == 0, "wine 11.0 server: no warning");
        const uint64_t q = sp.queries;
        const uintptr_t buff = nm.alloc(0x8BC4DA60ull, 804816);
        check_alloc(sp, cfg, buff, 0x8BC4DA60ull, 804816, "wine 11.0 server buff mirror");
        CHECK(buff >= 0x70000000ull && buff < 0x78000000ull, "served from low arena (%llx)", (unsigned long long)buff);
        CHECK(sp.queries == q, "wine 11.0 server: 0 scans");
    }
    // 6. Wine 11.0 (GE-Proton) client layout: bottom-up front at 0x094C0000, image/modules up to 0x1E2A50000,
    //    exact same boot reservations, and runtime 2 MB arena around 0x20000000000 serves small + 832 KB chunks.
    {
        SimSpace sp;
        sp.front_hint = 0x094C0000;
        sp.take(0x78000000, 0x10000);
        sp.take(0x13F000000ull, 0x1E2A50000ull - 0x13F000000ull);
        Logs lg;
        NearMemory nm = make(sp, lg, cfg);
        nm.boot();
        Pairs want = {{0x70000000, 128 * MB}};
        for (uintptr_t i = 0; i < 7; ++i) want.emplace_back(0x1E2A50000ull + i * cfg.ladder_stride, 128 * MB);
        want.emplace_back(0x129520000ull, 16 * MB);
        expect(snapshot(nm), want, "wine 11.0 client");
        CHECK(lg.warnings() == 0, "wine 11.0 client: no warning");
        check_alloc(sp, cfg, nm.alloc(0x2000924C6A0ull, 2112), 0x2000924C6A0ull, 2112, "wine 11.0 client small");
        check_alloc(sp, cfg, nm.alloc(0x2000183E850ull, 804816), 0x2000183E850ull, 804816, "wine 11.0 client buff mirror");
    }
}

// Measured Wine 9.0 dedicated server layout: small VirtualAlloc(NULL) returns 0x7FFFFFD00000 inside Wine's 31 MB top
// reserved area, while >= 64 MB falls through to Linux top-down mmap at 0x705A77FF0000. CoreCLR then reserves 16 GB
// (or 2.5 GB under a tight ulimit -v) and game pools + the 490 MB resource block + hidden native mappings fill the space.
static void test_wine_measured_boot() {
    std::printf("== Wine 9.0 measured layout: front at top, game data far below in top-down mmap\n");
    for (const uintptr_t clr_gc_size : {16 * GB, 5 * GB / 2}) {
        SimSpace sp;
        sp.wine_top_base = 0x7FFFFFD00000ull;
        sp.wine_top_end = 0x7FFFFFFF0000ull;
        sp.mmap_top = 0x705A77FF0000ull;
        sp.mmap_top_down = true;
        // Native Linux .so mappings sit just above mmap_top, leaving small gaps (1..32 MB) above the main frontier.
        sp.hidden.emplace_back(0x705A77FF0000ull, 0x705A89AA0000ull);
        sp.hidden.emplace_back(0x705A8BAA0000ull, 0x705A90C80000ull);
        sp.hidden.emplace_back(0x705A91000000ull, 0x705AA0000000ull);

        Logs lg;
        Config cfg;
        NearMemory nm = make(sp, lg, cfg);
        nm.boot();
        CHECK(sp.commits == 0, "Wine boot commits no pages");
        CHECK(lg.warnings() == 0, "Wine boot logs no warning (%s)", lg.warning() ? lg.warning()->c_str() : "");
        size_t near_mmap = 0;
        for (const auto& a : nm.arenas()) {
            if (a.base >= 0x705000000000ull && a.base < sp.mmap_top) ++near_mmap;
            CHECK(a.base < 0x7FFF00000000ull, "no useless spare near Wine top area (%llx)", (unsigned long long)a.base);
        }
        CHECK(near_mmap == 7, "7 downward boot arenas placed near Linux mmap frontier (%zu)", near_mmap);

        // Post-boot: CoreCLR GC region range, then Enshrouded server pools and 490 MB read-only resource block.
        sp.mmap_take(clr_gc_size);
        const uintptr_t attr_reg = sp.mmap_take(64 * MB);
        sp.mmap_take(128 * MB);
        sp.mmap_take(528 * MB);
        sp.mmap_take(256 * MB);
        sp.mmap_take(256 * MB);
        sp.mmap_take(188 * MB);
        const uintptr_t res_block = sp.mmap_take(490 * MB);
        const uintptr_t items = res_block + 0x06B3D630ull;
        const uintptr_t templates = res_block + 0x02F29A30ull;
        const uintptr_t buff_coll = res_block + 0x0004DA60ull;
        const uintptr_t world = sp.mmap_take(512 * MB);
        const uintptr_t impact = sp.mmap_take(256 * MB);
        // Simulate remaining fragmentation: everything around the game pools is taken (only 64 KB scraps left).
        sp.fill(impact - 2 * GB, sp.mmap_top, 4 * MB);

        const size_t boot_arenas = nm.arenas().size();
        // 113 mods' worth of small clones and lists (~1.3 MB across items, templates, world, attributes, impacts)
        for (int i = 0; i < 600; ++i) {
            const uintptr_t target = (i % 4 == 0) ? items : (i % 4 == 1) ? templates : (i % 4 == 2) ? world : (i % 8 == 3 ? attr_reg : impact);
            check_alloc(sp, cfg, nm.alloc(target, 2112), target, 2112, "113-mod small alloc");
        }
        // Then the 804,816-byte expanded buff table (832 KB) and its 101,000-byte lookup header (128 KB).
        const uint64_t q_buff = sp.queries;
        check_alloc(sp, cfg, nm.alloc(buff_coll, 804816), buff_coll, 804816, "804816-byte buff mirror");
        CHECK(sp.queries == q_buff, "804816-byte buff mirror served from boot arena with 0 scans (clr=%llu MB)",
              (unsigned long long)(clr_gc_size >> 20));
        check_alloc(sp, cfg, nm.alloc(buff_coll, 101000), buff_coll, 101000, "101000-byte buff header");
        CHECK(nm.arenas().size() == boot_arenas, "all allocations served from boot arenas without adding any (clr=%llu MB)",
              (unsigned long long)(clr_gc_size >> 20));
        CHECK(lg.warnings() == 0, "no warning after 113 mods + buff mirror (clr=%llu MB)",
              (unsigned long long)(clr_gc_size >> 20));
    }
}

// Fragmented Wine fallback (no boot arena in reach): hidden Linux mappings look MEM_FREE to VirtualQuery and fail
// reserve(); only one ~1.1 MB true hole and 64 KB alignment scraps remain. 113 mods' worth of small requests must
// spill into the 64 KB scraps and leave room in the big hole for the 804,816-byte buff table and its 101 KB header.
static void test_wine_big_reserve_scraps() {
    std::printf("== Wine fragmented fallback: small requests cannot starve the 832 KB buff table\n");
    SimSpace sp;
    const uintptr_t buff_coll = 0x7055C563DA60ull;
    const uintptr_t items = buff_coll + 0x06AF0000ull;
    const uintptr_t templates = buff_coll + 0x02EE0000ull;
    const uintptr_t fill_lo = (buff_coll - 3 * GB) & ~uintptr_t(0xFFFF);
    const uintptr_t fill_hi = (buff_coll + 3 * GB) & ~uintptr_t(0xFFFF);
    sp.fill(fill_lo, fill_hi, 4 * MB);

    // Hidden native Linux mappings (VirtualQuery reports MEM_FREE, VirtualAlloc refuses): matches measured server runs.
    for (const auto& [off, sz] : std::vector<std::pair<intptr_t, uintptr_t>>{
             {-0x50000000ll, 448 * MB}, {-0x20000000ll, 256 * MB}, {+0x28000000ll, 192 * MB},
             {-0x0A000000ll, 64 * MB},  {+0x0E000000ll, 64 * MB},  {+0x42000000ll, 64 * MB}}) {
        const uintptr_t base = static_cast<uintptr_t>(static_cast<intptr_t>(buff_coll & ~uintptr_t(0xFFFF)) + off);
        sp.punch_range(base, sz);
        sp.hidden.emplace_back(base, base + sz);
    }
    // One true 1152 KB (1.125 MB) hole nearest the data (outside all hidden ranges) and thirty 64 KB alignment scraps
    // further out ([-800 MB, -560 MB), also outside all hidden ranges).
    const uintptr_t big_hole = (buff_coll - 60 * MB) & ~uintptr_t(0xFFFF);
    sp.punch_range(big_hole, 1152 * KB);
    for (int i = 0; i < 30; ++i) {
        const uintptr_t scrap = (buff_coll - 800 * MB + static_cast<uintptr_t>(i) * 8 * MB) & ~uintptr_t(0xFFFF);
        sp.punch_range(scrap, 64 * KB);
    }

    Logs lg;
    Config cfg;
    NearMemory nm = make(sp, lg, cfg);
    // 113 mods' worth of small requests (~845 KB total across 400 allocations).
    for (int i = 0; i < 400; ++i) {
        const uintptr_t t = (i & 1) ? items : templates;
        check_alloc(sp, cfg, nm.alloc(t, 2112), t, 2112, "fragmented small alloc");
    }
    // The 804,816-byte buff mirror and its 101,000-byte header must still succeed from the preserved big hole.
    const uintptr_t mirror = nm.alloc(buff_coll, 804816);
    check_alloc(sp, cfg, mirror, buff_coll, 804816, "fragmented 804816-byte buff mirror");
    CHECK(mirror >= big_hole && mirror + 804816 <= big_hole + 1152 * KB, "buff mirror lands in the preserved 1.1 MB hole");
    check_alloc(sp, cfg, nm.alloc(buff_coll, 101000), buff_coll, 101000, "fragmented 101000-byte buff header");
    CHECK(lg.warnings() == 0, "no warning (%s)", lg.warning() ? lg.warning()->c_str() : "");
}

// Linux legacy_va_layout=1 under Wine: small allocations still land at Wine's 31 MB top area, while large ones grow
// bottom-up from 0x2AAAAAAA0000. The boot ladder must start upward from 0x2AAAAAAA0000, not top-down.
static void test_wine_legacy_va_layout() {
    std::printf("== Wine with legacy_va_layout=1: bottom-up mmap far below Wine's top area\n");
    SimSpace sp;
    sp.wine_top_base = 0x7FFFFFD00000ull;
    sp.wine_top_end = 0x7FFFFFFF0000ull;
    sp.mmap_top = 0x2AAAAAAA0000ull;
    sp.mmap_top_down = false;
    Logs lg;
    Config cfg;
    NearMemory nm = make(sp, lg, cfg);
    nm.boot();
    CHECK(lg.warnings() == 0, "legacy_va_layout boot: no warning");
    size_t high = 0;
    for (const auto& a : nm.arenas()) {
        if (a.base >= 0x2AAAAAAA0000ull && a.base < 0x2AB200000000ull) ++high;
    }
    CHECK(high == 7, "7 upward arenas placed at 0x2AAAAAAA0000 (%zu)", high);
    const uintptr_t res = sp.mmap_take(490 * MB);
    sp.fill(res, res + 4 * GB, 4 * MB);
    const uint64_t q = sp.queries;
    check_alloc(sp, cfg, nm.alloc(res + 0x4DA60, 804816), res + 0x4DA60, 804816, "legacy_va_layout buff mirror");
    CHECK(sp.queries == q, "served from boot arena with 0 scans");
}

// When boot cannot place any high arena near useful memory on a 64-bit space, log one plain warning and do not leave
// a bogus spare below the unplaceable top address.
static void test_wine_unplaceable_ladder_log() {
    std::printf("== unplaceable high ladder on 64-bit: one plain warning, no bogus spare\n");
    SimSpace sp;
    sp.wine_top_base = 0x7FFFFFD00000ull;
    sp.wine_top_end = 0x7FFFFFFF0000ull;
    sp.mmap_top = 0x705A77FF0000ull;
    sp.mmap_top_down = true;
    // Refuse all large probes and high reservations, while leaving a 32 MB hole at 0x7FFF1FD00000 (smaller than the
    // 64 MB probe, larger than a 16 MB spare) where old code used to place a useless spare.
    sp.hidden.emplace_back(0x100000000ull, 0x7FFF1F000000ull);
    sp.hidden.emplace_back(0x7FFF21000000ull, 0x7FFFFFD00000ull);
    Logs lg;
    Config cfg;
    NearMemory nm = make(sp, lg, cfg);
    nm.boot();
    size_t high = 0;
    for (const auto& a : nm.arenas())
        if (a.base >= cfg.ladder_floor) ++high;
    CHECK(high == 0, "no bogus spare placed above 4 GB (%zu)", high);
    CHECK(lg.warnings() == 1, "one plain warning logged at boot (%d)", lg.warnings());
    CHECK(contains(lg.warning(), "could not") || contains(lg.warning(), "no room"), "warning explains boot ladder failure: %s",
          lg.warning() ? lg.warning()->c_str() : "(none)");
}

// Review finding: keeping room in an arena for large blocks must never cause a small request to fail while that kept
// room is all that remains in reach. Small requests prefer scraps and farther chunks first so large blocks win while
// anything else exists, then fall back to the kept room without repeated scans until the arena is truly full.
static void test_kept_room_last_resort() {
    std::printf("== kept room last resort: small requests drain kept room without repeated scans before failing full\n");
    // 1. Default 128 MB boot arena (4 MB kept for large blocks) with nothing free in the window.
    {
        SimSpace sp;
        Logs lg;
        Config cfg;
        cfg.ladder_span = 0;  // keep only low arena in reach of 0x60000000
        NearMemory nm = make(sp, lg, cfg);
        nm.boot();
        sp.fill(0x10000, 0x100000000ull, 4 * MB);
        const uintptr_t t = 0x60000000;
        const size_t almost_chunk = cfg.chunk - 16;  // forces one fresh 256 KB chunk per call
        // Drain the 124 MB unreserved portion (496 chunks of 256 KB): 0 scans, 0 warnings.
        const uint64_t q0 = sp.queries;
        for (int i = 0; i < 496; ++i) check_alloc(sp, cfg, nm.alloc(t, almost_chunk), t, almost_chunk, "unreserved chunk");
        CHECK(sp.queries == q0, "draining unreserved 124 MB takes 0 queries (%llu)", (unsigned long long)(sp.queries - q0));
        CHECK(lg.warnings() == 0, "no warning in unreserved portion");

        // Now only the 4 MB kept room (16 chunks of 256 KB) remains, and nothing is free in the window.
        // First call scans once to confirm nothing else is free, then takes from kept room.
        check_alloc(sp, cfg, nm.alloc(t, almost_chunk), t, almost_chunk, "first kept-room chunk");
        CHECK(lg.warnings() == 0, "no warning when served from kept room");
        const uint64_t q_after_first = sp.queries;
        // Remaining 15 chunks drain the arena completely without scanning again.
        for (int i = 1; i < 16; ++i) check_alloc(sp, cfg, nm.alloc(t, almost_chunk), t, almost_chunk, "kept-room chunk");
        CHECK(sp.queries == q_after_first, "no repeated scans while draining kept room (%llu extra queries)",
              (unsigned long long)(sp.queries - q_after_first));
        CHECK(lg.warnings() == 0, "still no warning until arena is truly full");

        // Truly full: now a small request returns 0, logs once saying "full", and does not re-scan.
        CHECK(nm.alloc(t, 2112) == 0, "truly full arena returns 0");
        CHECK(sp.queries == q_after_first, "full failure reuses cached scan (%llu extra queries)",
              (unsigned long long)(sp.queries - q_after_first));
        CHECK(lg.warnings() == 1, "one warning once truly full (%d)", lg.warnings());
        CHECK(contains(lg.warning(), "full"), "failure text says full: %s", lg.warning() ? lg.warning()->c_str() : "(none)");
        CHECK(nm.alloc(t, 2112) == 0 && lg.warnings() == 1 && sp.queries == q_after_first,
              "subsequent failure in same neighbourhood is deduplicated without re-scanning");
    }

    // 2. Large requests still win as long as anything else is there: a free scrap is used before kept room.
    {
        SimSpace sp;
        Logs lg;
        Config cfg;
        cfg.low_size = 2 * MB;  // 1 MB unreserved + 1 MB kept
        cfg.ladder_span = 0;
        NearMemory nm = make(sp, lg, cfg);
        nm.boot();
        sp.fill(0x10000, 0x100000000ull, 4 * MB);
        const uintptr_t scrap = 0x62000000;
        sp.punch_range(scrap, 64 * KB);
        const uintptr_t t = 0x60000000;
        for (int i = 0; i < 4; ++i) check_alloc(sp, cfg, nm.alloc(t, cfg.chunk - 16), t, cfg.chunk - 16, "2 MB unreserved");
        // Next small request must take the 64 KB scrap, leaving the 1 MB kept room untouched for the 804,816 B buff mirror.
        const uintptr_t s = nm.alloc(t, 2112);
        check_alloc(sp, cfg, s, t, 2112, "small takes scrap before kept room");
        CHECK(s >= scrap && s < scrap + 64 * KB, "small landed in the 64 KB scrap (%llx)", (unsigned long long)s);
        const uintptr_t big = nm.alloc(t, 804816);
        check_alloc(sp, cfg, big, t, 804816, "large wins the preserved 1 MB kept room");
        CHECK(big >= 0x78000000 && big < 0x78000000 + 2 * MB, "large landed in the low arena's kept room (%llx)", (unsigned long long)big);
        CHECK(lg.warnings() == 0, "no warning");
    }

    // 3. Farther existing chunk (1..2 GB away) is preferred over eating a closer arena's kept room.
    {
        SimSpace sp;
        Logs lg;
        Config cfg;
        cfg.low_size = 2 * MB;  // at 0x78000000 (0.125 GB above target 0x70000000): 1 MB unreserved + 1 MB kept
        cfg.ladder_span = 0;
        NearMemory nm = make(sp, lg, cfg);
        nm.boot();
        const uintptr_t far_chunk = 0xD0000000ull;  // 1.5 GB above target 0x70000000 (> near_reach 1 GB, < reach)
        sp.take(far_chunk, 256 * KB);
        sp.ours[far_chunk] = 256 * KB;
        nm.add(far_chunk, 256 * KB);
        sp.fill(0x10000, 0x100000000ull, 4 * MB);
        const uintptr_t t = 0x70000000;
        for (int i = 0; i < 4; ++i) check_alloc(sp, cfg, nm.alloc(t, cfg.chunk - 16), t, cfg.chunk - 16, "drain closer unreserved");
        // Next small request must use the farther chunk instead of touching the closer arena's kept room.
        const uintptr_t s = nm.alloc(t, 2112);
        check_alloc(sp, cfg, s, t, 2112, "small uses farther chunk before kept room");
        CHECK(s >= far_chunk && s < far_chunk + 256 * KB, "small used farther chunk (%llx)", (unsigned long long)s);
        check_alloc(sp, cfg, nm.alloc(t, 804816), t, 804816, "large still fits in closer arena's kept room");
        CHECK(lg.warnings() == 0, "no warning");
    }

    // 4. New arena made by scan whose kept room is all that can satisfy a <= chunk request (e.g. 200 KB in a 1 MB hole).
    {
        SimSpace sp;
        Logs lg;
        Config cfg;
        const uintptr_t t = 0x200000000ull;
        sp.fill(t - 3 * GB, t + 3 * GB, 4 * MB);
        const uintptr_t hole = t + 100 * MB;
        sp.punch_range(hole, 1 * MB);  // large_reserve_of(1 MB) = 896 KB, unreserved = 128 KB < 200 KB
        NearMemory nm = make(sp, lg, cfg);
        const uintptr_t p = nm.alloc(t, 200000);
        check_alloc(sp, cfg, p, t, 200000, "200 KB from new 1 MB arena's kept room");
        CHECK(p >= hole && p + 200000 <= hole + 1 * MB, "served from the new 1 MB arena (%llx)", (unsigned long long)p);
        CHECK(lg.warnings() == 0, "no warning");
    }
}

int main() {
    std::setvbuf(stdout, nullptr, _IOLBF, 0);
    // every test twice: as Windows answers a query, and as Wine does
    for (const bool wine : {false, true}) {
        g_wine_pages = wine;
        std::printf("#### %s\n", wine ? "queries answered as Wine does (the queried page is the region's base)" : "queries answered as Windows does");
        test_issue_dense();
        test_issue_boot_ladder();
        test_buff_cold_start();
        test_wine();
        test_ladder();
        test_no_room();
        test_too_small();
        test_budget();
        test_edges();
        test_nearest();
        test_arena_use();
        test_refused_end();
        test_optional();
        test_windows_unchanged();
        test_wine_measured_boot();
        test_wine_big_reserve_scraps();
        test_wine_legacy_va_layout();
        test_wine_unplaceable_ladder_log();
        test_kept_room_last_resort();
    }
    std::printf("near-test: %d checks, %d failed\n", g_checks, g_fail);
    return g_fail ? 1 : 0;
}

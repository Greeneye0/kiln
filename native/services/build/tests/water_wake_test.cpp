// SPDX-License-Identifier: MIT
// Host tests of water_wake.h: the water simulation's set of failed wakes, emptied before it blocks itself (against a model
// of the game's maintenance step), and the lab-only counts.
#include <algorithm>
#include <cstdio>
#include <cstring>
#include <set>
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

// The game's hash set of chunk numbers, as its own insert and erase keep it. The world's set of failed wakes gets 256
// places when the world's water is made (S:0x8967c0 on 27410843) and then loses its allocator, so it never grows: the
// insert (C:0x8f32d0) refuses a new number once half the places are used, and that chunk's wake is simply not recorded.
// At most 128 failed wakes, which is why every lab run peaked at exactly 128.
struct ChunkSet {
    std::vector<uint64_t> bits;
    std::vector<uint32_t> numbers;
    uint64_t places = 0;
    uint32_t count = 0;
    explicit ChunkSet(uint64_t n) : bits(n / 64), numbers(n), places(n) {}
    static uint32_t hash(uint32_t k) {
        k = (k >> 16 ^ k) * 0x45d9f3bu;
        k = (k >> 16 ^ k) * 0x45d9f3bu;
        return k >> 16 ^ k;
    }
    bool used(uint64_t i) const { return bits[i >> 6] >> (i & 63) & 1; }
    uint64_t find(uint32_t k) const {
        if (!count) return places;  // the game looks only when it counts some
        for (uint64_t i = hash(k) & (places - 1); used(i); i = (i + 1) & (places - 1))
            if (numbers[i] == k) return i;
        return places;
    }
    bool insert(uint32_t k) {
        for (uint64_t i = hash(k) & (places - 1); used(i); i = (i + 1) & (places - 1))
            if (numbers[i] == k) return true;
        if (count >= places / 2) return false;  // no allocator to grow with: not recorded
        uint64_t i = hash(k) & (places - 1);
        while (used(i)) i = (i + 1) & (places - 1);
        bits[i >> 6] |= 1ull << (i & 63);
        numbers[i] = k;
        ++count;
        return true;
    }
    void erase(uint32_t k) {
        uint64_t hole = find(k);
        if (hole == places) return;
        for (uint64_t i = (hole + 1) & (places - 1); used(i); i = (i + 1) & (places - 1)) {
            const uint64_t home = hash(numbers[i]) & (places - 1);
            if (((i - home) & (places - 1)) >= ((i - hole) & (places - 1))) numbers[hole] = numbers[i], hole = i;
        }
        bits[hole >> 6] &= ~(1ull << (hole & 63));
        --count;
    }
};

// The maintenance step (C:0x11ab510 / S:0x9144c0) as it uses the two wake lists. A shared budget of wakes a step (6 split
// between the kinds of work waiting: 3 in the lab). First the retry: the failed set copied into a 100-entry array, or not
// at all over 100; each is tried until the budget is spent; one without a request leaves the set. Then, if the budget is
// not spent, up to 100 other requests (not in the set), tried from a point that turns each step; a failure goes into the
// set (when it has room). A wake fails while `failing(chunk)`; `attempts` counts every try, the game's own cost.
struct Step {
    std::set<uint32_t> requests;
    ChunkSet failed{256};
    std::set<uint32_t> awake;
    std::vector<uint8_t> sim = std::vector<uint8_t>(0x100);
    std::vector<uint8_t> world = std::vector<uint8_t>(0x1800);
    FailedSet f{0x40, 0x1308, 0x12d8, 0x12e0, 100};
    uint32_t budget = 3;
    uint64_t steps = 0, attempts = 0, most_attempts = 0;
    std::vector<uint64_t> woke_at;  // the step each chunk woke on, in order
    void publish() {  // the model's set, where the game keeps its own (a copied model has memory of its own)
        const auto w = reinterpret_cast<uintptr_t>(world.data());
        std::memcpy(sim.data() + 0x40, &w, sizeof w);
        const auto b = reinterpret_cast<uintptr_t>(failed.bits.data());
        std::memcpy(world.data() + 0x12d8, &b, sizeof b);
        std::memcpy(world.data() + 0x12e0, &failed.places, sizeof failed.places);
        std::memcpy(world.data() + 0x1308, &failed.count, sizeof failed.count);
    }
    void pull() { std::memcpy(&failed.count, world.data() + 0x1308, sizeof failed.count); }  // the bits are the model's own
    Released fix() {
        publish();
        const Released r = release_failed(sim.data(), f, plain);
        pull();
        return r;
    }
    template <class Failing>
    void run(Failing&& failing) {
        uint32_t woken = 0;
        uint64_t tried = 0;
        auto wake = [&](uint32_t c) {
            ++tried;
            if (failing(c)) return false;
            requests.erase(c), awake.insert(c), ++woken, woke_at.push_back(steps);
            return true;
        };
        if (failed.count && failed.count <= 100) {
            std::vector<uint32_t> retry;
            for (uint64_t i = 0; i < failed.places; ++i)
                if (failed.used(i)) retry.push_back(failed.numbers[i]);
            for (uint32_t c : retry) {
                if (!requests.count(c)) {
                    failed.erase(c);
                } else if (wake(c)) {
                    failed.erase(c);
                    if (woken >= budget) break;
                }
            }
        }
        if (woken < budget) {
            std::vector<uint32_t> others;
            for (uint32_t c : requests)
                if (others.size() < 100 && failed.find(c) == failed.places) others.push_back(c);
            for (size_t i = 0; i < others.size(); ++i) {
                const uint32_t c = others[(steps + i) % others.size()];
                if (wake(c)) {
                    if (woken >= budget) break;
                } else {
                    failed.insert(c);
                }
            }
        }
        attempts += tried;
        most_attempts = std::max(most_attempts, tried);
        ++steps;
    }
    void run(bool reloading) {
        run([reloading](uint32_t) { return reloading; });
    }
};

constexpr uint64_t kStepMs = 75;  // about 13 water steps a second, as in the lab (128 woken 3 a step in about 3.5 s)

// Kiln's Before-hook before every step, as water_wake.cpp calls it (the game's clock in steps of kStepMs).
struct Hook {
    bool on = true;
    int emptied = 0;
    Pace pace{};
    std::vector<Pace::Line> lines;
    void operator()(Step& g) {
        if (!on) return;
        g.publish();
        const Acted a = before_step(g.sim.data(), g.f, plain, 1000 + g.steps * kStepMs, pace);
        g.pull();
        if (a.r.what == Release::Emptied) ++emptied;
        if (a.line.say != Pace::Say::Nothing) lines.push_back(a.line);
    }
};

// `chunks` kept chunks ask to wake, the scene reloads for `reload` steps, then `after` more steps run.
Step reset_scene(uint32_t chunks, int reload, int after, bool with_fix, int* emptied = nullptr) {
    Step g;
    Hook hook;
    hook.on = with_fix;
    for (uint32_t i = 0; i < chunks; ++i) g.requests.insert(181 * 1280 + i * 7);
    for (int i = 0; i < reload + after; ++i) {
        hook(g);
        g.run(i < reload);
    }
    if (emptied) *emptied = hook.emptied;
    return g;
}

void test_release() {
    // the lab's case: 179 requests, the scene reloading for two steps
    const Step stuck = reset_scene(179, 2, 4000, false);
    check(stuck.failed.count == 128 && stuck.awake.size() == 51 && stuck.requests.size() == 128,
          "without the fix 128 chunks stay asleep for good (the set is full), the other 51 wake");
    Step late = stuck;  // a chunk that asks later is not in the set: it wakes as ever
    late.requests.insert(5);
    late.run(false);
    check(late.awake.count(5) == 1 && late.failed.count == 128, "without the fix another chunk still wakes, the stuck ones do not");
    int emptied = 0;
    const Step freed = reset_scene(179, 2, 80, true, &emptied);
    check(freed.awake.size() == 179 && freed.requests.empty() && freed.failed.count == 0, "with the fix all 179 wake within 80 steps");
    check(emptied == 1, "and the set is emptied once");
    int again = 0;
    const Step slow = reset_scene(1500, 40, 600, true, &again);  // 1,500 kept chunks, 40 steps of reload
    check(slow.awake.size() == 1500 && slow.requests.empty(), "a long reload: emptied again, then all 1,500 wake");
    check(again >= 2, "the long reload did fill the set again");
    check(slow.most_attempts <= 200, "never more than the game's own 100 retries and 100 others in a step");
    // at or under the limit nothing is written: the same run with and without the fix
    for (uint32_t n : {1u, 60u, 100u}) {
        int touched = 0;
        const Step a = reset_scene(n, 2, 10, false), b = reset_scene(n, 2, 10, true, &touched);
        check(touched == 0 && a.awake == b.awake && a.requests == b.requests && a.failed.bits == b.failed.bits &&
                  a.failed.numbers == b.failed.numbers && a.failed.count == b.failed.count,
              "100 or fewer: the same step for step as without the fix");
    }
    // a stuck set from before: one call frees it, and the requests stay
    Step old = stuck;
    const Released r = old.fix();
    check(r.what == Release::Emptied && r.count == 128 && old.failed.count == 0 && old.requests.size() == 128, "emptied: 128 counted, every request kept");
    bool clean = true;
    for (uint64_t b : old.failed.bits) clean = clean && b == 0;
    check(clean && old.failed.numbers == stuck.failed.numbers, "every bit cleared, the numbers left as the game leaves them");
    check(old.fix().what == Release::NotNeeded, "a second call has nothing to do");
    old.failed.insert(7), old.failed.insert(8);
    check(old.failed.count == 2 && old.failed.find(7) != old.failed.places, "the game's insert works on the emptied set");
}

// Wakes that keep failing: 300 chunks whose scene never leaves the reload list (or a full heap). The game alone parks 128 of
// them in the set for good and keeps trying the others; the fix must not turn that into an emptying every other step.
void test_thrash() {
    Step g;
    Hook hook;
    for (uint32_t i = 0; i < 300; ++i) g.requests.insert(1000 + i);
    const uint64_t steps = 90000 / kStepMs;  // a minute and a half
    for (uint64_t i = 0; i < steps; ++i) {
        hook(g);
        g.run(true);
    }
    std::printf("thrash: %d emptyings in 90 s, %llu tries in all, at most %llu in a step\n", hook.emptied,
                static_cast<unsigned long long>(g.attempts), static_cast<unsigned long long>(g.most_attempts));
    check(hook.emptied >= 80 && hook.emptied <= 91, "wakes that keep failing: the set is emptied about once a second, never more");
    check(g.most_attempts <= 200, "and a step never tries more than the game's own 100 retries and 100 others");
    Step alone;
    for (uint32_t i = 0; i < 300; ++i) alone.requests.insert(1000 + i);
    for (uint64_t i = 0; i < steps; ++i) alone.run(true);
    check(g.attempts <= alone.attempts + alone.attempts / 2, "in all, at most half again the tries the game makes alone");
    check(hook.lines.size() == 2 && hook.lines[0].say == Pace::Say::First && hook.lines[0].times == 1 &&
              hook.lines[1].say == Pace::Say::Again && hook.lines[1].times >= 55 && hook.lines[1].times <= 61,
          "a line for the first emptying, then one a minute with the count since");
    // The same 300 with 60 chunks among them that can wake (one in six, as the game's map mixes them). The game's normal
    // pass only ever looks at the first 100 requests outside the set, in the map's order, so with this many that keep
    // failing it never reaches some of the 60, with or without Kiln. The fix must wake at least as many of them as the game
    // alone, and not later. (Unpaced, emptying every other step, it woke fewer: 300 back in the way of the 60 each time.)
    auto mixed = [&](bool with_fix) {
        Step m;
        Hook h;
        h.on = with_fix;
        for (uint32_t i = 0; i < 360; ++i) m.requests.insert(1000 + i);
        for (uint64_t i = 0; i < steps; ++i) {
            h(m);
            m.run([](uint32_t c) { return c % 6 != 5; });
        }
        return m;
    };
    const Step mixed_alone = mixed(false), mixed_fix = mixed(true);
    auto last = [](const Step& m) { return m.woke_at.empty() ? 0 : m.woke_at.back(); };
    std::printf("thrash: of 60 that can wake beside 300 that cannot, %zu woke alone (the last on step %llu), %zu with the fix "
                "(step %llu)\n",
                mixed_alone.awake.size(), static_cast<unsigned long long>(last(mixed_alone)), mixed_fix.awake.size(),
                static_cast<unsigned long long>(last(mixed_fix)));
    check(mixed_fix.awake.size() >= mixed_alone.awake.size(), "the chunks that can wake: at least as many wake with the fix");
    check(last(mixed_fix) <= last(mixed_alone) + 4 || mixed_fix.awake.size() > mixed_alone.awake.size(), "and not later");
}

// The pace alone: the first emptying at once, then at most one a kGapMs; lines once, then at most one a kLineGapMs.
void test_pace() {
    Pace p;
    check(p.due(0) && p.due(123456), "never emptied: due at once");
    const Pace::Line first = p.emptied(5000, 128);
    check(first.say == Pace::Say::First && first.times == 1 && first.chunks == 128, "the first emptying is said");
    check(!p.due(5000) && !p.due(5000 + kGapMs - 1) && p.due(5000 + kGapMs), "then not again within kGapMs");
    check(p.emptied(6000, 120).say == Pace::Say::Nothing, "the second within a minute is not said");
    check(p.emptied(7000, 110).say == Pace::Say::Nothing, "nor the third");
    const Pace::Line again = p.emptied(5000 + kLineGapMs, 101);
    check(again.say == Pace::Say::Again && again.times == 3 && again.chunks == 331, "a minute on: one line, with the three since");
    check(p.emptied(5000 + kLineGapMs + kGapMs, 101).say == Pace::Say::Nothing && p.times == 5 && p.chunks == 560, "the totals");
    // a step that is not due reads nothing at all
    Step g;
    g.publish();
    Pace busy = p;
    int reads = 0;
    auto counting = [&](void* d, const void* s, size_t n) { return ++reads, plain(d, s, n); };
    const Acted none = before_step(g.sim.data(), g.f, counting, busy.last_ms + 1, busy);
    check(!none.looked && reads == 0 && busy.times == p.times, "not due: nothing read, nothing changed");
}

void test_release_refuses() {
    auto poke = [](Step& g, size_t at, auto v) { std::memcpy(g.world.data() + at, &v, sizeof v); };
    Step base = reset_scene(179, 2, 1, false);
    base.publish();
    const std::vector<uint64_t> before = base.failed.bits;
    auto refused = [&](const char* what, Release want, auto change) {
        Step g = base;
        g.publish();
        change(g);
        const std::vector<uint8_t> world = g.world;
        const Released r = release_failed(g.sim.data(), g.f, plain);
        check(r.what == want && g.world == world && g.failed.bits == before, what);
    };
    refused("a count that is not the bits': untouched", Release::Unexpected, [&](Step& g) { poke(g, 0x1308, 127u); });
    refused("places not a power of two: untouched", Release::Unexpected, [&](Step& g) { poke(g, 0x12e0, uint64_t{1000}); });
    refused("fewer places than twice the count: untouched", Release::Unexpected, [&](Step& g) { poke(g, 0x12e0, uint64_t{128}); });
    refused("absurdly many places: untouched", Release::Unexpected, [&](Step& g) { poke(g, 0x12e0, uint64_t{1} << 40); });
    refused("no bits: untouched", Release::Unexpected, [&](Step& g) { poke(g, 0x12d8, uint64_t{0}); });
    refused("a null world: nothing to do", Release::NotNeeded, [&](Step& g) { std::memset(g.sim.data() + 0x40, 0, 8); });
    refused("an unmapped field: nothing to do", Release::NotNeeded, [&](Step& g) { g.f.bits = -1; });
    refused("no limit: nothing to do", Release::NotNeeded, [&](Step& g) { g.f.limit = -1; });
    check(release_failed(nullptr, base.f, plain).what == Release::NotNeeded, "no simulation: nothing to do");
    check(release_failed(base.sim.data(), base.f, [](void*, const void*, size_t) { return false; }).what == Release::Unreadable, "unreadable memory is said");
    // bits that cannot be read: nothing was written
    Step g = base;
    g.publish();
    const void* bits = g.failed.bits.data();
    auto no_bits = [bits](void* d, const void* s, size_t n) { return s != bits && plain(d, s, n); };
    check(release_failed(g.sim.data(), g.f, no_bits).what == Release::Unreadable && g.failed.bits == before, "unreadable bits: untouched");
}
}  // namespace

int main() {
    test_release();
    test_thrash();
    test_pace();
    test_release_refuses();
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

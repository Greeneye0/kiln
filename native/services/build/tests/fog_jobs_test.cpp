// SPDX-License-Identifier: MIT
// Host test of kiln.build's fog job overflow core (fog_jobs.h, docs/re/build.md §19): no game, no Wine.
// A byte-level model of the fog VoxelWorld's job queue (FogJobPush on 27410447/27410843 and on the earlier builds,
// VoxelWorld::update's drain with its swap-remove) driven through the same templates fog_jobs.cpp runs: <= 16 jobs pass
// through untouched, 35 altars overflow and drain frame by frame with no job lost or doubled, the game's dedup applied
// to kept jobs, teardown and world stop, worlds kept apart, failure paths, and threads (run under TSan too). And the fog
// store watch (0.2.0-dev.33.17): when it looks at the store and what it says.
#include "../fog_jobs.h"

#include <algorithm>
#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <random>
#include <set>
#include <thread>
#include <tuple>
#include <vector>

using namespace kb::fogjobs;

namespace {

std::atomic<int> g_failures{0};
#define CHECK(cond)                                                                    \
    do {                                                                               \
        if (!(cond)) {                                                                 \
            std::fprintf(stderr, "%s:%d: CHECK failed: %s\n", __FILE__, __LINE__, #cond); \
            ++g_failures;                                                              \
        }                                                                              \
    } while (0)

// The production layout (every pinned build): queue at world + 0x1aa0, count +8, capacity +0x10, grow +0x18,
// allocator +0x20, 16 inline 0x48-byte jobs at +0x28; job max at +0x0c, ids at +0x28.
constexpr Layout kLayout{0x1aa0, 0x08, 0x10, 0x48, 0x0c, 0x28};
constexpr size_t kInline = 16;

enum class Codegen { Contained, Equal };  // 27410447/27410843; the earlier builds

// A model of one VoxelWorld's job queue, in the bytes the game uses.
struct Model {
    std::vector<uint8_t> mem;
    Codegen codegen;
    std::vector<Job> processed;  // jobs the "update" finished, in order

    explicit Model(Codegen c = Codegen::Contained) : mem(kLayout.jobs + 0x28 + kInline * kLayout.job_size, 0), codegen(c) {
        reset();
    }
    void reset() {
        std::fill(mem.begin(), mem.end(), uint8_t{0xcd});  // the stale padding the game never writes
        put64(0, reinterpret_cast<uint64_t>(inline_data()));
        put64(kLayout.count, 0);
        put64(kLayout.capacity, kInline);
        put64(0x18, 0);  // grow callback: set by the game, but resize sees allocator 0 and fails: modelled as "cannot grow"
        put64(0x20, 0);  // allocator: nullptr
        processed.clear();
    }
    uintptr_t world() const { return reinterpret_cast<uintptr_t>(mem.data()); }
    uint8_t* q() { return mem.data() + kLayout.jobs; }
    uint8_t* inline_data() { return q() + 0x28; }
    void put64(int64_t off, uint64_t v) { std::memcpy(q() + off, &v, 8); }
    uint64_t get64(int64_t off) const { uint64_t v; std::memcpy(&v, mem.data() + kLayout.jobs + off, 8); return v; }
    uint64_t count() const { return get64(kLayout.count); }
    uint8_t* entry(uint64_t i) { return reinterpret_cast<uint8_t*>(get64(0)) + i * kLayout.job_size; }

    Job job_at(uint64_t i) {
        Job j;
        int32_t mx[3];
        std::memcpy(j.min.data(), entry(i), 12);
        std::memcpy(mx, entry(i) + kLayout.job_max, 12);
        for (int a = 0; a < 3; ++a) j.size[a] = static_cast<int32_t>(static_cast<uint32_t>(mx[a]) - static_cast<uint32_t>(j.min[a]));
        std::memcpy(j.mask.data(), entry(i) + kLayout.job_mask, 32);
        return j;
    }

    // FogJobPush, as the disassembly reads (0x10f3830 / 0x85a7d0; 0x10f3670 on 27234833).
    void game_push(const Job& j) {
        uint64_t n = count();
        const auto jmax = max_of(j);
        if (codegen == Codegen::Contained) {
            for (uint64_t i = 0; i < n;) {
                const Job e = job_at(i);
                if (holds(j, e)) {
                    std::memmove(entry(i), entry(i + 1), (n - i - 1) * kLayout.job_size);
                    put64(kLayout.count, --n);
                } else {
                    ++i;
                }
            }
        } else {
            for (uint64_t i = 0; i < n; ++i) {
                const Job e = job_at(i);
                if (e.min == j.min && max_of(e) == jmax) {
                    std::memmove(entry(i), entry(i + 1), (n - i - 1) * kLayout.job_size);
                    put64(kLayout.count, --n);
                    break;
                }
            }
        }
        if (n + 1 > get64(kLayout.capacity)) return;  // grow fails (allocator nullptr): the job is dropped
        put64(kLayout.count, n + 1);
        uint8_t* e = entry(n);
        std::memcpy(e, j.min.data(), 12);
        std::memcpy(e + kLayout.job_max, jmax.data(), 12);
        for (int a = 0; a < 3; ++a) {
            const int32_t cur = static_cast<int32_t>((static_cast<uint32_t>(j.min[a]) - 12u) & ~7u);
            std::memcpy(e + 0x18 + 4 * a, &cur, 4);
        }
        std::memcpy(e + kLayout.job_mask, j.mask.data(), 32);
    }

    // VoxelWorld::update's drain: up to `budget` jobs finish this frame (10 ms in the game), each swapped with the last.
    void game_update(size_t budget) {
        uint64_t i = 0;
        while (budget && i < count()) {
            processed.push_back(job_at(i));
            const uint64_t n = count();
            if (i < n - 1) std::memcpy(entry(i), entry(n - 1), kLayout.job_size);
            put64(kLayout.count, n - 1);
            --budget;
        }
    }
};

bool read_mem(uintptr_t a, void* out, size_t n) {
    std::memcpy(out, reinterpret_cast<const void*>(a), n);
    return true;
}

// fog_jobs.cpp's on_push, over the model.
NoteResult hooked_push(Model& m, Store& s, const Job& j) {
    m.game_push(j);
    const Tail t = tail(kLayout, m.world(), j, read_mem);
    if (t == Tail::Unreadable) return {};
    return s.note(m.world(), j, t != Tail::Job);
}

// fog_jobs.cpp's on_update, over the model (Before: then the game's update runs).
RefillResult before_update(Model& m, Store& s, uint64_t* slots = nullptr) {
    if (s.pending() == 0) return {};
    const auto call = [&](uintptr_t w, const Job& j) {
        CHECK(w == m.world());
        m.game_push(j);
        return true;
    };
    return s.refill(m.world(), [&](const Job& j) { return try_push(kLayout, m.world(), j, read_mem, call, slots); });
}

Job box(int32_t x, int32_t y, int32_t z, int32_t sx, int32_t sy, int32_t sz, uint64_t ids = 0x1fe) {
    Job j;
    j.min = {x, y, z};
    j.size = {sx, sy, sz};
    j.mask = {ids, 0, 0, 0};
    return j;
}

// n Flame Altar zones, far apart (no box holds another).
std::vector<Job> altars(int n, uint64_t ids = 0x1fe) {
    std::vector<Job> v;
    for (int i = 0; i < n; ++i) v.push_back(box(i * 1000 - 9000, 40, (i % 7) * 900 - 3000, 160, 120, 160, ids));
    return v;
}

using Key = std::tuple<int32_t, int32_t, int32_t, int32_t, int32_t, int32_t, uint64_t>;
Key key(const Job& j) { return {j.min[0], j.min[1], j.min[2], j.size[0], j.size[1], j.size[2], j.mask[0]}; }

void test_layout_and_predicates() {
    CHECK(kLayout.valid());
    Layout bad = kLayout;
    bad.job_mask = 0x30;  // mask past the job
    CHECK(!bad.valid());
    bad = kLayout;
    bad.count = bad.capacity;
    CHECK(!bad.valid());
    bad = kLayout;
    bad.jobs = 0x1aa4;
    CHECK(!bad.valid());
    CHECK(!Layout{}.valid());

    const Job outer = box(0, 0, 0, 100, 100, 100);
    CHECK(holds(outer, outer));  // equal boxes: the game drops the queued one
    CHECK(holds(outer, box(10, 10, 10, 90, 90, 90)));
    CHECK(!holds(outer, box(10, 10, 10, 91, 90, 90)));
    CHECK(!holds(outer, box(-1, 0, 0, 10, 10, 10)));
    CHECK(holds(box(-500, -20, -500, 1000, 40, 1000), box(-10, -10, -10, 5, 5, 5)));
    // covers: the box held and every id too
    CHECK(covers(outer, box(10, 10, 10, 90, 90, 90, 0x1fe)));
    CHECK(covers(outer, box(10, 10, 10, 90, 90, 90, 0x0e)));
    CHECK(!covers(outer, box(10, 10, 10, 90, 90, 90, 0x201)));
    CHECK(!covers(outer, box(10, 10, 10, 91, 90, 90, 0x0e)));
    // 32-bit sums like the game's add (no UB on wrap)
    CHECK(add32(0x7fffffff, 1) == static_cast<int32_t>(0x80000000u));
    const Job wrap = box(0x7ffffff0, 0, 0, 0x20, 1, 1);
    CHECK(max_of(wrap)[0] == static_cast<int32_t>(0x80000010u));

    // entry_is: min, max and ids compared; cursor and padding ignored
    Model m;
    m.game_push(outer);
    CHECK(entry_is(m.entry(0), kLayout, outer));
    Job other = outer;
    other.mask[3] = 1;
    CHECK(!entry_is(m.entry(0), kLayout, other));
    other = outer;
    other.size[1] = 99;
    CHECK(!entry_is(m.entry(0), kLayout, other));
    CHECK(tail(kLayout, m.world(), outer, read_mem) == Tail::Job);
    CHECK(tail(kLayout, m.world(), other, read_mem) == Tail::Other);
    CHECK(tail(kLayout, m.world(), outer, [](uintptr_t, void*, size_t) { return false; }) == Tail::Unreadable);
    CHECK(tail(kLayout, 0, outer, read_mem) == Tail::Unreadable);
}

// <= 16 jobs: Kiln keeps nothing, and the game's bytes are exactly what they are without Kiln.
void test_passthrough(Codegen c) {
    Model hooked(c), plain(c);
    Store s;
    auto jobs = altars(16);
    for (const auto& j : jobs) {
        hooked_push(hooked, s, j);
        plain.game_push(j);
    }
    for (int f = 0; f < 5; ++f) {
        before_update(hooked, s);
        hooked.game_update(3);
        plain.game_update(3);
        // more zones over time, never 16 at once
        const Job extra = box(50000 + f * 500, 0, 0, 10, 10, 10);
        hooked_push(hooked, s, extra);
        plain.game_push(extra);
    }
    CHECK(s.pending() == 0);
    CHECK(s.worlds() == 0);
    CHECK(s.totals().kept == 0);
    CHECK(hooked.count() == plain.count());
    CHECK(std::memcmp(hooked.inline_data(), plain.inline_data(), kInline * kLayout.job_size) == 0);
    CHECK(hooked.processed.size() == plain.processed.size());
    for (size_t i = 0; i < hooked.processed.size(); ++i) CHECK(hooked.processed[i] == plain.processed[i]);
}

// 35 altars (Blue KR-J8C6), 21 (Sammy KR-CF53): the lift sync pushes every zone at once; every job runs exactly once.
void test_overflow(int altars_n, Codegen c, uint32_t seed) {
    Model m(c);
    Store s;
    const auto jobs = altars(altars_n);
    for (const auto& j : jobs) hooked_push(m, s, j);
    CHECK(m.count() == kInline);
    CHECK(s.pending() == static_cast<size_t>(altars_n - 16));
    CHECK(s.totals().kept == static_cast<uint64_t>(altars_n - 16));

    std::mt19937 rng(seed);
    bool announced = false, drained = false;
    size_t requeued = 0;
    int frames = 0;
    while ((m.count() || s.pending()) && frames < 10000) {
        uint64_t slots = 0;
        const RefillResult r = before_update(m, s, &slots);
        CHECK(!r.failed);
        if (r.announce) {
            CHECK(!announced);
            announced = true;
            CHECK(r.episode_kept == static_cast<size_t>(altars_n - 16));
            CHECK(slots == kInline);
        }
        if (r.drained) {
            CHECK(!drained);
            drained = true;
            CHECK(r.episode_requeued == static_cast<size_t>(altars_n - 16));
            CHECK(r.episode_kept == static_cast<size_t>(altars_n - 16));
        }
        requeued += r.requeued;
        CHECK(m.count() <= kInline);
        m.game_update(rng() % 4);  // 0..3 jobs finish in this frame's 10 ms
        ++frames;
    }
    CHECK(announced && drained);
    CHECK(requeued == static_cast<size_t>(altars_n - 16));
    CHECK(s.pending() == 0 && s.worlds() == 0);
    CHECK(m.processed.size() == jobs.size());
    std::multiset<Key> want, got;
    for (const auto& j : jobs) want.insert(key(j));
    for (const auto& j : m.processed) got.insert(key(j));
    CHECK(want == got);  // none lost, none doubled
    const Totals t = s.totals();
    CHECK(t.kept == t.requeued && t.lost == 0 && t.forgotten == 0);
}

// A frame with nothing finished keeps the kept jobs, in order.
void test_no_room_keeps_order() {
    Model m;
    Store s;
    const auto jobs = altars(20);
    for (const auto& j : jobs) hooked_push(m, s, j);
    for (int f = 0; f < 3; ++f) {
        const RefillResult r = before_update(m, s);
        CHECK(r.requeued == 0 && r.left == 4 && !r.failed);
    }
    const auto kept = s.snapshot(m.world());
    CHECK(kept.size() == 4);
    for (size_t i = 0; i < kept.size(); ++i) CHECK(kept[i] == jobs[16 + i]);
    m.game_update(2);
    const RefillResult r = before_update(m, s);
    CHECK(r.requeued == 2 && r.left == 2);
    CHECK(m.job_at(14) == jobs[16] && m.job_at(15) == jobs[17]);  // oldest kept first, into the last slots
}

// The game's dedup on kept jobs: a new box that holds a kept one replaces it.
void test_dedup() {
    {
        // a) kept A; B holds A and is dropped too: only B is kept
        Model m;
        Store s;
        for (const auto& j : altars(16)) hooked_push(m, s, j);
        const Job a = box(100000, 0, 0, 10, 10, 10), b = box(99990, -5, -5, 40, 40, 40);
        CHECK(hooked_push(m, s, a).kept);
        const NoteResult r = hooked_push(m, s, b);
        CHECK(r.kept && r.superseded == 1);
        const auto kept = s.snapshot(m.world());
        CHECK(kept.size() == 1 && kept[0] == b);
        CHECK(s.pending() == 1);
    }
    {
        // b) kept A; C holds A and the game queues it (a slot freed): A goes, nothing is kept
        Model m;
        Store s;
        for (const auto& j : altars(16)) hooked_push(m, s, j);
        const Job a = box(100000, 0, 0, 10, 10, 10), c = box(99000, -100, -100, 5000, 500, 500);
        hooked_push(m, s, a);
        m.game_update(1);
        const NoteResult r = hooked_push(m, s, c);
        CHECK(!r.kept && r.superseded == 1);
        CHECK(s.pending() == 0 && s.worlds() == 0);
    }
    {
        // c) the same box again (dropped again): one kept, the newer one (its ids)
        Model m;
        Store s;
        for (const auto& j : altars(16)) hooked_push(m, s, j);
        const Job a1 = box(100000, 0, 0, 10, 10, 10, 0x0e), a2 = box(100000, 0, 0, 10, 10, 10, 0x3e);
        hooked_push(m, s, a1);
        const NoteResult r = hooked_push(m, s, a2);
        CHECK(r.kept && r.superseded == 1);
        const auto kept = s.snapshot(m.world());
        CHECK(kept.size() == 1 && kept[0] == a2);
    }
    {
        // d) nested boxes kept small to large: only the largest stays; e) partial overlap: both stay
        Model m;
        Store s;
        for (const auto& j : altars(16)) hooked_push(m, s, j);
        hooked_push(m, s, box(100010, 10, 10, 5, 5, 5));
        hooked_push(m, s, box(100005, 5, 5, 20, 20, 20));
        hooked_push(m, s, box(100000, 0, 0, 40, 40, 40));
        CHECK(s.kept(m.world()) == 1);
        hooked_push(m, s, box(100030, 0, 0, 40, 40, 40));  // overlaps, holds neither
        CHECK(s.kept(m.world()) == 2);
        CHECK(s.totals().superseded == 2);
    }
    {
        // f) a kept job whose box holds queued jobs: the game's push drops those when it goes back, and it still counts
        //    as queued (it is the last job)
        Model m;
        Store s;
        auto jobs = altars(16);
        for (const auto& j : jobs) hooked_push(m, s, j);
        const Job big = box(-20000, -1000, -20000, 40000, 2000, 40000);  // holds every queued altar box
        CHECK(hooked_push(m, s, big).kept == false);  // Contained codegen: the game itself makes room and queues it
        CHECK(m.count() == 1 && m.job_at(0) == big);
    }
    {
        // g) the flame level rises while jobs are kept: the lift sync pushes every zone again with more ids; each box
        //    runs with the new ids last, and no stale kept job runs after its newer one
        Model m;
        Store s;
        const auto low = altars(35, 0x0e), high = altars(35, 0x3e);
        for (const auto& j : low) hooked_push(m, s, j);
        m.game_update(5);
        before_update(m, s);
        for (const auto& j : high) hooked_push(m, s, j);
        int frames = 0;
        while ((m.count() || s.pending()) && ++frames < 10000) {
            CHECK(!before_update(m, s).failed);
            m.game_update(2);
        }
        std::map<std::tuple<int32_t, int32_t, int32_t>, uint64_t> last;
        for (const auto& j : m.processed) last[{j.min[0], j.min[1], j.min[2]}] = j.mask[0];
        CHECK(last.size() == 35);
        for (const auto& [_, ids] : last) CHECK(ids == 0x3e);
        CHECK(s.pending() == 0);
    }
    for (const Codegen c : {Codegen::Contained, Codegen::Equal}) {
        // h) nested zones: kept K (dropped) holds a newer N the game queued into a freed slot, and K lacks some of N's
        //    ids. K's push, later, takes N out of the queue (Contained) although the game queued N after K: N is kept
        //    too and goes back after K, so N's ids still run.
        Model m(c);
        Store s;
        for (const auto& j : altars(16)) hooked_push(m, s, j);
        const Job k = box(100000, 0, 0, 1000, 500, 1000, 0x0e), n = box(100100, 10, 100, 100, 100, 100, 0x3e);
        CHECK(hooked_push(m, s, k).kept);
        m.game_update(2);
        const NoteResult r = hooked_push(m, s, n);
        CHECK(m.count() == 15 && m.job_at(14) == n);  // the game queued N
        CHECK(r.kept && r.shadowed && !r.lost && r.superseded == 0);
        const auto kept = s.snapshot(m.world());
        CHECK(kept.size() == 2 && kept[0] == k && kept[1] == n);
        // the next update: K goes back while N is still queued
        const RefillResult first = before_update(m, s);
        CHECK(!first.failed);
        if (c == Codegen::Contained) {
            CHECK(first.requeued == 2 && first.left == 0);  // K's push took N out; N went back after it
            CHECK(m.count() == 16 && m.job_at(14) == k && m.job_at(15) == n);
        } else {
            CHECK(first.requeued == 1 && first.left == 1);  // the equal-box push kept N; the queue is full again
        }
        int frames = 0;
        while ((m.count() || s.pending()) && ++frames < 10000) {
            CHECK(!before_update(m, s).failed);
            m.game_update(2);
        }
        CHECK(std::count(m.processed.begin(), m.processed.end(), k) == 1);
        CHECK(std::count(m.processed.begin(), m.processed.end(), n) >= 1);  // N's ids ran (K lacks 0x30)
        CHECK(s.pending() == 0 && s.worlds() == 0);
        const Totals t = s.totals();
        CHECK(t.kept == 2 && t.kept == t.requeued + t.superseded + t.forgotten);
    }
    {
        // i) not shadowed: a job no kept box holds, and one a kept job covers (box and ids: K's push does all it does,
        //    the lift sync's case, one mask per call)
        Model m;
        Store s;
        for (const auto& j : altars(16)) hooked_push(m, s, j);
        const Job k = box(100000, 0, 0, 1000, 500, 1000, 0x0e);
        CHECK(hooked_push(m, s, k).kept);
        m.game_update(3);
        const NoteResult free_job = hooked_push(m, s, box(200000, 0, 0, 10, 10, 10));
        CHECK(!free_job.kept && !free_job.shadowed);
        const Job covered = box(100500, 10, 500, 50, 50, 50, 0x0e);
        const NoteResult cov = hooked_push(m, s, covered);
        CHECK(!cov.kept && !cov.shadowed && m.job_at(m.count() - 1) == covered);
        CHECK(s.kept(m.world()) == 1 && s.totals().kept == 1);
    }
    {
        // j) a newer C the game queues holds the shadowed N but not K: N goes (C's push took N out of the queue, the
        //    game's dedup), and K shadows C in turn, kept after K. Then D, queued, holds K: every kept job goes, and
        //    the overflow refill announced is over without a refill (note says drained)
        Model m;
        Store s;
        for (const auto& j : altars(16)) hooked_push(m, s, j);
        const Job k = box(100000, 0, 0, 1000, 500, 1000, 0x0e), n = box(100100, 10, 100, 100, 100, 100, 0x3e);
        CHECK(hooked_push(m, s, k).kept);
        const RefillResult full = before_update(m, s);  // the queue is full: announced, K stays
        CHECK(full.announce && full.requeued == 0 && full.left == 1 && !full.failed);
        m.game_update(2);
        CHECK(hooked_push(m, s, n).shadowed);
        const Job c = box(100050, 0, 50, 300, 300, 300, 0x3e);
        const NoteResult rc = hooked_push(m, s, c);
        CHECK(rc.kept && rc.shadowed && rc.superseded == 1 && !rc.drained);
        CHECK(m.count() == 15 && m.job_at(14) == c);  // C's push took N out
        const auto kept = s.snapshot(m.world());
        CHECK(kept.size() == 2 && kept[0] == k && kept[1] == c);
        const Job d = box(99000, -100, -100, 3000, 1000, 3000, 0x3e);
        const NoteResult rd = hooked_push(m, s, d);
        CHECK(!rd.kept && !rd.shadowed && rd.superseded == 2);
        CHECK(rd.drained && rd.episode_kept == 3 && rd.episode_requeued == 0);
        CHECK(m.count() == 15 && m.job_at(14) == d);  // D's push took C out
        CHECK(s.pending() == 0 && s.worlds() == 0);
        const Totals t = s.totals();
        CHECK(t.kept == 3 && t.superseded == 3 && t.requeued == 0);
        // never announced: superseding the last kept job closes nothing
        Store s2;
        Model m2;
        for (const auto& j : altars(16)) hooked_push(m2, s2, j);
        CHECK(hooked_push(m2, s2, k).kept);
        m2.game_update(1);
        const NoteResult quiet = hooked_push(m2, s2, d);
        CHECK(!quiet.kept && quiet.superseded == 1 && !quiet.drained && s2.worlds() == 0);
    }
}

// Random nested and overlapping zones while the flame level rises (a newer mask holds every older one, as the lift sync
// gives). Each episode: every zone pushed once (the queue overflows), then a few rounds that push some zones again with
// the level maybe higher, frames in between, then the queue drains. Every job the game was given runs, or a job that
// covers it (box and ids) runs, no earlier than the frame it was pushed in; a newer kept box never holds an older one (so
// one kept job per box at most); no push back fails. Few zones are pushed twice, so a job lost is seldom covered later.
void test_nested_fuzz(Codegen c, uint32_t seed) {
    std::mt19937 rng(seed);
    const auto pick = [&](int lo, int hi) { return std::uniform_int_distribution<int>(lo, hi)(rng); };
    size_t shadowed = 0;
    for (int episode = 0; episode < 40; ++episode) {
        std::vector<Job> zones;
        for (int i = 0; i < 40; ++i)
            zones.push_back(box(pick(0, 99), pick(0, 24), pick(0, 99), pick(1, 60), pick(1, 30), pick(1, 60), 0));
        Model m(c);
        Store s;
        std::vector<std::pair<Job, int>> pushed;  // every job the game pushed, and the frame it did
        std::vector<int> ran_at;                  // the frame of each m.processed entry
        int frame = 0;
        const auto step = [&](size_t budget) {
            CHECK(!before_update(m, s).failed);
            m.game_update(budget);
            ran_at.resize(m.processed.size(), frame);
            ++frame;
        };
        uint64_t ids = 1;
        for (int round = 0; round < 8; ++round) {
            if (round && pick(0, 1)) ids |= uint64_t{1} << pick(0, 63);  // the flame level rises
            for (Job z : zones) {
                if (round && pick(0, 3)) continue;  // round 0: every zone; then a new zone or flag pushes some
                z.mask[0] = ids;
                const NoteResult r = hooked_push(m, s, z);
                CHECK(!r.lost);
                shadowed += r.shadowed;
                pushed.emplace_back(z, frame);
            }
            const auto kept = s.snapshot(m.world());
            for (size_t a = 0; a < kept.size(); ++a)
                for (size_t b = a + 1; b < kept.size(); ++b) CHECK(!holds(kept[b], kept[a]));
            for (int f = pick(1, 3); f > 0; --f) step(static_cast<size_t>(pick(0, 3)));
        }
        for (int f = 0; (m.count() || s.pending()) && f < 10000; ++f) step(3);
        CHECK(m.count() == 0 && s.pending() == 0 && s.worlds() == 0);
        size_t missed = 0;
        for (const auto& [j, at] : pushed) {
            bool ran = false;
            for (auto p = static_cast<size_t>(std::lower_bound(ran_at.begin(), ran_at.end(), at) - ran_at.begin());
                 p < m.processed.size() && !ran; ++p)
                ran = covers(m.processed[p], j);
            missed += !ran;
        }
        CHECK(missed == 0);
        const Totals t = s.totals();
        CHECK(t.kept > 0 && t.lost == 0 && t.forgotten == 0 && t.kept == t.requeued + t.superseded);
    }
    CHECK(shadowed > 0);  // the case the episodes are for came up
}

// Teardown: a destroyed world's kept jobs never reach a later world at the same address; world stop clears all.
void test_teardown() {
    Model m;
    Store s;
    for (const auto& j : altars(35)) hooked_push(m, s, j);
    CHECK(s.pending() == 19);
    CHECK(s.forget(m.world()) == 19);
    CHECK(s.pending() == 0 && s.worlds() == 0 && s.totals().forgotten == 19);
    m.reset();  // a new VoxelWorld at the same address
    CHECK(before_update(m, s).requeued == 0);
    CHECK(m.count() == 0);
    CHECK(s.forget(m.world()) == 0);  // nothing kept: fine

    Model a, b;
    for (const auto& j : altars(20)) hooked_push(a, s, j);
    for (const auto& j : altars(30)) hooked_push(b, s, j);
    CHECK(s.pending() == 4 + 14);
    CHECK(s.clear() == 18);
    CHECK(s.pending() == 0 && s.worlds() == 0);
    CHECK(before_update(a, s).requeued == 0 && before_update(b, s).requeued == 0);
}

// Two worlds (two hosted sessions' fog worlds, or fog and solid): kept jobs go back only to their own queue.
void test_isolation() {
    Model a, b;
    Store s;
    const auto ja = altars(25), jb = altars(40, 0x7e);
    for (const auto& j : ja) hooked_push(a, s, j);
    for (const auto& j : jb) hooked_push(b, s, j);
    CHECK(s.kept(a.world()) == 9 && s.kept(b.world()) == 24);
    int frames = 0;
    while ((a.count() || b.count() || s.pending()) && ++frames < 10000) {
        before_update(a, s);
        a.game_update(3);
        before_update(b, s);
        b.game_update(1);
    }
    std::multiset<Key> wa, ga, wb, gb;
    for (const auto& j : ja) wa.insert(key(j));
    for (const auto& j : a.processed) ga.insert(key(j));
    for (const auto& j : jb) wb.insert(key(j));
    for (const auto& j : b.processed) gb.insert(key(j));
    CHECK(wa == ga && wb == gb);
}

void test_failures() {
    {
        // the call fails: Failed, the job stays first
        Model m;
        Store s;
        for (const auto& j : altars(18)) hooked_push(m, s, j);
        m.game_update(4);
        const auto fail_call = [](uintptr_t, const Job&) { return false; };
        const RefillResult r =
            s.refill(m.world(), [&](const Job& j) { return try_push(kLayout, m.world(), j, read_mem, fail_call); });
        CHECK(r.failed && r.requeued == 0 && r.left == 2);
    }
    {
        // the call "succeeds" but queues nothing although a slot was free: not the push sigdb described -> Failed
        Model m;
        Store s;
        for (const auto& j : altars(18)) hooked_push(m, s, j);
        m.game_update(4);
        const auto noop_call = [](uintptr_t, const Job&) { return true; };
        const RefillResult r =
            s.refill(m.world(), [&](const Job& j) { return try_push(kLayout, m.world(), j, read_mem, noop_call); });
        CHECK(r.failed && r.requeued == 0);
        CHECK(s.kept(m.world()) == 2);
    }
    {
        // an unreadable queue: the push is not noted; a refill fails without calling the game
        Model m;
        for (const auto& j : altars(16)) m.game_push(j);
        const auto unreadable = [](uintptr_t, void*, size_t) { return false; };
        const Job j = box(100000, 0, 0, 1, 1, 1);
        m.game_push(j);
        CHECK(tail(kLayout, m.world(), j, unreadable) == Tail::Unreadable);
        bool called = false;
        const auto call = [&](uintptr_t, const Job&) { return called = true; };
        CHECK(try_push(kLayout, m.world(), j, unreadable, call) == Push::Failed && !called);
        // a header that is not a queue (count past capacity)
        m.put64(kLayout.count, 99);
        CHECK(tail(kLayout, m.world(), j, read_mem) == Tail::Unreadable);
    }
    {
        // the per-world bound: a runaway caller loses jobs past it, as the game would have
        Model m;
        Store s(4);
        for (const auto& j : altars(16)) hooked_push(m, s, j);
        int lost = 0;
        for (const auto& j : altars(6)) {
            Job far = j;
            far.min[1] += 100000;
            if (hooked_push(m, s, far).lost) ++lost;
        }
        CHECK(lost == 2 && s.kept(m.world()) == 4 && s.totals().lost == 2);
    }
}

// Threads: each steps its own world (push, update, destroy and recreate), one more clears (world stop) and reads.
void test_threads() {
    Store s;
    constexpr int kThreads = 6;
    std::atomic<int> done{0};
    std::vector<std::thread> ts;
    for (int t = 0; t < kThreads; ++t) {
        ts.emplace_back([&, t] {
            Model m(t % 2 ? Codegen::Equal : Codegen::Contained);
            std::mt19937 rng(1234 + t);
            for (int round = 0; round < 60; ++round) {
                for (const auto& j : altars(16 + static_cast<int>(rng() % 30))) hooked_push(m, s, j);
                for (int f = 0; f < 40; ++f) {
                    const RefillResult r = before_update(m, s);
                    CHECK(!r.failed);
                    m.game_update(rng() % 5);
                }
                if (round % 3 == 0) {
                    s.forget(m.world());
                    m.reset();
                }
            }
            s.forget(m.world());
            done.fetch_add(1);
        });
    }
    std::thread closer([&] {
        while (done.load() < kThreads) {
            s.clear();
            (void)s.pending();
            (void)s.totals();
            (void)s.worlds();
            std::this_thread::yield();
        }
    });
    for (auto& t : ts) t.join();
    closer.join();
    CHECK(s.pending() == 0);
    CHECK(s.worlds() == 0);
    const Totals t = s.totals();
    CHECK(t.kept == t.requeued + t.superseded + t.forgotten);
}

}  // namespace

// The fog store watch (fog_jobs.h StoreWatch, 0.2.0-dev.33.17): when it looks and what it says.
StoreUse use(uint64_t used_kib, uint32_t allocations = 100, uint64_t capacity_kib = 20480) {
    StoreUse u;
    u.used = used_kib << 10;
    u.peak = u.used;
    u.capacity = capacity_kib << 10;
    u.allocations = allocations;
    return u;
}

void test_store_watch() {
    using Line = StoreSay::Line;
    CHECK(use(0).percent() == 0 && use(10240).percent() == 50 && use(18431).percent() == 89 && use(18432).percent() == 90);
    CHECK(StoreUse{}.percent() == 0 && !StoreUse{}.high());
    CHECK(!use(18431).high() && use(18432).high() && use(20480).high());
    StoreUse over = use(20480);
    over.used = over.capacity * 20;  // a nonsense read never overflows the percent
    CHECK(over.percent() == 999);

    StoreWatch w;
    // idle: no look
    CHECK(!w.due(false, 0, 0) && !w.due(false, 100000, 0));
    // the lift pushes 3 jobs: a look at the start, no line
    CHECK(w.due(true, 1000, 3));
    StoreSay s = w.see(true, 1000, use(4000), 3);
    CHECK(s.line == Line::None && !s.warn_high && !s.warn_fallback && w.busy());
    // while jobs run: a look a second at most, or at a further push
    CHECK(!w.due(true, 1500, 3) && w.due(true, 1500, 4) && w.due(true, 2000, 3));
    s = w.see(true, 2000, use(5000), 5);
    CHECK(s.line == Line::None);
    // a minute in, with the numbers moved: a running line with the jobs so far
    CHECK(w.due(true, 61000, 5));
    s = w.see(true, 61000, use(9000), 5);
    CHECK(s.line == Line::Running && !s.quiet && s.jobs == 5);
    // a minute later, nothing moved (jobs waiting for terrain): no line
    s = w.see(true, 121000, use(9000), 5);
    CHECK(s.line == Line::None);
    // 90%: the warning once
    s = w.see(true, 122000, use(18500), 5);
    CHECK(s.warn_high && s.line == Line::None);
    s = w.see(true, 123000, use(19000), 6);
    CHECK(!s.warn_high);
    // drained: the line at the first look after the jobs end, with the lift's jobs
    CHECK(w.due(false, 123010, 6));
    s = w.see(false, 123010, use(19000, 200), 6);
    CHECK(s.line == Line::Drained && !s.warn_high && !w.busy() && s.jobs == 6);
    CHECK(!w.due(false, 500000, 6));
    // a lift whose 2 jobs all ran between two looks (a live zone change): its own drained line
    CHECK(w.due(false, 510000, 8));
    s = w.see(false, 510000, use(19100), 8);
    CHECK(s.line == Line::Drained && s.jobs == 2 && !w.busy());
    CHECK(!w.due(false, 520000, 8));
    // a fallback allocation: the warning once
    w.see(true, 600000, use(19000), 9);
    StoreUse fb = use(19500);
    fb.fallback_allocations = 2;
    fb.fallback = 640 << 10;
    s = w.see(true, 601000, fb, 9);
    CHECK(s.warn_fallback);
    s = w.see(false, 601010, fb, 9);
    CHECK(s.line == Line::Drained && !s.warn_fallback && s.jobs == 1);
    // another fog world: idle again, its own warnings; its first push may come before forget() (the count runs on)
    w.forget();
    CHECK(!w.busy() && !w.due(false, 700000, 9));
    w.see(true, 700000, use(100), 10);
    s = w.see(true, 701000, use(19000), 12);
    CHECK(s.warn_high);
    s = w.see(false, 701010, fb, 12);
    CHECK(s.line == Line::Drained && s.warn_fallback && s.jobs == 3);
    // Kiln's kept jobs drain without a push of the game's: a line with 0 jobs
    w.see(true, 800000, use(19000), 12);
    s = w.see(false, 800010, use(19001), 12);
    CHECK(s.line == Line::Drained && s.jobs == 0);

    // an arena Kiln grows (fogStoreDynamic): no 90% warning; a fallback allocation still warns
    StoreWatch grows;
    StoreUse g = use(19500);
    g.grows = true;
    grows.see(true, 1000, use(100), 1);
    s = grows.see(true, 2000, g, 1);
    CHECK(!s.warn_high);
    g.fallback_allocations = 1;
    s = grows.see(true, 3000, g, 1);
    CHECK(!s.warn_high && s.warn_fallback);
    // the same numbers where it cannot grow: the warning
    s = grows.see(true, 4000, use(19500), 1);
    CHECK(s.warn_high);

    // the info lines a process: kLinesLogged, then debug level
    StoreWatch many;
    uint32_t loud = 0, quiet = 0;
    for (uint32_t i = 0; i < StoreWatch::kLinesLogged + 10; ++i) {
        many.see(true, i * 10ull, use(i), i + 1);
        const StoreSay d = many.see(false, i * 10ull + 5, use(i + 1), i + 1);
        CHECK(d.line == Line::Drained && d.jobs == 1);
        (d.quiet ? quiet : loud)++;
    }
    CHECK(loud == StoreWatch::kLinesLogged && quiet == 10);
}

int main() {
    test_store_watch();
    test_layout_and_predicates();
    test_passthrough(Codegen::Contained);
    test_passthrough(Codegen::Equal);
    for (uint32_t seed : {1u, 2u, 3u}) {
        test_overflow(35, Codegen::Contained, seed);  // Blue KR-J8C6
        test_overflow(21, Codegen::Contained, seed);  // Sammy KR-CF53
        test_overflow(35, Codegen::Equal, seed);      // the earlier builds' push
        test_overflow(64, Codegen::Contained, seed);
    }
    test_no_room_keeps_order();
    test_dedup();
    for (uint32_t seed : {1u, 2u, 3u, 4u}) {
        test_nested_fuzz(Codegen::Contained, seed);
        test_nested_fuzz(Codegen::Equal, seed);
    }
    test_teardown();
    test_isolation();
    test_failures();
    test_threads();
    if (const int n = g_failures.load()) {
        std::fprintf(stderr, "fog_jobs_test: %d check(s) failed\n", n);
        return 1;
    }
    std::printf("fog_jobs_test: all checks passed\n");
    return 0;
}

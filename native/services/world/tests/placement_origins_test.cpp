// SPDX-License-Identifier: MIT
#include "../placement_origins_scan.h"
#include "placement_origins_fixture.h"

#include <array>
#include <cassert>
#include <cstdio>

namespace {
using kw::placement::Answer;
using kw::placement::Layout;
using kw::placement::Timer;
using kw::placement::scan;

template<class T, size_t N>
void put(std::array<unsigned char, N>& out, size_t at, T value) {
    assert(at + sizeof(value) <= N);
    std::memcpy(out.data() + at, &value, sizeof value);
}

template<class T, size_t N>
uintptr_t address(std::array<T, N>& bytes) {
    return reinterpret_cast<uintptr_t>(bytes.data());
}

struct World {
    Layout layout{0, 0, 8, 16, 24, 32, 16, 24, 32, 48, 128, 64, 7, 56};
    std::array<unsigned char, 40> map{};
    std::array<uint64_t, 2> occupied{};
    std::array<uint32_t, 128> keys{};
    std::array<uintptr_t, 128> slots{};
    std::array<unsigned char, 256> with{}, without{};
    std::array<unsigned char, 168> chunk{};
    std::array<std::array<unsigned char, 64>, 3> records{};

    World() {
        put<uint64_t>(map, 0, 128);
        put<uintptr_t>(map, 8, address(occupied));
        put<uintptr_t>(map, 16, address(keys));
        put<uintptr_t>(map, 24, address(slots));
        put<uint32_t>(map, 32, 3);
        put<uint64_t>(with, 0, 1u << layout.index);
        put<uint16_t>(with, layout.column_stride + layout.index * 2, layout.runtime_size);
        put<uint16_t>(with, layout.column_offset + layout.index * 2, 0);
        row(2, 0, 4001, true);
        row(5, 1, 4002, true);
        row(73, 2, 4022, false);
        position(0, 10, 4, -10);
        position(1, 20, 3, -10);
    }

    void row(size_t slot, size_t n, uint32_t id, bool transform) {
        occupied[slot >> 6] |= uint64_t{1} << (slot & 63);
        keys[slot] = id;
        slots[slot] = address(records[n]);
        put<uint32_t>(records[n], layout.entity_id, id);
        put<uintptr_t>(records[n], layout.entity_layout, transform ? address(with) : address(without));
        put<uintptr_t>(records[n], layout.entity_storage, address(chunk));
        put<uint32_t>(records[n], layout.entity_row, static_cast<uint32_t>(n));
    }

    void position(size_t row, int64_t x, int64_t y, int64_t z) {
        const size_t i = row * layout.runtime_size;
        constexpr int64_t units = int64_t{1} << 32;
        put<int64_t>(chunk, i, x * units);
        put<int64_t>(chunk, i + 8, y * units);
        put<int64_t>(chunk, i + 16, z * units);
    }

    Answer run() {
        return scan(address(map), layout, KilnVec3{10, 4.35, -10}, KilnVec3{0.9, 1.35, 1.7}, Timer::now() + std::chrono::seconds(1));
    }
};
}

// A deadline clock that advances one tick per reading: deadline K expires at the K-th check.
struct CountingClock {
    using rep = int64_t;
    using period = std::nano;
    using duration = std::chrono::nanoseconds;
    using time_point = std::chrono::time_point<CountingClock>;
    static constexpr bool is_steady = true;
    static inline int64_t ticks = 0;
    static time_point now() { return time_point(duration(++ticks)); }
};

const KilnVec3 kCenter{10, 4.35, -10}, kHalf{0.9, 1.35, 1.7};

Answer run_big(origin_fixture::BigWorld& world) {
    return scan(world.world(), world.layout, kCenter, kHalf, Timer::now() + std::chrono::seconds(30));
}

// The dedicated 27054986 lab held 22,498 entities right after a bot joined; the old 16,384 bound refused them all.
void large_worlds() {
    for (const uint32_t entities : {16385u, 22498u, 40000u, kw::placement::kMaxRecords}) {
        origin_fixture::BigWorld world(entities);
        auto clear = run_big(world);
        assert(clear.status == KILN_WORLD_ORIGIN_CLEAR && clear.visited == entities && clear.hits == 0 &&
               clear.rows == world.transforms() && clear.columns == 2);
        uint32_t last = entities - 1;  // the last entity the traversal reads that has a transform
        while (last % 16 == 15) --last;
        world.position(last, 10.5, 4, -9);
        auto hit = run_big(world);
        assert(hit.status == KILN_WORLD_ORIGIN_OCCUPIED && hit.hits == 1 && hit.visited == entities);
        world.position(last, 10.5, 6, -9);  // just above the box
        assert(run_big(world).status == KILN_WORLD_ORIGIN_CLEAR);
        // a count that disagrees with the occupancy bitmap is unreadable, never clear
        world.set_count(entities - 1);
        assert(run_big(world).status == KILN_WORLD_ORIGIN_UNREADABLE);
        std::printf("typed origin scan at %u entities: clear, occupied, unreadable on a count mismatch\n", entities);
    }
    origin_fixture::BigWorld over(kw::placement::kMaxRecords + 1);
    const auto limit = run_big(over);
    assert(limit.status == KILN_WORLD_ORIGIN_LIMIT && limit.visited == 0);
    std::printf("typed origin scan over %u entities: OriginScanLimit before any read\n", kw::placement::kMaxRecords);
}

// The deadline expiring at any of a full scan's checks, from the first to the one after the traversal, defers; only a
// deadline after every check answers. Run over a clear world (the answer a late scan must never give) and an occupied one.
void deadline_sweep() {
    origin_fixture::BigWorld world(22498);
    for (const bool occupied : {false, true}) {
        world.position(5, 10, occupied ? 4 : 40, -10);
        CountingClock::ticks = 0;
        const auto full = scan<CountingClock>(world.world(), world.layout, kCenter, kHalf,
                                              CountingClock::time_point::max());
        const int64_t checks = CountingClock::ticks;
        assert(full.status == (occupied ? KILN_WORLD_ORIGIN_OCCUPIED : KILN_WORLD_ORIGIN_CLEAR) && checks > 150);
        uint32_t partial = 0;
        for (int64_t k = 1; k <= checks + 1; ++k) {
            CountingClock::ticks = 0;
            const auto answer = scan<CountingClock>(world.world(), world.layout, kCenter, kHalf,
                                                    CountingClock::time_point(std::chrono::nanoseconds(k)));
            if (k <= checks) {
                assert(answer.status == KILN_WORLD_ORIGIN_BUDGET);
                if (answer.visited < 22498) ++partial;
            } else {
                assert(answer.status == full.status && answer.visited == 22498);
            }
        }
        assert(partial >= 22498 / 128);  // every in-traversal check cut it short (the empty last blocks' checks do not)
        std::printf("typed origin scan deadline at each of %lld checks (%s world): deferred, never answered\n",
                    static_cast<long long>(checks), occupied ? "occupied" : "clear");
    }
}

int main() {
    World world;
    auto hit = world.run();
    assert(hit.status == KILN_WORLD_ORIGIN_OCCUPIED && hit.hits == 1 && hit.visited == 3 && hit.rows == 2 && hit.columns == 2);
    world.position(0, 4, 4, -10);
    const auto clear = world.run();
    assert(clear.status == KILN_WORLD_ORIGIN_CLEAR && clear.hits == 0 && clear.rows == 2);
    assert(scan(address(world.map), world.layout, {10, 4.35, -10}, {0.9, 1.35, 1.7},
                Timer::time_point{}).status == KILN_WORLD_ORIGIN_BUDGET);
    world.keys[73] = 23;
    assert(world.run().status == KILN_WORLD_ORIGIN_UNREADABLE);
    world.keys[73] = 4022;
    put<uint16_t>(world.with, world.layout.column_stride + world.layout.index * 2, 24);
    assert(world.run().status == KILN_WORLD_ORIGIN_UNREADABLE);
    put<uint16_t>(world.with, world.layout.column_stride + world.layout.index * 2, 56);
    put<uint32_t>(world.map, 32, 4);
    assert(world.run().status == KILN_WORLD_ORIGIN_UNREADABLE);
    put<uint32_t>(world.map, 32, kw::placement::kMaxRecords + 1);
    assert(world.run().status == KILN_WORLD_ORIGIN_LIMIT);
    // The slot bound, like the record bound, refuses before the bitmap, any entry or even the table pointers are checked:
    // this map's bitmap has two words (a scan of 2 x kMaxSlots slots reads past it), and without tables it is a limit.
    put<uint32_t>(world.map, 32, 3);
    put<uint64_t>(world.map, 0, kw::placement::kMaxSlots * 2);
    const auto slots = world.run();
    assert(slots.status == KILN_WORLD_ORIGIN_LIMIT && slots.visited == 0);
    for (const size_t table : {8, 16, 24}) put<uintptr_t>(world.map, table, 0);
    assert(world.run().status == KILN_WORLD_ORIGIN_LIMIT);
    put<uint64_t>(world.map, 0, 128);
    put<uint32_t>(world.map, 32, kw::placement::kMaxRecords + 1);
    assert(world.run().status == KILN_WORLD_ORIGIN_LIMIT);
    std::puts("typed placement origin scan passed");
    large_worlds();
    deadline_sweep();
}

// SPDX-License-Identifier: MIT
#include "../placement_origins_scan.h"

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
    put<uint32_t>(world.map, 32, 16385);
    assert(world.run().status == KILN_WORLD_ORIGIN_LIMIT);
    std::puts("typed placement origin scan passed");
}

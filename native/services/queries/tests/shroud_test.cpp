// SPDX-License-Identifier: MIT
#include <cassert>
#include <cstdio>
#include <cstring>
#include "../shroud_core.h"

int main() {
    using namespace kq::shroud;
    struct Map { uint32_t count; uint64_t capacity; uint64_t* occupied; uint32_t* keys; };
    const Layout layout{offsetof(Map, count), offsetof(Map, capacity), offsetof(Map, occupied), offsetof(Map, keys)};
    uint64_t bits = 0x81;
    uint32_t ids[8] = {15, 0, 0, 0, 0, 0, 0, 7};
    Map m{2, 8, &bits, ids};
    int reads = 0, steps = 0;
    auto read = [&](uintptr_t from, void* to, size_t size) {
        ++reads;
        if (!from) return false;
        std::memcpy(to, reinterpret_cast<void*>(from), size);
        return true;
    };
    auto cleared = [&](uint32_t id) { return contains(layout, reinterpret_cast<uintptr_t>(&m), id, read); };
    bool game7 = true, game10 = false;
    auto set = [&](uint32_t id, bool value) { (id == 7 ? game7 : game10) = value; return true; };
    apply(nullptr, 0, cleared, set, [&] { ++steps; });
    assert(!reads && steps == 1 && !game10 && game7);
    assert(cleared(7) == 1 && cleared(15) == 1 && cleared(23) == 0);
    Change held[] = {{7, 0}, {10, 1}};
    apply(held, 2, cleared, set, [&] { ++steps; assert(game10 && !game7); });
    assert(game7 && !game10 && steps == 2);
    m.capacity = 3;
    assert(cleared(7) < 0);
    apply(held, 2, cleared, set, [&] { ++steps; assert(!game10 && game7); });
    assert(steps == 3);
    m.count = 0;
    assert(cleared(7) == 0);
    std::puts("shroud_test passed");
}

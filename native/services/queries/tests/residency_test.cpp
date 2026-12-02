// SPDX-License-Identifier: MIT
#include "../residency_core.h"

#include <array>
#include <cassert>
#include <cstdio>
#include <limits>

using namespace kq::residency;

int main() {
    Coverage cover{};
    assert(coverage({3704, 905, 1171}, {0.5, 1, 0.5}, &cover));
    assert(cover.scene.x0 == 14 && cover.scene.x1 == 14 && cover.scene.z0 == 4 && cover.scene.z1 == 4);
    assert(cover.terrain.x0 == 28 && cover.terrain.x1 == 28 && cover.terrain.z0 == 9 && cover.terrain.z1 == 9);

    assert(coverage({256, 30, 512}, {1, 1, 1}, &cover));
    assert(cover.scene.x0 == 0 && cover.scene.x1 == 1 && cover.scene.z0 == 1 && cover.scene.z1 == 2);
    assert(cover.terrain.x0 == 1 && cover.terrain.x1 == 2 && cover.terrain.z0 == 3 && cover.terrain.z1 == 4);
    std::array<bool, kSceneAxis * kSceneAxis> loaded{};
    assert(!every(cover.scene, [&](uint32_t i) { return loaded[i]; }));
    loaded[40] = loaded[41] = loaded[80] = true;
    assert(!every(cover.scene, [&](uint32_t i) { return loaded[i]; }));
    loaded[81] = true;
    assert(every(cover.scene, [&](uint32_t i) { return loaded[i]; }));
    loaded[40] = false;
    assert(!every(cover.scene, [&](uint32_t i) { return loaded[i]; }));

    const auto inf = std::numeric_limits<double>::infinity();
    assert(!coverage({inf, 20, 30}, {1, 1, 1}, &cover));
    assert(!coverage({0, 20, 30}, {1, 1, 1}, &cover));
    assert(!coverage({10239, 20, 30}, {1, 1, 1}, &cover));
    assert(!coverage({20, 2559, 30}, {1, 1, 1}, &cover));
    assert(!coverage({20, 0, 30}, {1, 1, 1}, &cover));
    assert(!coverage({30, 20, 30}, {-1, 1, 1}, &cover));
    assert(!coverage({3000, 300, 3000}, {160, 1, 1}, &cover));
    assert(coverage({255, 99, 255}, {1, 1, 1}, &cover));  // upper face touches adjacent cell
    assert(cover.scene.x1 == 1 && cover.scene.z1 == 1);
    assert(matches({8, 10, true}, {8, 10, true}));
    assert(!matches({8, 10, true}, {8, 11, true}));
    assert(!matches({8, 10, true}, {9, 10, true}));
    assert(!matches({8, 10, true}, {8, 10, false}));
    assert(!matches({0, 10, true}, {0, 10, true}));
    std::puts("PASS residency coverage, pending neighbors, world bounds and exact clock");
}

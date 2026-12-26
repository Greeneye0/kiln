// SPDX-License-Identifier: MIT
#include "../offer_reach_core.h"
#include <cassert>
#include <cmath>
#include <cstdio>

int main() {
    using namespace offer_reach;
    Shape box{42, 34, 1.5, {100, 10, 1}, {100, 10, 1}, {.5f, 1, 3}, {0, 0, 0, 1}};
    float feet[3]{100, 10, 5.5f};
    assert(valid(box));
    assert(score(box, feet) <= 1.5625f);
    feet[2] += .01f;
    assert(score(box, feet) > 6.25f);
    feet[2] = 1;
    feet[0] = 104;
    assert(score(box, feet) > 6.25f);
    box.rotation[1] = box.rotation[3] = std::sqrt(.5f);
    assert(score(box, feet) <= 1.5625f);
    box.range = 3;
    assert(score(box, feet) > 6.25f);
    box.range = 34;
    box.half[0] = box.half[1] = box.half[2] = 0; // joint
    assert(score(box, feet) > 6.25f);
    box.reach = 40;
    assert(valid(box) && score(box, feet) <= 1.5625f);
    box.reach = NAN;
    assert(!valid(box));
    box.reach = 1;
    box.center[1] = INFINITY;
    assert(!valid(box));
    std::puts("offer reach: 10 checks passed");
}

// SPDX-License-Identifier: MIT
// kiln.build's shape check (shapes.cpp shape_valid, cut out by test-shapes.sh into shape_valid.inc): a SMOOTH whose
// strength is NaN is refused. std::clamp keeps a NaN, every cell's weight then reads NaN, and the smoothed fill rounds
// to 0: the smooth would dig out its whole box.
#include <cmath>
#include <cstdio>
#include <limits>

#include "services/kiln_build.h"

namespace kb {
#include "shape_valid.inc"
}

static int g_fail = 0;
static void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what);
    if (!ok) ++g_fail;
}

static KilnBuildShape smooth(float strength) {
    KilnBuildShape s{};
    s.size = sizeof s;
    s.op = KILN_BUILD_OP_SMOOTH;
    s.shape = KILN_BUILD_SHAPE_SPHERE;
    s.half.x = 4;
    s.level_y = std::numeric_limits<double>::quiet_NaN();
    s.strength = strength;
    s.passes = 2;
    return s;
}

int main() {
    const KilnBuildShape ok = smooth(0.5f), none = smooth(0.f), full = smooth(1.f);
    check(kb::shape_valid(&ok) && kb::shape_valid(&none) && kb::shape_valid(&full), "a smooth of strength 0..1 is taken");
    const KilnBuildShape nan = smooth(std::numeric_limits<float>::quiet_NaN());
    check(!kb::shape_valid(&nan), "a smooth whose strength is NaN is refused");
    // other ops do not read strength
    KilnBuildShape dig = smooth(std::numeric_limits<float>::quiet_NaN());
    dig.op = KILN_BUILD_OP_DIG;
    check(kb::shape_valid(&dig), "a dig is not refused for a strength it does not use");
    std::printf("shape-valid: %d failures\n", g_fail);
    return g_fail ? 1 : 0;
}

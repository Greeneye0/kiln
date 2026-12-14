// SPDX-License-Identifier: MIT
// Streaming cell coverage used by prop model overlaps.
#include "../cell_coverage_core.h"

#include <cstdio>

static int g_checks = 0, g_failed = 0;
#define CHECK(c)                                                     \
    do {                                                             \
        ++g_checks;                                                  \
        if (!(c)) {                                                  \
            ++g_failed;                                              \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c); \
        }                                                            \
    } while (0)

using namespace kq::cell_coverage;

static bool near(double a, double b, double e = 1e-9) { return std::fabs(a - b) <= e; }

static void test_probes() {
    std::vector<Probe> p;
    // inside one terrain cell
    CHECK(probes({10, 5, 10}, {20, 6, 20}, 4096, &p) == Cells::Ok && p.size() == 1 && near(p[0].x, 64) && near(p[0].z, 64));
    // across a terrain boundary in x (128) and z: 2 x 2
    CHECK(probes({120, 5, 120}, {130, 6, 130}, 4096, &p) == Cells::Ok && p.size() == 4);
    CHECK(near(p[1].x, 192) && near(p[2].z, 192));
    // a closed box ending exactly on a boundary touches the next cell
    CHECK(probes({0, 0, 0}, {128, 1, 1}, 4096, &p) == Cells::Ok && p.size() == 2);
    // the grid's edges
    CHECK(probes({-0.001, 0, 0}, {1, 1, 1}, 4096, &p) == Cells::OutOfGrid);
    CHECK(probes({0, 0, 0}, {10240, 1, 1}, 4096, &p) == Cells::OutOfGrid);
    CHECK(probes({0, -1, 0}, {1, 1, 1}, 4096, &p) == Cells::OutOfGrid);
    CHECK(probes({0, 0, 0}, {10239.9, 2559.9, 10239.9}, 4096, &p) == Cells::TooLarge);
    CHECK(probes({0, 0, 0}, {10239.9, 2559.9, 10239.9}, KILN_QUERY_COVERAGE_MAX_CELLS, &p) == Cells::Ok && p.size() == 6400);
    // each probe box stays inside its terrain cell (and so its scene cell) and inside the grid vertically
    KilnVec3 c, h;
    kq::residency::Coverage cov{};
    probe_box({64, 64}, 0, &c, &h);
    CHECK(kq::residency::coverage(c, h, &cov) && cov.terrain.x0 == cov.terrain.x1 && cov.scene.x0 == cov.scene.x1);
    probe_box({10176, 10176}, 2559.99, &c, &h);
    CHECK(kq::residency::coverage(c, h, &cov) && cov.terrain.x0 == 79 && cov.terrain.z1 == 79 && cov.scene.x0 == 39);
}

int main() {
    test_probes();
    std::printf("cell coverage: %d checks, %d failures\n", g_checks, g_failed);
    return g_failed ? 1 : 0;
}

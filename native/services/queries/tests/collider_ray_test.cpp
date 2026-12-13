// SPDX-License-Identifier: MIT
// collider_ray_core.h: request validation, the coverage probes (one per terrain cell, both grids), and the choice among
// a cast's contacts: nearer wall before a prop, start inside, grazing end point, ties, invalid normal, no contact.
#include "../collider_ray_core.h"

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

using namespace kq::collider_ray;

static bool near(double a, double b, double e = 1e-9) { return std::fabs(a - b) <= e; }

static KilnQueryRayRequest ray(double fx, double fy, double fz, double tx, double ty, double tz) {
    KilnQueryRayRequest r{};
    r.size = sizeof r;
    r.from = {fx, fy, fz};
    r.to = {tx, ty, tz};
    return r;
}

static void test_validation() {
    double len = 0;
    CHECK(valid_ray(ray(100, 50, 100, 110, 50, 100), &len) && near(len, 10));
    CHECK(!valid_ray(ray(100, 50, 100, 100, 50, 100), &len));                      // zero length
    CHECK(!valid_ray(ray(100, 50, 100, 100 + 1e-12, 50, 100), &len));              // zero as floats
    CHECK(!valid_ray(ray(0, 0, 0, KILN_QUERY_RAY_MAX_LENGTH + 0.001, 0, 0), &len));  // too long
    CHECK(valid_ray(ray(0, 0, 0, KILN_QUERY_RAY_MAX_LENGTH, 0, 0), &len));
    CHECK(!valid_ray(ray(NAN, 0, 0, 1, 0, 0), &len));
    CHECK(!valid_ray(ray(0, 0, 0, INFINITY, 0, 0), &len));
}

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
    CHECK(probes({0, 0, 0}, {10239.9, 2559.9, 10239.9}, 6400, &p) == Cells::Ok && p.size() == 6400);
    // each probe box stays inside its terrain cell (and so its scene cell) and inside the grid vertically
    KilnVec3 c, h;
    kq::residency::Coverage cov{};
    probe_box({64, 64}, 0, &c, &h);
    CHECK(kq::residency::coverage(c, h, &cov) && cov.terrain.x0 == cov.terrain.x1 && cov.scene.x0 == cov.scene.x1);
    probe_box({10176, 10176}, 2559.99, &c, &h);
    CHECK(kq::residency::coverage(c, h, &cov) && cov.terrain.x0 == 79 && cov.terrain.z1 == 79 && cov.scene.x0 == 39);
}

static void test_choose() {
    const auto r = ray(0, 0, 0, 10, 0, 0);
    // no contact: clear (the caller still needs proven coverage before it says so)
    Chosen c = choose(r, 10, {});
    CHECK(c.pick == Pick::Clear);
    // a nearer wall (static, no owner) before a prop
    c = choose(r, 10, {{0.6, 5001, {-1, 0, 0}, false}, {0.4, 0, {-1, 0, 0}, false}});
    CHECK(c.pick == Pick::Hit && c.entity == 0 && near(c.distance, 4) && near(c.position.x, 4));
    // the prop nearer than the wall
    c = choose(r, 10, {{0.6, 0, {-1, 0, 0}, false}, {0.25, 5001, {-2, 0, 0}, false}});
    CHECK(c.entity == 5001 && near(c.distance, 2.5) && near(c.normal[0], -1, 1e-6));
    // a normal facing away is turned toward the start
    c = choose(r, 10, {{0.5, 7, {3, 0, 0}, false}});
    CHECK(c.pick == Pick::Hit && near(c.normal[0], -1, 1e-6));
    // start inside a shape: distance 0, normal back along the segment
    c = choose(r, 10, {{0.0, 9, {0, 0, 0}, true}, {0.3, 0, {-1, 0, 0}, false}});
    CHECK(c.entity == 9 && near(c.distance, 0) && near(c.normal[0], -1, 1e-6) && near(c.position.x, 0));
    // grazing the end point counts
    c = choose(r, 10, {{1.0, 0, {0, 1, 0}, false}});
    CHECK(c.pick == Pick::Hit && near(c.distance, 10) && near(c.normal[1], 1, 1e-6));
    // ties: static geometry first, then the lower id, regardless of order
    c = choose(r, 10, {{0.5, 12, {-1, 0, 0}, false}, {0.5, 0, {-1, 0, 0}, false}, {0.5, 3, {-1, 0, 0}, false}});
    CHECK(c.entity == 0);
    c = choose(r, 10, {{0.5, 12, {-1, 0, 0}, false}, {0.5 + 1e-8, 3, {-1, 0, 0}, false}});
    CHECK(c.entity == 3);
    // invalid contacts refuse the whole answer (never a guessed clear)
    CHECK(choose(r, 10, {{0.5, 1, {0, 0, 0}, false}}).pick == Pick::InvalidContact);
    CHECK(choose(r, 10, {{0.5, 1, {NAN, 0, 0}, false}}).pick == Pick::InvalidContact);
    CHECK(choose(r, 10, {{1.5, 1, {-1, 0, 0}, false}}).pick == Pick::InvalidContact);
    CHECK(choose(r, 10, {{-0.1, 1, {-1, 0, 0}, false}}).pick == Pick::InvalidContact);
    // a slanted segment: position along the direction, unit normal
    const auto s = ray(0, 0, 0, 3, 4, 0);
    c = choose(s, 5, {{0.5, 0, {0, -10, 0}, false}});
    CHECK(near(c.position.x, 1.5, 1e-9) && near(c.position.y, 2, 1e-9) && near(c.normal[1], -1, 1e-6));
}

static void test_segment_box() {
    KilnVec3 lo, hi;
    segment_box(ray(10, 5, 300, -2, 7, 290), &lo, &hi);
    CHECK(lo.x == -2 && hi.x == 10 && lo.y == 5 && hi.y == 7 && lo.z == 290 && hi.z == 300);
}

int main() {
    test_validation();
    test_probes();
    test_choose();
    test_segment_box();
    std::printf("collider_ray_test: %d checks, %d failures\n", g_checks, g_failed);
    return g_failed ? 1 : 0;
}

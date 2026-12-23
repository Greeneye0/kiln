// SPDX-License-Identifier: MIT
// COLLISION_CLOSER's maths without a game or a renderer: the cells and what is kept of them (voxel_field.h), the ball,
// the way to the camera and the soft ways in and out (closer.h). render_test.cpp has it inside the render transaction.
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <memory>

#include "../closer.h"
#include "voxel_world.h"

static int checks;
#define CHECK(x)                                                         \
    do {                                                                 \
        ++checks;                                                        \
        if (!(x)) {                                                      \
            std::fprintf(stderr, "FAIL closer:%d: %s\n", __LINE__, #x);  \
            std::exit(1);                                                \
        }                                                                \
    } while (0)

using namespace kcam;

namespace {

constexpr int64_t kMs = 1'000'000;
bool near(double a, double b, double eps = 1e-9) { return std::fabs(a - b) <= eps; }

void test_surface() {
    VoxelWorld w;
    auto f = std::make_unique<VoxelField>(&w);
    CHECK(f->solid({100, 50, 100}) == 0);  // before the first frame: nothing
    // flat ground: full cells below 50 m, the layer above them half full, so the ground lies at 50.25
    w.at = [](double, double y, double) -> uint16_t { return y < 50 ? 0xff01 : y < 50.5 ? 0x8001 : 0; };
    CHECK(f->begin(1, 0));
    CHECK(f->solid({100, 49, 100}) == 1 && f->solid({100, 51.5, 100}) == 0);
    double lo = 49, hi = 52;
    for (int i = 0; i < 40; ++i) (f->solid({100.1, (lo + hi) / 2, 99.9}) >= 0.5 ? lo : hi) = (lo + hi) / 2;
    CHECK(near(lo, 50.25, 0.02));
    // a sliver of ground (fill 8 of 255) is air, a building's cell counts as full, whatever its fill says
    CHECK(f->begin(2, 0));
    w.at = [](double x, double y, double) -> uint16_t { return y > 50 ? kAir : x < 100 ? 0x0801 : 0x01c8; };
    CHECK(f->solid({90, 49, 100}) == 0 && f->solid({110, 49, 100}) == 1);
    // under the world is ground, beside it is air, and nothing that is no place
    CHECK(f->solid({100, -3, 100}) == 1 && f->solid({100, -0.26, 100}) == 1);
    CHECK(f->solid({-30, 49, 100}) == 0 && f->solid({100, 49, 20000}) == 0 && f->solid({NAN, 0, 0}) == 0 && f->solid({1e300, 0, 0}) == 0);
    // no grid in this world
    w.there = false;
    CHECK(!f->begin(3, 0) && f->solid({110, 49, 100}) == 0 && !f->begin(0, 0));
}

void test_reads() {
    VoxelWorld w;
    auto f = std::make_unique<VoxelField>(&w);
    bool open = false;
    w.at = [&](double, double, double) { return open ? kAir : kRock; };
    int64_t now = 0;
    CHECK(f->begin(1, now) && f->solid({101, 51, 101}) == 1 && w.reads == 1);
    for (int i = 0; i < 30; ++i) f->begin(1, now += 16 * kMs), f->solid({101, 51, 101});
    CHECK(w.reads == 1);  // kept
    open = true;          // somebody digs: seen within half a second
    f->begin(1, now += 20 * kMs);
    CHECK(f->solid({101, 51, 101}) == 0 && w.reads == 2);
    // a block that is not loaded is air, asked for again after a quarter of a second, and what was known of one stays
    w.loaded = [](double x, double) { return x < 200; };
    open = false;
    f->begin(1, now += 600 * kMs);
    CHECK(f->solid({101, 51, 101}) == 1);
    CHECK(f->solid({301, 51, 101}) == 0);
    w.loaded = [](double, double) { return false; };
    open = true;
    f->begin(1, now += 600 * kMs);
    CHECK(f->solid({101, 51, 101}) == 1);
    w.loaded = [](double, double) { return true; };
    open = false;
    f->begin(1, now += 100 * kMs);
    CHECK(f->solid({301, 51, 101}) == 1);
    // another world: nothing of the old one
    open = true;
    f->begin(2, now);
    CHECK(f->solid({101, 51, 101}) == 0);
    // a frame reads so many blocks and no more; the rest is air until the next one
    open = false;
    const uint64_t before = w.reads;
    f->begin(2, now += 16 * kMs);
    int solid = 0;
    for (int i = 0; i < 100; ++i) solid += f->solid({1001.0 + 4 * i, 51, 101}) == 1;
    CHECK(solid == static_cast<int>(VoxelField::kNewPerFrame) && w.reads - before == VoxelField::kNewPerFrame);
    CHECK(f->reads_this_frame() == VoxelField::kNewPerFrame);
    // blocks in use are read again together: what changed in several of them at once is seen in one frame, not bit by bit
    const auto count = [&] {
        int n = 0;
        for (int i = 0; i < 8; ++i) n += f->solid({1001.0 + 4 * i, 51, 101}) == 1;
        return n;
    };
    // (they came into use one after the other)
    f->begin(3, now);
    for (int i = 0; i < 8; ++i) {
        f->begin(3, now += 30 * kMs);
        for (int k = 0; k <= i; ++k) f->solid({1001.0 + 4 * k, 51, 101});
    }
    CHECK(count() == 8);
    int seen_at = -1;
    open = true;
    for (int i = 0; i < 40; ++i) {
        f->begin(3, now += 16 * kMs);
        const int n = count();
        CHECK(n == 0 || (n == 8 && seen_at < 0));
        if (!n && seen_at < 0) {
            seen_at = i;
            CHECK(f->reads_this_frame() == 8);
        }
    }
    CHECK(seen_at > 0 && seen_at < 32);
    // one that was not looked at for a while is read when it is needed again
    open = false;
    f->begin(3, now += 100 * kMs), f->solid({1001, 51, 101});
    f->begin(3, now += 300 * kMs), f->solid({1001, 51, 101});
    f->begin(3, now += 300 * kMs);
    CHECK(f->solid({1005, 51, 101}) == 1);
}

void test_way() {
    VoxelWorld w;
    auto f = std::make_unique<VoxelField>(&w);
    w.at = [](double, double, double z) { return z < 96 ? kWall : kAir; };
    f->begin(1, 0);
    for (double r : {0.0, 0.1, 0.3, 0.5, 0.9, 2.0}) {
        BallPoints ball;
        ball.set(r);
        const double free = free_length(f.get(), ball, {100, 50, 100}, {0, 0, -1}, 8);
        CHECK(near(free, 4 - r, 0.02));
        CHECK(!ball.touches(f.get(), {100, 50, 100 - free}));
    }
    BallPoints ball;
    ball.set(0.3);
    CHECK(free_length(f.get(), ball, {100, 50, 100}, {0, 0, 1}, 8) == 8);
    // a way of any length is asked in at most 256 steps
    CHECK(near(free_length(f.get(), ball, {100, 50, 100}, {0, 0, 1}, 900), 900, 1e-9));
    // the turning point in rock: back toward the target; the target in rock too: above it; rock all over: none
    Vec3 at;
    w.at = [](double, double y, double) { return y > 51 ? kRock : kAir; };
    f->begin(2, 0);
    CHECK(free_pivot(f.get(), ball, {100, 51.5, 100}, {100, 50, 100}, &at) && near(at.y, 50.7, 0.03) && at.x == 100 && at.z == 100);
    CHECK(free_pivot(f.get(), ball, {100, 50.2, 100}, {100, 50, 100}, &at) && at.y == 50.2);
    // a roof of half a metre, the turning point free above it, or a wall between the target and a point beside it: not beyond
    w.at = [](double x, double y, double) { return (y > 51 && y < 51.5) || (x > 102 && x < 102.5) ? kWall : kAir; };
    f->begin(5, 0);
    CHECK(!ball.touches(f.get(), {100, 52.5, 100}) && free_pivot(f.get(), ball, {100, 52.5, 100}, {100, 50, 100}, &at) && near(at.y, 50.7, 0.03));
    CHECK(free_pivot(f.get(), ball, {104, 50, 100}, {100, 50, 100}, &at) && near(at.x, 101.7, 0.03) && at.y == 50);
    // a target that stands on its ground: the way begins above that
    w.at = [](double, double y, double) { return y < 50 ? kRock : kAir; };
    f->begin(6, 0);
    CHECK(ball.touches(f.get(), {100, 50, 100}) && free_pivot(f.get(), ball, {100, 51.5, 100}, {100, 50, 100}, &at) && at.y == 51.5);
    w.at = [](double, double y, double) { return y < 51 ? kRock : kAir; };
    f->begin(3, 0);
    CHECK(free_pivot(f.get(), ball, {100, 50.4, 100}, {100, 50, 100}, &at) && near(at.y, 51.3, 0.03));
    w.at = [](double, double, double) { return kRock; };
    f->begin(4, 0);
    CHECK(!free_pivot(f.get(), ball, {100, 51.5, 100}, {100, 50, 100}, &at) && at.y == 51.5);
}

void test_soft() {
    // 95 % of the way in the time that was asked, starting and ending softly, never past the end; the same at any frame rate
    for (double dt : {0.002, 0.016, 0.05, 0.3}) {
        double x = 4, speed = 0, before = 4;
        int n = 0;
        for (double t = 0; t + 1e-9 < 0.6; t += dt, ++n) {
            settle(&x, &speed, dt, 0.6);
            CHECK(x < before && x > 0 && speed < 0);
            before = x;
        }
        if (near(n * dt, 0.6, 1e-6)) CHECK(near(x, 4 * 0.05, 0.005));
    }
    double x = 4, speed = 0;
    settle(&x, &speed, 0.005, 0.6);
    CHECK(4 - x < 0.004);  // softly from a standstill
    settle(&x, &speed, 0.005, 0);
    CHECK(x == 0 && speed == 0);  // 0 s: at once
    CHECK(near(left_after(0.05, 0.05), 0.0498, 1e-4) && left_after(0.01, 0) == 0);
}

void test_least() {
    // Something thin from 0.5 to 1 m, free behind it: a camera that comes in stops behind it at least_metres, one that was nearer
    // already goes out as far as it and waits, and goes on when it is away. No frame stands in it.
    VoxelWorld w;
    auto f = std::make_unique<VoxelField>(&w);
    double pole = 99.25;  // its one cell's middle; 0: none
    w.at = [&](double, double, double z) { return pole && std::fabs(z - pole) < 0.1 ? kWall : kAir; };
    BallPoints ball;
    ball.set(0.1);
    const CloserLimits c{0.05, 0.6, 1.5};
    const Vec3 start{100, 50, 100}, asked{100, 50, 92};
    const auto from_start = [&](const Vec3& p) { return 100 - p.z; };
    CloserState s;
    f->begin(1, 0);
    Vec3 p = clear_view(f.get(), ball, c, start, asked, 0, true, false, &s);
    CHECK(near(from_start(p), 1.5, 1e-6) && near(s.held, 6.5, 1e-6));
    s.held = 7.75, s.held_speed = 0, s.reached = 0.25;  // it stood there
    double before = 0.25;
    for (int i = 0; i < 120; ++i) {
        p = clear_view(f.get(), ball, c, start, asked, 0.016, false, false, &s);
        CHECK(!ball.touches(f.get(), p) && from_start(p) >= before - 1e-6 && from_start(p) < 0.42);
        before = from_start(p);
    }
    CHECK(before > 0.38);  // right in front of it (its face less the ball)
    pole = 0;
    f->begin(2, 0);
    for (int i = 0; i < 60; ++i) {
        const Vec3 q = clear_view(f.get(), ball, c, start, asked, 0.016, false, false, &s);
        CHECK(from_start(q) >= from_start(p) - 1e-9 && from_start(q) - from_start(p) < 0.6);  // softly on
        p = q;
    }
    CHECK(near(from_start(p), 8, 0.1));
}

}  // namespace

int main() {
    test_surface();
    test_reads();
    test_way();
    test_soft();
    test_least();
    std::printf("camera closer: PASS (%d checks)\n", checks);
    return 0;
}

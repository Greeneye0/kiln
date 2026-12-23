// SPDX-License-Identifier: MIT
// kiln.queries.cells: the pure half (cells_core.h) on made up worlds: the ground under a point, a ball and a box on their way.
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <functional>

#include "cells_core.h"

using namespace kq::cells;

static int g_failed = 0;
#define CHECK(x)                                                      \
    do {                                                              \
        if (!(x)) std::printf("cells_test.cpp:%d: %s\n", __LINE__, #x), ++g_failed; \
    } while (0)
#define NEAR(a, b, eps)                                                                                                 \
    do {                                                                                                                \
        const double got_ = (a), want_ = (b);                                                                           \
        if (!(std::fabs(got_ - want_) <= (eps))) std::printf("cells_test.cpp:%d: %s = %.4f, wanted %.4f\n", __LINE__, #a, got_, want_), ++g_failed; \
    } while (0)

namespace {

constexpr uint16_t kAir = 0;
constexpr uint16_t terrain(int fill) { return static_cast<uint16_t>(fill << 8 | 1); }
constexpr uint16_t kBlock = 255 << 8 | 200;  // a building's block

// Cells of half a metre from the world's zero; `at` says what each one is.
struct World final : Source {
    std::function<uint16_t(int, int, int)> at = [](int, int, int) { return kAir; };
    std::function<bool(int, int, int)> unloaded = [](int, int, int) { return false; };
    bool broken = false;
    int reads = 0;
    Read read(const int32_t first[3], uint16_t out[kBlockCells]) override {
        ++reads;
        if (broken) return Read::Failed;
        if (unloaded(first[0], first[1], first[2])) return Read::NotLoaded;
        for (int z = 0; z < 8; ++z)
            for (int y = 0; y < 8; ++y)
                for (int x = 0; x < 8; ++x) out[(z * 8 + y) * 8 + x] = at(first[0] + x, first[1] + y, first[2] + z);
        return Read::Loaded;
    }
};

const Grid kGrid{{0, 0, 0}, 0.5, {256, 256, 256}};  // 128 m each way

struct Ask {
    World world;
    Cache cache;
    int64_t now = 1'000'000'000;
    Ground ground(double x, double y, double z, double down = 4) { return ground_below(kGrid, cache, world, now, x, y, z, down); }
    Cast ball(double r, double fx, double fy, double fz, double tx, double ty, double tz) {
        const Shape s{true, {r, r, r}, 0};
        const double from[3] = {fx, fy, fz}, to[3] = {tx, ty, tz};
        return cast(kGrid, cache, world, now, s, from, to);
    }
    Cast box(double hx, double hy, double hz, double yaw, double fx, double fy, double fz, double tx, double ty, double tz) {
        const Shape s{false, {hx, hy, hz}, yaw};
        const double from[3] = {fx, fy, fz}, to[3] = {tx, ty, tz};
        return cast(kGrid, cache, world, now, s, from, to);
    }
};

uint16_t flat(int, int y, int) { return y < 16 ? terrain(255) : kAir; }  // the ground's top at 8 m

void flat_and_partial() {
    Ask a;
    a.world.at = flat;
    const Ground g = a.ground(10.1, 9.5, 10.2);
    CHECK(g.answer == Answer::Ground);
    NEAR(g.y, 8.0, 1e-6);
    CHECK(material_of(g.voxel) == 1);
    // a foot just above and one a little under the surface
    CHECK(a.ground(10, 8.01, 10).answer == Answer::Ground);
    const Ground in = a.ground(10, 7.9, 10);
    CHECK(in.answer == Answer::Inside);
    NEAR(in.y, 7.9, 1e-12);

    // in the ground by its neighbours alone (its own cell is empty): the ground's cell, never air
    Ask pit;
    pit.world.at = [](int x, int y, int z) { return x == 20 && y == 15 && z == 20 ? kAir : flat(x, y, z); };
    const Ground wall = pit.ground(10.02, 7.52, 10.02);
    CHECK(wall.answer == Answer::Inside);
    CHECK(material_of(wall.voxel) == 1);

    Ask half;
    half.world.at = [](int, int y, int) { return y < 16 ? terrain(255) : y == 16 ? terrain(128) : kAir; };
    NEAR(half.ground(10, 10, 10).y, 8.25, 0.01);

    Ask sliver;  // fill 8 is air, as for the game's own rays
    sliver.world.at = [](int, int y, int) { return y < 16 ? terrain(255) : y == 20 ? terrain(8) : kAir; };
    NEAR(sliver.ground(10, 12, 10).y, 8.0, 1e-6);
}

void slope() {
    // the ground rises a quarter of a metre per metre of x, written as the game does: full cells, then one part full
    const auto height = [](double x) { return 4 + 0.25 * x; };
    Ask a;
    a.world.at = [&](int cx, int cy, int) -> uint16_t {
        const double part = (height((cx + 0.5) * 0.5) - cy * 0.5) / 0.5;
        if (part <= 0) return kAir;
        return terrain(part >= 1 ? 255 : static_cast<int>(part * 255));
    };
    for (double x : {10.0, 10.2, 13.37, 20.9}) {
        const Ground g = a.ground(x, height(x) + 1.5, 10);
        CHECK(g.answer == Answer::Ground);
        NEAR(g.y, height(x), 0.15);
    }
}

void buildings() {
    Ask a;  // a floor at 10 .. 10.5 m over the ground, and a wall at x 11 .. 11.5 m
    a.world.at = [](int x, int y, int z) {
        if (x == 22 && y < 40) return kBlock;
        if (y == 20 && x >= 40 && x < 60 && z >= 0) return kBlock;
        return flat(x, y, z);
    };
    const Ground on = a.ground(25, 12, 10);  // on the floor
    CHECK(on.answer == Answer::Ground);
    NEAR(on.y, 10.5, 1e-9);
    CHECK(is_building(on.voxel));
    NEAR(a.ground(25, 10.6, 10).y, 10.5, 1e-9);
    NEAR(a.ground(25, 9.9, 10).y, 8.0, 1e-6);  // under it
    CHECK(a.ground(25, 10.2, 10).answer == Answer::Inside);
    // right beside the wall the ground stays where it is
    for (double x : {10.99, 10.8, 11.51, 11.7}) {
        const Ground g = a.ground(x, 9, 10);
        CHECK(g.answer == Answer::Ground);
        NEAR(g.y, 8.0, 1e-6);
    }
    CHECK(a.ground(11.2, 9, 10).answer == Answer::Inside);
}

void ground_reach_and_refusals() {
    Ask a;
    a.world.at = flat;
    CHECK(a.ground(10, 100, 10).answer == Answer::None);
    CHECK(a.ground(10, 12.1, 10, 4).answer == Answer::None);
    CHECK(a.ground(10, 11.9, 10, 4).answer == Answer::Ground);
    CHECK(a.ground(-1, 9, 10).answer == Answer::OutOfGrid);
    CHECK(a.ground(10, 9, 500).answer == Answer::OutOfGrid);

    Ask far;
    far.world.at = flat;
    far.world.unloaded = [](int x, int, int) { return x >= 64; };
    CHECK(far.ground(40, 9, 10).answer == Answer::NotLoaded);
    CHECK(far.ground(10, 9, 10).answer == Answer::Ground);

    Ask broken;
    broken.world.broken = true;
    CHECK(broken.ground(10, 9, 10).answer == Answer::ReadFailed);
}

void cache_is_kept_and_grows_old() {
    Ask a;
    a.world.at = flat;
    a.ground(10, 9, 10);
    const int first = a.world.reads;
    CHECK(first >= 1 && first <= 8);
    // four hooves of ten horses in one frame: the same blocks
    for (int i = 0; i < 40; ++i) a.ground(10 + 0.01 * i, 9, 10);
    CHECK(a.world.reads == first);
    a.world.at = [](int, int y, int) { return y < 14 ? terrain(255) : kAir; };  // somebody dug
    NEAR(a.ground(10, 9, 10).y, 8.0, 1e-6);
    a.now += kFreshNs;
    NEAR(a.ground(10, 9, 10).y, 7.0, 1e-6);
    CHECK(a.world.reads > first);
}

void ball_casts() {
    Ask a;  // the ground, and a wall at x 11 .. 11.5 m up to 14 m
    a.world.at = [](int x, int y, int z) { return x == 22 && y < 28 ? kBlock : flat(x, y, z); };
    const Cast hit = a.ball(0.5, 8, 10, 10, 14, 10, 10);
    CHECK(hit.answer == Answer::Hit);
    NEAR(hit.distance, 2.5, 0.03);
    NEAR(a.ball(0, 8, 10, 10, 14, 10, 10).distance, 3.0, 0.03);    // a ray
    NEAR(a.ball(2.0, 8, 11, 10, 14, 11, 10).distance, 1.0, 0.05);  // a large ball: no half-metre wall slips between
    const Cast over = a.ball(0.5, 8, 15, 10, 14, 15, 10);
    CHECK(over.answer == Answer::Clear);
    NEAR(over.distance, 6.0, 1e-9);
    const Cast down = a.ball(0.5, 5, 12, 10, 5, 5, 10);
    CHECK(down.answer == Answer::Hit);
    NEAR(down.distance, 3.5, 0.03);
    CHECK(a.ball(0.5, 11.2, 10, 10, 8, 10, 10).answer == Answer::Inside);
    CHECK(a.ball(0.5, 5, 7, 10, 5, 12, 10).answer == Answer::Inside);
    CHECK(a.ball(0.5, 5, 10, 10, 5, 10, 10).answer == Answer::Clear);  // no way at all
    CHECK(a.ball(0.5, 5, 10, 10, 500, 10, 10).answer == Answer::OutOfGrid);
}

void box_casts() {
    Ask a;  // a wall at x 11 .. 11.5 m with a way through it, 1 m wide around z = 10 m
    a.world.at = [](int x, int, int z) { return x == 22 && !(z >= 19 && z < 21) ? kBlock : kAir; };
    const double quarter = 1.5707963267948966;
    CHECK(a.box(0.2, 0.2, 0.3, 0, 8, 10, 10, 14, 10, 10).answer == Answer::Clear);
    const Cast wide = a.box(0.2, 0.2, 2.0, 0, 8, 10, 10, 14, 10, 10);  // wings spread across the way
    CHECK(wide.answer == Answer::Hit);
    NEAR(wide.distance, 2.8, 0.05);
    CHECK(a.box(0.2, 0.2, 2.0, quarter, 8, 10, 10, 14, 10, 10).answer == Answer::Clear);  // turned a quarter: its length points along the way
    CHECK(a.box(2.0, 0.2, 0.3, quarter, 8, 10, 10, 14, 10, 10).answer == Answer::Hit);  // x side turned across the way
    CHECK(a.box(0.3, 0.2, 2.0, quarter, 8, 10, 10, 14, 10, 10).answer == Answer::Clear);  // z side turned along the way
}

// One building block standing alone, half a metre each way, met at any height, side and angle.
void a_lone_block_never_slips_through() {
    Ask a;
    a.world.at = [](int x, int y, int z) { return x == 40 && y == 40 && z == 40 ? kBlock : kAir; };
    const double middle = 20.25, turn = 0.7853981633974483;
    int slipped = 0, asked = 0;
    const auto meets = [&](const Cast& c) { ++asked, slipped += c.answer != Answer::Hit; };
    for (int side = -10; side <= 10; ++side)
        for (int up = -3; up <= 3; ++up)
            for (int phase = 0; phase < 4; ++phase) {
                const double s = 0.15 * side, u = 0.06 * up, p = 0.0625 * phase + 0.011;
                // spread wings (2 x 0.3 x 0.6) on their way along z, and turned with the flight along (1, 0, 1)
                meets(a.box(2.0, 0.3, 0.6, 0, middle + s, middle + u, 15 + p, middle + s, middle + u, 25 + p));
                const double sx = s * std::cos(turn), sz = -s * std::sin(turn);
                meets(a.box(2.0, 0.3, 0.6, turn, middle + sx - 3 - p, middle + u, middle + sz - 3 - p, middle + sx + 3, middle + u, middle + sz + 3));
                // a body (1.2 x 1.6 x 2.4) on its side's way, and a big ball
                meets(a.box(0.6, 0.8, 1.2, turn, middle + sx * 0.3 - 3 - p, middle + u, middle + sz * 0.3 - 3 - p, middle + sx * 0.3 + 3, middle + u, middle + sz * 0.3 + 3));
                meets(a.ball(2.5, middle + s, middle + u, 14 + p, middle + s, middle + u, 26 + p));
            }
    if (slipped) std::printf("a lone block slipped through %d of %d casts\n", slipped, asked);
    CHECK(asked > 2000 && slipped == 0);
    // solid to its faces, not further: a line beside it passes, a line just inside does not
    CHECK(a.ball(0, 20.01, 20.01, 15, 20.01, 20.01, 25).answer == Answer::Hit);
    CHECK(a.ball(0, 19.95, 20.25, 15, 19.95, 20.25, 25).answer == Answer::Clear);
    NEAR(a.ball(0, 20.25, 20.25, 15, 20.25, 20.25, 25).distance, 5.0, 0.01);
}

void casts_say_what_they_could_not_see() {
    Ask a;
    a.world.at = flat;
    a.world.unloaded = [](int x, int, int) { return x >= 64; };  // from x = 32 m on
    const Cast c = a.ball(0.5, 28, 10, 10, 40, 10, 10);
    CHECK(c.answer == Answer::NotLoaded);
    CHECK(c.distance > 2.5 && c.distance < 3.6);
    // the last stretch before a wall is seen as well: a step at x 12 m, and nothing loaded above it (y 12 m, a block's edge)
    Ask above;
    above.world.at = [](int x, int, int) { return x >= 24 ? kBlock : kAir; };
    above.world.unloaded = [](int x, int y, int) { return x >= 24 && y >= 24; };
    const Cast last = above.box(0.25, 0.5, 0.25, 0, 10, 12, 10, 14, 12, 10);
    CHECK(last.answer == Answer::NotLoaded);
    NEAR(last.distance, 1.5, 1e-9);
    Ask broken;
    broken.world.broken = true;
    CHECK(broken.ball(0.5, 8, 10, 10, 14, 10, 10).answer == Answer::ReadFailed);
}

}  // namespace

int main() {
    flat_and_partial();
    slope();
    buildings();
    ground_reach_and_refusals();
    cache_is_kept_and_grows_old();
    ball_casts();
    box_casts();
    a_lone_block_never_slips_through();
    casts_say_what_they_could_not_see();
    if (g_failed) {
        std::printf("cells_test: %d failed\n", g_failed);
        return EXIT_FAILURE;
    }
    std::puts("cells_test: ok");
    return 0;
}

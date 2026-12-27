// SPDX-License-Identifier: MIT
#include "../level_view.h"
#include <cassert>
#include <cstdio>

using namespace kcam;
using namespace kcam::level;

static void projection() {
    kphoto::View v{};
    v.position[1] = 42 * int64_t(kFixedOne);
    v.fov = float(kPi / 3);
    v.near_plane = .1f;
    v.far_plane = 1000;
    const kphoto::Cut cut{true, 12.f, 9.4f};
    for (double angle : {kPi / 2, kPi / 3}) {
        const Quat q{std::sin(angle / 2), 0, 0, std::cos(angle / 2)};
        v.rotation[0] = float(q.x);
        v.rotation[3] = float(q.w);
        for (unsigned turn : {0u, 1u, 2u, 3u}) for (bool reversed : {true, false}) {
            Perspective p{0, 16.f/9, v.near_plane, v.far_plane, v.fov, {}, turn, uint8_t(reversed)};
            const auto before = p;
            Projection built{};
            assert(project(p, v, cut, built));
            assert(!std::memcmp(&before, &p, sizeof p));
            assert(built.near_value > 20 && built.near_value < 40);
            assert(built.description.kind == 4 && built.description.turn == turn && built.description.reverse == reversed);
            float m[16];
            std::memcpy(m, built.description.matrix, sizeof m);
            // The game's two operations after reading kind 4. Only screen X/Y turn.
            for (int c = 0; c < 16; c += 4) {
                for (unsigned t = 0; t < turn; ++t) {
                    const float x = m[c];
                    m[c] = m[c+1];
                    m[c+1] = -x;
                }
                if (reversed) m[c+2] = m[c+3] - m[c+2];
            }
            assert(matches(built, m));
            for (double dy : {-0.01, 0.01}) {
                const auto a = rotate({-q.x,0,0,q.w}, {2, -30+dy, 30/std::tan(angle)});
                auto row = [&](int r) { return m[r]*a.x + m[4+r]*a.y + m[8+r]*a.z + m[12+r]; };
                assert((row(2) >= 0 && row(2) <= row(3)) == (dy < 0));
                assert(row(3) == a.z);
                assert(std::abs(std::hypot(row(0),row(1)) - std::hypot(2 / p.aspect, a.y) / std::tan(p.fov/2)) < 1e-4);
            }
            m[10] += .1f;
            assert(!matches(built, m));
            assert(!project(p, v, {}, built));
            p.near_plane = 7;
            assert(!project(p, v, cut, built));
            p = before;
            for (float height : {41.f,42.f,43.f}) assert(!project(p, v, {true, height, height}, built));
        }
    }
    std::puts("level cut: 16 matrices, vertical, tilted, four screen turns, both depth orders, under and foreign passed");
}

static void detail_parameters() {
    Parameters p{{32,128,256}, {}};
    std::memset(p.rest, 0xa5, sizeof p.rest);
    const auto stock = p;
    assert(!raise_radii(p, 0, false));
    assert(!std::memcmp(&p, &stock, sizeof p));
    assert(raise_radii(p, 0, true));
    assert(p.radii[0] == 80 && p.radii[1] == 208 && p.radii[2] == 256 && !std::memcmp(p.rest, stock.rest, sizeof p.rest));
    assert(!raise_radii(p, 40, false));
    assert(raise_radii(p, 120, true));
    assert(p.radii[0] == 120 && p.radii[1] == 312 && p.radii[2] == 384);
    for (float wrong : {0.f, -5.f, 129.f, INFINITY, NAN}) {
        p = stock;
        p.radii[0] = wrong;
        const auto bad = p;
        assert(!raise_radii(p, 120, true) && !std::memcmp(&p, &bad, sizeof p));
    }
    p = stock;
    p.radii[2] = 1000;
    assert(!raise_radii(p, 120, true));
    p = stock;
    assert(raise_radii(p, 2500, true) && p.radii[0] == 2500);
    std::puts("terrain detail: defaults, larger game radii, invalid radii, unbounded request and preserved tail passed");
}

int main() {
    projection();
    detail_parameters();
}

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
            auto zero = cut;
            zero.point_x = -320;
            zero.point_z = 1.7;
            zero.rise_x = -0.f;
            Projection flat{};
            assert(project(p, v, zero, flat) && flat.near_value == built.near_value);
            assert(!std::memcmp(flat.description.matrix, built.description.matrix, sizeof flat.description.matrix));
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

static void ramp() {
    kphoto::View v{};
    v.position[0] = 80LL << 32;
    v.position[1] = 42LL << 32;
    v.position[2] = -(10LL << 32);
    v.fov = float(kPi / 2);
    v.near_plane = .1f;
    v.far_plane = 1000;
    // Height 12 at (84,-18), so 10 directly beneath this camera.
    kphoto::Cut cut{true, 12, 7, 84, -18, .25f, -.125f, 80, -10};
    for (double angle : {kPi / 2, kPi / 3}) {
        const Quat q{std::sin(angle / 2), 0, 0, std::cos(angle / 2)};
        v.rotation[0] = float(q.x);
        v.rotation[3] = float(q.w);
        for (unsigned turn = 0; turn < 4; ++turn) for (bool reverse : {false, true}) {
            Perspective p{0, 1, v.near_plane, v.far_plane, v.fov, {}, turn, uint8_t(reverse)};
            Projection built{};
            assert(project(p, v, cut, built));
            const auto& m = built.description.matrix;
            for (auto offset : {Vec3{3,0,0},Vec3{-3,0,0},Vec3{0,0,3},Vec3{0,0,-3}}) {
                for (double dy : {-.01,.01}) {
                    offset.y = -32 + offset.x*.25 - offset.z*.125 + dy;
                    const auto a = rotate({-q.x,0,0,q.w},offset);
                    const double depth = m[2]*a.x + m[6]*a.y + m[10]*a.z + m[14];
                    const double z = reverse ? a.z - depth : depth;
                    assert((z >= 0 && z <= a.z) == (dy < 0));
                }
            }
            if (angle == kPi / 2) {
                // At 35 m the overview bias is .1 + .4 * 13/18. The near floor edge has z=35/1.125.
                const double expected = 35/1.125 - 3*(.9-.4*13/18);
                assert(std::abs(built.near_value - expected) < 1e-4);
            }
            for (double eye : {9., 10., 11., 11.03, 11.05}) {
                assert(metres_to_fixed(eye, &v.position[1]));
                assert(project(p, v, cut, built) == (eye > 11.04));
            }
            v.position[1] = 42LL << 32;
        }
    }
    std::puts("sloping cut: 16 matrices, 128 points, normal distance threshold, floor lighting and flat equality passed");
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

// XYZ before perspective divide is a ray whose Z is one. The depth used
// in homogeneous W decides its orientation. Use float operations here as
// in the shader. Compare with the geometric direction in double precision.
static void rays() {
    const auto direction = [](float x, float y, float w) {
        x /= w;
        y /= w;
        const float z = 1.f/w;
        const float r = 1.f/std::sqrt(x*x + y*y + z*z);
        return Vec3{x*r,y*r,z*r};
    };
    unsigned ordinary{}, corrected{};
    double max_ordinary{}, max_corrected{}, max_unguarded{};
    for (float near : {.01f,.1f,2.f}) for (float far : {100.f,1000.f,100000.f})
        for (float x : {-1.01f,0.f,.875f}) for (float y : {-.618f, .01f, .531f}) {
            const float w0 = 1.f/far, wd = 1.f/near - w0;
            const auto original = direction(x,y,w0);
            for (float d : {0.f,1e-7f,.25f,.5f,.99f,1.f}) {
                const auto substituted = direction(x,y,w0 + d*wd);
                max_unguarded = std::max(max_unguarded, length(substituted - original));
                const float operand = w0 < 0 && d > 0 ? d : 0;
                max_ordinary = std::max(max_ordinary, length(direction(x,y,w0 + operand*wd) - original));
                ++ordinary;
            }
        }
    assert(max_ordinary == 0 && max_unguarded < 1e-6);
    for (int height : {23,40}) for (float slope : {0.f, .25f, -.25f}) {
        kphoto::View v{};
        v.position[1] = height * int64_t(kFixedOne);
        v.fov = float(kPi/3);
        v.near_plane = .1f;
        v.far_plane = 1000;
        v.rotation[0] = v.rotation[3] = std::sqrt(.5f);
        kphoto::Cut cut{true, 2.6f, 0, 0, 0, slope, -slope};
        Perspective p{0, 16.f/9, v.near_plane, v.far_plane, v.fov, {}, 0, 1};
        Projection built{};
        assert(project(p,v,cut,built));
        const auto& m = built.description.matrix;
        const float d = 1 - m[10] - m[14]/height; // pixel at the floor
        for (auto next : {Vec3{2./(1920*m[0]),0,1},Vec3{0,2./(1080*m[5]),1}}) {
            const float x = float(next.x), y = float(next.y);
            const float w0 = (1 - m[10] - x*m[2] - y*m[6])/m[14];
            const auto original = direction(x,y,w0);
            assert(original.z < 0 && d > 0 && d < 1);
            const float operand = w0 < 0 && d > 0 ? d : 0;
            const auto fixed = direction(x,y,w0 - operand/m[14]);
            assert(fixed.z > 0);
            max_corrected = std::max(max_corrected, length(fixed - next * (1/length(next))));
            ++corrected;
        }
    }
    assert(max_corrected < 1e-6);
    std::printf("neighbour rays: %u ordinary (guarded %.8g, unguarded %.8g), %u reversed to forward at 23 and 40 m (error %.8g)\n",
                ordinary,max_ordinary,max_unguarded,corrected,max_corrected);
}

int main() {
    projection();
    ramp();
    detail_parameters();
    rays();
}

// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Greeneye0 (The Worst Map Mod 1.5.0, oblique cut, lighting and terrain radii)
// Value-only part of the primary view. The photo reader independently predicts the same matrix.
#pragma once
#include "cam_math.h"
#include "photo_link.h"
#include <algorithm>
#include <cmath>
#include <cstddef>
#include <cstring>
#include <limits>

namespace kcam::level {
// render.sceneDraw#sceneProjection in the qualified primary frame.
// Kind 0 and kind 4 share the turn and reverse fields. Only the first 73 bytes are read.
struct Perspective {
    uint32_t kind;
    float aspect, near_plane, far_plane, fov;
    uint8_t other[48];
    uint32_t turn;
    uint8_t reverse;
};
struct alignas(16) Matrix {
    uint32_t kind;
    float matrix[16];
    uint32_t turn;
    uint8_t reverse;
};
// kiln-game-value: sigdb qualified/render.primary_frame measures the projection descriptor and its flags.
static_assert(offsetof(Perspective, turn) == 68 && offsetof(Matrix, reverse) == 72 && sizeof(Matrix) == 80);
struct Projection {
    Matrix description{};
    float near_value{};
};

inline bool same_lens(const Perspective& p, const kphoto::View& v) {
    return !p.kind && !v.kind && p.turn <= 3 && p.reverse <= 1 && p.aspect > 0 && std::isfinite(p.aspect) &&
           p.near_plane == v.near_plane && p.far_plane == v.far_plane && p.fov == v.fov &&
           v.near_plane > 0 && v.near_plane < v.far_plane && std::isfinite(v.far_plane) && v.fov > 0 && v.fov < kPi;
}

// The normal points into the room. Work relative to the supplied point in
// double precision, including at distant positions and with large rises.
struct Plane {
    Vec3 inward;
    double above, below;
};
inline Plane plane(const kphoto::View& v, const kphoto::Cut& cut) {
    const double y = fixed_to_metres(v.position[1]);
    if (!cut.rise_x && !cut.rise_z)
        return {{0,-1,0}, y - cut.height, std::max(0., double(cut.height) - cut.floor)};
    const Vec3 slope{cut.rise_x, -1, cut.rise_z};
    const Vec3 n = slope * (1. / length(slope));
    const auto inside = [&](double x, double world_y, double z) {
        return n.x * (x - cut.point_x) + n.y * (world_y - cut.height) + n.z * (z - cut.point_z);
    };
    return {n, -inside(fixed_to_metres(v.position[0]), y, fixed_to_metres(v.position[2])),
            std::max(0., inside(cut.floor_x, cut.floor, cut.floor_z))};
}

inline bool project(const Perspective& p, const kphoto::View& v, const kphoto::Cut& cut, Projection& out) {
    if (!cut.enabled || !same_lens(p, v)) return false;
    const auto [inward, h, floor] = plane(v, cut);
    if (!(h > 1)) return false;
    Quat inverse{-v.rotation[0], -v.rotation[1], -v.rotation[2], v.rotation[3]};
    if (!engine_unit(&inverse)) return false;
    const Vec3 n = rotate(inverse, inward);
    const float sy = 1.f / std::tan(p.fov * .5f), sx = sy / p.aspect;
    if (!(sx > 0 && sy > 0 && std::isfinite(sx) && std::isfinite(sy))) return false;

    // In view space the kept half is n.point - h >= 0. Its largest value divided
    // by W over the frustum is at the opposite far corner (W = view Z).
    // A smaller positive scale keeps that corner too. Leave depth headroom for
    // lighting, easing from close rooms to the overview bias of one half.
    const double corner = n.z + std::abs(n.x) / sx + std::abs(n.y) / sy - h / p.far_plane;
    const double distance = (h + floor) / std::max(.05, n.z);
    const double bias = .1 + .4 * std::clamp((distance - 22) / 18, 0., 1.);
    double scale = corner > 0 ? 1 / corner : 1;
    if (n.z > .05) scale = std::min(scale, (1 - bias) / n.z);

    // Hand over forward depth. The game itself turns XY and, when requested,
    // takes W - Z. The cut therefore always lands on the near boundary.
    auto& d = out.description;
    d = {};
    d.kind = 4;
    d.turn = p.turn;
    d.reverse = p.reverse;
    auto& m = d.matrix;
    m[0] = sx;
    m[5] = sy;
    m[11] = 1;
    m[2] = float(n.x * scale);
    m[6] = float(n.y * scale);
    m[10] = float(n.z * scale);
    m[14] = float(-h * scale);
    for (float f : m) if (!std::isfinite(f)) return false;

    // The primary pass uses near / reversed depth to locate lights. Match
    // the floor at the nearest of the middle and the top and bottom edges.
    // With no supplied floor the reference surface is the cut itself.
    double want = p.far_plane;
    for (double y : {0., 1. / sy, -1. / sy}) {
        const double down = n.z + y * n.y;
        if (down <= .05) continue;
        const double z = (h + floor) / down;
        const double near_value = z - floor * scale;
        if (near_value > 0) want = std::min(want, near_value);
    }
    out.near_value = float(want) < p.far_plane && float(want) > 0 ? float(want) : p.near_plane;
    return true;
}

inline bool matches(const Projection& built, const float (&m)[16]) {
    const auto& d = built.description;
    for (int c = 0; c < 16; c += 4) {
        float a[4];
        std::memcpy(a, d.matrix + c, sizeof a);
        for (uint32_t i = 0; i < d.turn; ++i) {
            std::swap(a[0], a[1]);
            a[1] = -a[1];
        }
        if (d.reverse) a[2] = a[3] - a[2];
        for (int i = 0; i < 4; ++i)
            if (!(std::abs(m[c+i] - a[i]) <= 1e-5f * std::max(1.f, std::abs(a[i])))) return false;
    }
    return true;
}

// render.sceneMesher copies this 40-byte argument. The two
// later vectors and last word are independent of the fixed-point focus.
struct Parameters { float radii[3]; uint8_t rest[28]; };
// kiln-game-value: record render.primary_frame (27410447), SceneMesher argument copy.
static_assert(sizeof(Parameters) == 40);
inline bool raise_radii(Parameters& params, float requested, bool remote) {
    if (!requested && !remote) return false;
    auto& r = params.radii;
    if (!(r[0] > 0 && r[0] <= r[1] && r[1] <= r[2] && r[2] < 1000)) return false;
    const double base = requested ? requested : 80.;
    const double ratios[] = {1., 208./80, 256./80};
    bool changed = false;
    for (int i = 0; i < 3; ++i) {
        const float raised = float(std::min(base * ratios[i], double((std::numeric_limits<float>::max)())));
        if (raised > r[i]) r[i] = raised, changed = true;
    }
    return changed;
}
} // namespace kcam::level

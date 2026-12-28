// SPDX-License-Identifier: MIT
// kiln.ui: what a second view of the world is asked for, checked, and the lens the game gets for it (since 1.0). Pure; host
// test tests/second_view_test.cpp.
//
// Two ways to say what the eye sees. A rotation and an angle: the game's own straight lens. Or the four corners of an opening
// (a door, a window, a screen on a wall): then every point of the picture belongs on the opening, however the eye stands to
// it, and nothing is drawn that the opening hides. The game has straight lenses only, so it looks straight at the opening's
// plane through the smallest one of the picture's shape that covers it (it leaves out by that lens what cannot be seen), and
// the two matrices that draw the world get the opening's own part of it.
#pragma once
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>

#include "render_math.h"
#include "services/kiln_render.h"

namespace kui::wview {

inline constexpr float kWidest = 10.f;        // the tangent of a lens' half: about 168 degrees; wider ones become this
inline constexpr float kNearest = 0.01f;      // the eye's distance to the opening's plane, metres
// kiln-game-value: not a game value: Kiln's own bound for a place a mod hands in
inline constexpr double kFarthest = 1e6;      // the world is a few kilometres; the game's terrain numbers end here
inline constexpr uint32_t kSmallest = 256;    // of a picture and of the part that is drawn
inline constexpr uint32_t kEvery = 3, kMostEvery = 600;
inline constexpr float kBudget = 1.5f;

// One drawing's camera.
struct Shot {
    double position[3]{};
    float rotation[4]{0, 0, 0, 1};
    float fov = 0, aspect = 1;
    float near_plane = 0, far_plane = 0;  // 0: the game's own
    bool tilted = false;
    float sx = 1, sy = 1;       // tilted: how much smaller than the straight lens the opening is (what m[0] and m[5] are divided by)
    float shift[2]{};           // tilted: m[8] and m[9], with the sign the picture's middle has to the straight lens' middle
};

namespace lens {
inline void cross(const double a[3], const double b[3], double out[3]) {
    out[0] = a[1] * b[2] - a[2] * b[1];
    out[1] = a[2] * b[0] - a[0] * b[2];
    out[2] = a[0] * b[1] - a[1] * b[0];
}
inline double dot(const double a[3], const double b[3]) { return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]; }
inline bool unit(double v[3]) {
    const double n = std::sqrt(dot(v, v));
    if (!(n > 1e-6) || !std::isfinite(n)) return false;
    for (int i = 0; i != 3; ++i) v[i] /= n;
    return true;
}
// The rotation that turns x, y and z into these three, as the game keeps it (x y z w).
inline void quaternion(const double x[3], const double y[3], const double z[3], float out[4]) {
    double q[4];
    const double t = x[0] + y[1] + z[2];
    if (t > 0) {
        const double s = 2 * std::sqrt(t + 1);
        q[3] = s / 4, q[0] = (y[2] - z[1]) / s, q[1] = (z[0] - x[2]) / s, q[2] = (x[1] - y[0]) / s;
    } else if (x[0] > y[1] && x[0] > z[2]) {
        const double s = 2 * std::sqrt(1 + x[0] - y[1] - z[2]);
        q[3] = (y[2] - z[1]) / s, q[0] = s / 4, q[1] = (y[0] + x[1]) / s, q[2] = (z[0] + x[2]) / s;
    } else if (y[1] > z[2]) {
        const double s = 2 * std::sqrt(1 + y[1] - x[0] - z[2]);
        q[3] = (z[0] - x[2]) / s, q[0] = (y[0] + x[1]) / s, q[1] = s / 4, q[2] = (z[1] + y[2]) / s;
    } else {
        const double s = 2 * std::sqrt(1 + z[2] - x[0] - y[1]);
        q[3] = (x[1] - y[0]) / s, q[0] = (z[0] + x[2]) / s, q[1] = (z[1] + y[2]) / s, q[2] = s / 4;
    }
    for (int i = 0; i != 4; ++i) out[i] = float(q[i]);
}
}  // namespace lens

// The opening seen from `eye`. False: the corners are no opening, or the eye is in its plane or behind it.
inline bool through(const double eye[3], const double (&corner)[4][3], float aspect, Shot* out) {
    double right[3], up[3], forward[3];
    for (int i = 0; i != 3; ++i) {
        right[i] = corner[1][i] - corner[0][i];
        up[i] = corner[3][i] - corner[0][i];
    }
    if (!lens::unit(right) || !lens::unit(up)) return false;
    lens::cross(right, up, forward);
    if (!lens::unit(forward)) return false;
    lens::cross(forward, right, up);
    double l = 1e9, r = -1e9, b = 1e9, t = -1e9;
    for (const auto& c : corner) {
        const double d[3] = {c[0] - eye[0], c[1] - eye[1], c[2] - eye[2]};
        const double z = lens::dot(d, forward);
        if (!(z >= kNearest)) return false;
        const double x = std::clamp(lens::dot(d, right) / z, -double(kWidest), double(kWidest));
        const double y = std::clamp(lens::dot(d, up) / z, -double(kWidest), double(kWidest));
        l = std::min(l, x), r = std::max(r, x), b = std::min(b, y), t = std::max(t, y);
    }
    if (!(r - l > 1e-4) || !(t - b > 1e-4)) return false;
    double w = std::max(std::fabs(l), std::fabs(r)), h = std::max(std::fabs(b), std::fabs(t));
    if (w < h * aspect) w = h * aspect;
    else h = w / aspect;
    std::memcpy(out->position, eye, sizeof out->position);
    lens::quaternion(right, up, forward, out->rotation);
    out->fov = float(2 * std::atan(h));
    out->aspect = aspect;
    out->tilted = true;
    out->sx = float((r - l) / (2 * w));
    out->sy = float((t - b) / (2 * h));
    out->shift[0] = float(-(r + l) / (r - l));
    out->shift[1] = float(-(t + b) / (t - b));
    return true;
}

// The game's straight matrix (column by column, x y z w; the depth in the fourth of the third) becomes the opening's.
inline bool tilt(const Shot& s, float m[16]) {
    if (!s.tilted || !(s.sx > 0) || !(s.sy > 0) || !(std::fabs(m[11]) > 0) || m[8] != 0 || m[9] != 0) return false;
    m[0] /= s.sx;
    m[5] /= s.sy;
    m[8] = s.shift[0] * m[11];
    m[9] = s.shift[1] * m[11];
    return true;
}

template <class T> bool within(T v, T least, T most) { return v >= least && v <= most; }  // false for what is no number

// What a mod handed in, with Kiln's own numbers where it left 0, and the camera from it. False: refused.
inline bool settle(const KilnRenderView& in, uint32_t width, uint32_t height, KilnRenderView* out, Shot* shot) {
    KilnRenderView v = in;
    if (v.size < sizeof v || (v.flags & ~15u) || v.reserved || (v.features & ~uint32_t(KILN_RENDER_VIEW_ALL)) || width < kSmallest ||
        height < kSmallest) return false;
    v.size = sizeof v;
    auto& content = v.content;
    if ((content.omit & ~7u) || !std::isfinite(content.object_range) || content.object_range < 0 ||
        !std::isfinite(content.actor_range) || content.actor_range < 0) return false;
    if (!content.objects) content.objects = 256;
    if (!content.actors) content.actors = 96;
    if (!content.parts) content.parts = 24;
    if (!content.object_range) content.object_range = 160;
    if (!content.actor_range) content.actor_range = 120;
    if (!v.every) v.every = kEvery;
    if (v.budget_ms == 0) v.budget_ms = kBudget;
    if (v.scale == 0) v.scale = 1;
    if (!within(v.every, 1u, kMostEvery) || !within(v.budget_ms, 0.05f, 1000.f) || !within(v.scale, 0.01f, 1.f) ||
        !within(v.shadow_maps, 1u, 6u) || !within(v.shadow_size, 256u, 4096u) || v.shadow_quality > 3 || v.light_shadows > 4 || v.fog > 3 ||
        v.occlusion > 2 || !within(v.occlusion_scale, 0.25f, 1.f) || v.reflections > 3 || v.water > 3 || !within(v.detail[0], 1.f, 10000.f) ||
        !within(v.detail[1], v.detail[0], 10000.f) || !within(v.detail[2], v.detail[1], 10000.f)) return false;
    if (!(v.near_plane == 0 || within(v.near_plane, 0.001f, 100000.f)) || !(v.far_plane == 0 || within(v.far_plane, 0.01f, 100000.f)) ||
        (v.near_plane && v.far_plane && !(v.near_plane < v.far_plane))) return false;
    if ((v.features & (KILN_RENDER_VIEW_FOG | KILN_RENDER_VIEW_WATER | KILN_RENDER_VIEW_CONTACT_SHADOWS)) && !(v.features & KILN_RENDER_VIEW_SHADOWS))
        return false;
    for (double p : v.position)
        if (!within(p, -kFarthest, kFarthest)) return false;
    Shot s;
    const float aspect = float(width) / float(height);
    if (v.flags & KILN_RENDER_VIEW_CORNERS) {
        for (const auto& c : v.corners)
            for (double p : c)
                if (!within(p, -kFarthest, kFarthest)) return false;
        if (!through(v.position, v.corners, aspect, &s)) return false;
    } else {
        double n = 0;
        for (float q : v.rotation) n += double(q) * q;
        if (!within(n, 0.5, 2.0) || !within(v.fov, 0.02f, 2.95f)) return false;
        n = std::sqrt(n);
        for (int i = 0; i != 4; ++i) s.rotation[i] = v.rotation[i] = float(v.rotation[i] / n);
        std::memcpy(s.position, v.position, sizeof s.position);
        s.fov = v.fov;
        s.aspect = aspect;
    }
    s.near_plane = v.near_plane;
    s.far_plane = v.far_plane;
    *out = v;
    *shot = s;
    return true;
}

}  // namespace kui::wview

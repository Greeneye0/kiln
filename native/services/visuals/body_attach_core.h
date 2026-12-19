// SPDX-License-Identifier: MIT
// gate: binder visuals (held items on an unevenly scaled body, the game-free part: the slot matrix split and the WorldTransform bytes body_attach.cpp's link hands it)
// kiln.visuals held items on an unevenly scaled body (body-width-attach; docs/re/character-editor-body.md 3.8): the pure
// part, host-tested (tests/body_attach_test.cpp).
//  - similar: the slot's 3x3 is a rotation times one scale (rows orthogonal, equal lengths) within kShearTol. The game's
//    split is exact there, so such a slot is never touched: the item stays byte for byte the game's.
//  - game_split: speed/SlotToWorld's split as the client does it (C 27410447 0xfa45d0's main path, read): z from row 2,
//    y from z x row 0, x from y x z, scale the row lengths. For the tests: it is what the game draws today.
//  - attach_split: Kiln's split of a sheared slot. The orientation is the matrix's y-first orthonormal basis: y along
//    row 1 (the hand's sheared y axis, the line the fingers close around and a held weapon's grip and blade follow; the
//    sword's mesh runs along +y from the grip at its origin), x in the plane of rows 0 and 1, z = x cross y. The scale is
//    the matrix's uniform part, the cube root of its determinant: the holder's mean scale times the bone's and the
//    item's own, the same whatever the bone's angle (row lengths would make the item pulse as the hand turns).
//  - fix_slot_world: the link's work on the WorldTransform SlotToWorld wrote (the position stays the game's).
//  - uneven: the holder scan's test of a drawn scale.
//  - Scan: when the client program scans the holders and whether the link is wanted.
#pragma once
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>

namespace kattach {

// kiln-game-value: not a game value: relative tolerance of the similarity and evenness tests (squared row lengths and
// row dot products against the longest squared row; scale axes against the largest). An animated slot of a uniformly
// scaled holder is a similarity to ~1e-6 in float; an axis ratio of 1.0001 changes the game's split by under 0.01 degree.
inline constexpr float kShearTol = 1e-4f;
// kiln-game-value: not a game value: client steps between holder scans while the link is off (a holder drawn with
// unequal axes is found within this many steps), steps between scans while it is on, clean scans in a row before it is
// unlinked, and steps a scan may stay unanswered (no holder in the world) before it counts as clean
inline constexpr uint32_t kScanIdle = 20, kScanLinked = 60, kCleanScans = 3, kScanWait = 60;

struct V3 {
    float x, y, z;
};
inline V3 row(const float* m, int k) { return V3{m[3 * k], m[3 * k + 1], m[3 * k + 2]}; }
inline float dot(V3 a, V3 b) { return a.x * b.x + a.y * b.y + a.z * b.z; }
inline V3 cross(V3 a, V3 b) { return V3{a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x}; }
inline V3 mul(V3 a, float s) { return V3{a.x * s, a.y * s, a.z * s}; }
inline float len(V3 a) { return std::sqrt(dot(a, a)); }

inline bool finite9(const float* m) {
    for (int i = 0; i < 9; ++i)
        if (!std::isfinite(m[i])) return false;
    return true;
}

// The slot's 3x3 (rows x, y, z: m[0..8] of the packed 3x4) is a rotation times one scale within tol. Not finite or all
// rows zero: true (nothing for Kiln to do; the game's answer stays).
inline bool similar(const float* m, float tol = kShearTol) {
    if (!finite9(m)) return true;
    const V3 a = row(m, 0), b = row(m, 1), c = row(m, 2);
    const float na = dot(a, a), nb = dot(b, b), nc = dot(c, c);
    const float hi = std::max(na, std::max(nb, nc)), lo = std::min(na, std::min(nb, nc));
    if (!(hi > 0.f)) return true;
    const float t = tol * hi;
    return hi - lo <= t && std::fabs(dot(a, b)) <= t && std::fabs(dot(a, c)) <= t && std::fabs(dot(b, c)) <= t;
}

// Orthonormal right-handed rows (the unit axes' images) -> the quaternion (x, y, z, w) in the game's convention: its
// quaternion-to-rows (C 27410447 0x449f0, used by RenderTransformMatrix) gives row 0 = (1-2(y2+z2), 2(xy+wz), 2(xz-wy)),
// row 1 = (2(xy-wz), 1-2(x2+z2), 2(yz+wx)), row 2 = (2(xz+wy), 2(yz-wx), 1-2(x2+y2)).
inline void quat_from_rows(const V3 b[3], float q[4]) {
    const float t = b[0].x + b[1].y + b[2].z;
    float x, y, z, w;
    if (t > 0.f) {
        const float s = std::sqrt(t + 1.f) * 2.f;
        w = 0.25f * s, x = (b[1].z - b[2].y) / s, y = (b[2].x - b[0].z) / s, z = (b[0].y - b[1].x) / s;
    } else if (b[0].x > b[1].y && b[0].x > b[2].z) {
        const float s = std::sqrt(1.f + b[0].x - b[1].y - b[2].z) * 2.f;
        w = (b[1].z - b[2].y) / s, x = 0.25f * s, y = (b[1].x + b[0].y) / s, z = (b[2].x + b[0].z) / s;
    } else if (b[1].y > b[2].z) {
        const float s = std::sqrt(1.f + b[1].y - b[0].x - b[2].z) * 2.f;
        w = (b[2].x - b[0].z) / s, x = (b[1].x + b[0].y) / s, y = 0.25f * s, z = (b[2].y + b[1].z) / s;
    } else {
        const float s = std::sqrt(1.f + b[2].z - b[0].x - b[1].y) * 2.f;
        w = (b[0].y - b[1].x) / s, x = (b[2].x + b[0].z) / s, y = (b[2].y + b[1].z) / s, z = 0.25f * s;
    }
    const float n = std::sqrt(x * x + y * y + z * z + w * w);
    q[0] = x / n, q[1] = y / n, q[2] = z / n, q[3] = w / n;
}

// The game's quaternion-to-rows (C 0x449f0), for the tests and the drawn item's axes.
inline void rows_from_quat(const float q[4], V3 b[3]) {
    const float x = q[0], y = q[1], z = q[2], w = q[3];
    b[0] = V3{1.f - 2.f * (y * y + z * z), 2.f * (x * y + w * z), 2.f * (x * z - w * y)};
    b[1] = V3{2.f * (x * y - w * z), 1.f - 2.f * (x * x + z * z), 2.f * (y * z + w * x)};
    b[2] = V3{2.f * (x * z + w * y), 2.f * (y * z - w * x), 1.f - 2.f * (x * x + y * y)};
}

// speed/SlotToWorld's split (C 27410447 0xfa45d0, main path, read; the same code on every measured client): z = row 2
// normalised, y = normalise(z x row 0), x = normalise(y x z); scale k = |row k| with the sign of dot(axis k, row k).
// False where the game takes its degenerate branches (a row of length <= 1e-20), which Kiln never touches.
inline bool game_split(const float* m, float q[4], float s[3]) {
    const V3 r0 = row(m, 0), r1 = row(m, 1), r2 = row(m, 2);
    const float l0 = len(r0), l1 = len(r1), l2 = len(r2);
    if (!(l0 > 1e-20f) || !(l1 > 1e-20f) || !(l2 > 1e-20f)) return false;
    V3 b[3];
    b[2] = mul(r2, 1.f / l2);
    const V3 y = cross(b[2], r0);
    const float ly = len(y);
    if (!(ly > 1e-20f)) return false;
    b[1] = mul(y, 1.f / ly);
    const V3 x = cross(b[1], b[2]);
    b[0] = mul(x, 1.f / len(x));
    quat_from_rows(b, q);
    s[0] = dot(b[0], r0) < 0.f ? -l0 : l0;
    s[1] = dot(b[1], r1) < 0.f ? -l1 : l1;
    s[2] = dot(b[2], r2) < 0.f ? -l2 : l2;
    return true;
}

// Kiln's split of a slot matrix (see the header). False (the game's answer stays) when the matrix is not finite,
// mirrored or flat (determinant <= 0), or row 1 has no length.
inline bool attach_split(const float* m, float q[4], float s[3]) {
    if (!finite9(m)) return false;
    const V3 r0 = row(m, 0), r1 = row(m, 1), r2 = row(m, 2);
    const float det = dot(r0, cross(r1, r2));
    if (!(det > 0.f) || !std::isfinite(det)) return false;
    const float l1 = len(r1);
    if (!(l1 > 0.f)) return false;
    V3 b[3];
    b[1] = mul(r1, 1.f / l1);
    const V3 z = cross(r0, b[1]);
    const float lz = len(z);
    if (!(lz > 0.f) || !std::isfinite(lz)) return false;
    b[2] = mul(z, 1.f / lz);
    b[0] = cross(b[1], b[2]);
    quat_from_rows(b, q);
    const float u = static_cast<float>(std::cbrt(static_cast<double>(det)));
    s[0] = s[1] = s[2] = u;
    return true;
}

// The link (after SlotToWorld returned 1): wt is the WorldTransform it wrote, m the 3x4 it split, orient and scale the
// offsets of keen::WorldTransform.orientation (16 bytes) and .scale (12 bytes). A similar matrix is left alone (the game's
// split is exact there); a sheared one gets Kiln's orientation and scale. The orientation keeps the sign of the game's
// quaternion (the same rotation either way; RenderTransform interpolation then never takes the long way round).
// True when it wrote.
inline bool fix_slot_world(uint8_t* wt, const float* m, uint32_t orient, uint32_t scale) {
    if (similar(m)) return false;
    float q[4], s[3];
    if (!attach_split(m, q, s)) return false;
    float g[4];
    std::memcpy(g, wt + orient, sizeof g);
    if (q[0] * g[0] + q[1] * g[1] + q[2] * g[2] + q[3] * g[3] < 0.f)
        for (float& v : q) v = -v;
    std::memcpy(wt + orient, q, sizeof q);
    std::memcpy(wt + scale, s, sizeof s);
    return true;
}

// A drawn scale (keen::WorldTransform.scale) whose axes differ by more than tol of the largest: its slots are sheared.
inline bool uneven(const float s[3], float tol = kShearTol) {
    const float a = std::fabs(s[0]), b = std::fabs(s[1]), c = std::fabs(s[2]);
    if (!std::isfinite(a) || !std::isfinite(b) || !std::isfinite(c)) return false;
    const float hi = std::max(a, std::max(b, c)), lo = std::min(a, std::min(b, c));
    return hi - lo > tol * hi;
}

// When the holder scan runs and whether the link is wanted (the client world's Pre, main thread only). next() is called
// once per client step with the step number, the pass the scan program last finished and the holders it found then
// drawn unevenly; it returns the pass the program runs this step (0: none). want: link the tap.
struct Scan {
    bool want = false;
    uint64_t pending = 0, asked = 0, due = 0, passes = 0;
    uint32_t clean = 0;

    uint64_t next(uint64_t step, uint64_t ran, uint32_t found) {
        bool answered = pending && ran == pending;
        if (pending && !answered && step - asked >= kScanWait) {
            answered = true;  // no holder answered (none in the world): clean
            found = 0;
        }
        if (answered) {
            pending = 0;
            if (found) {
                want = true;
                clean = 0;
            } else if (++clean >= kCleanScans) {
                want = false;
                clean = 0;
            }
            due = step + (want ? kScanLinked : kScanIdle);
        }
        if (pending) return pending;  // asked, not answered yet: the program runs it this step
        if (step < due) return 0;
        pending = ++passes;
        asked = step;
        return pending;
    }
    void reset() { *this = Scan{}; }
};

}  // namespace kattach

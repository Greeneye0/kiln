// SPDX-License-Identifier: MIT
// Host tests for kiln.visuals held items on an unevenly scaled body (body_attach_core.h; docs/re/character-editor-body.md
// 3.8). They rebuild the game's chain for a held item as read on client 27410447 and run it with unequal holder axes:
//   holder draw matrix E = RenderTransformMatrix (C 0xfa29b0: quaternion rows (C 0x449f0) times the scale axes),
//   slot matrix M = bone x E (update_animation_graph_slots_2's row worker C 0x324b10 via C 0xea420), times the item's
//   ScaleComponent (C 0x325660), split by speed/SlotToWorld (C 0xfa4350 -> 0xfa45d0) into the item's position,
//   orientation and scale, the item then drawn with RenderTransformMatrix again.
// The sheared hand puts a point v of the item's own space at v x M (the skinned hand and the slot share M exactly). The
// tests measure how far the game's drawn item leaves that (the drift), and that Kiln's split puts the grip axis back on it
// while every similar slot stays byte for byte the game's.
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <initializer_list>
#include <limits>

#include "body_attach_core.h"

namespace {
using kattach::V3;

int g_fail = 0;
void check(bool ok, const char* what) {
    if (!ok) {
        std::fprintf(stderr, "FAIL: %s\n", what);
        ++g_fail;
    }
}

constexpr double kPi = 3.14159265358979323846;
float rad(float deg) { return static_cast<float>(deg * kPi / 180.0); }
float deg(float r) { return static_cast<float>(r * 180.0 / kPi); }

V3 add(V3 a, V3 b) { return V3{a.x + b.x, a.y + b.y, a.z + b.z}; }
V3 sub(V3 a, V3 b) { return V3{a.x - b.x, a.y - b.y, a.z - b.z}; }
// The angle between two directions; atan2 of the cross and dot products stays exact near 0 (acos of a float does not).
float angle(V3 a, V3 b) { return deg(std::atan2(kattach::len(kattach::cross(a, b)), kattach::dot(a, b))); }

// A rotation's quaternion (x, y, z, w) from yaw (about +y), pitch (about +x) and roll (about +z), in the game's convention.
void quat_ypr(float yaw, float pitch, float roll, float q[4]) {
    const float cy = std::cos(yaw / 2), sy = std::sin(yaw / 2), cp = std::cos(pitch / 2), sp = std::sin(pitch / 2),
                cr = std::cos(roll / 2), sr = std::sin(roll / 2);
    // q = qyaw * qpitch * qroll (Hamilton)
    const float a[4] = {0, sy, 0, cy}, b[4] = {sp, 0, 0, cp}, c[4] = {0, 0, sr, cr};
    auto mul = [](const float* l, const float* r, float* o) {
        o[0] = l[3] * r[0] + l[0] * r[3] + l[1] * r[2] - l[2] * r[1];
        o[1] = l[3] * r[1] - l[0] * r[2] + l[1] * r[3] + l[2] * r[0];
        o[2] = l[3] * r[2] + l[0] * r[1] - l[1] * r[0] + l[2] * r[3];
        o[3] = l[3] * r[3] - l[0] * r[0] - l[1] * r[1] - l[2] * r[2];
    };
    float t[4];
    mul(a, b, t);
    mul(t, c, q);
}

// RenderTransformMatrix's 3x3 (C 0xfa29b0): row k = the quaternion's row k times scale k.
void draw_matrix(const float q[4], const float s[3], V3 e[3]) {
    kattach::rows_from_quat(q, e);
    for (int k = 0; k < 3; ++k) e[k] = kattach::mul(e[k], s[k]);
}

// Row vector times 3x3 (rows e).
V3 vm(V3 v, const V3 e[3]) { return add(add(kattach::mul(e[0], v.x), kattach::mul(e[1], v.y)), kattach::mul(e[2], v.z)); }

struct Slot {
    float m[12];  // the packed 3x4 the step hands SlotToWorld (rows x, y, z, translation), times the item's scale
};

// The held item's slot: a hand bone (orientation qb, uniform bone scale bs, model-space translation tb) under a holder
// drawn with orientation qh and scale sh, times the item's own ScaleComponent si.
Slot slot(const float qb[4], float bs, V3 tb, const float qh[4], const float sh[3], float si) {
    V3 bone[3], e[3];
    const float bsc[3] = {bs, bs, bs};
    draw_matrix(qb, bsc, bone);
    draw_matrix(qh, sh, e);
    Slot out{};
    for (int k = 0; k < 3; ++k) {
        const V3 r = kattach::mul(vm(bone[k], e), si);
        out.m[3 * k] = r.x, out.m[3 * k + 1] = r.y, out.m[3 * k + 2] = r.z;
    }
    const V3 t = vm(tb, e);  // the translation is not times the ScaleComponent (0x325660 scales the 9 rotation floats)
    out.m[9] = t.x, out.m[10] = t.y, out.m[11] = t.z;
    return out;
}

// keen::WorldTransform: position int64[3] at 0 (2^32 per metre), orientation at 24, scale at 40 (56 bytes).
constexpr uint32_t kOrient = 24, kScale = 40, kWtSize = 56;
struct Wt {
    alignas(8) uint8_t b[kWtSize];
};

// SlotToWorld (C 0xfa4350) into a WorldTransform with the origin at 0: position from the translation, the split's
// orientation and scale.
bool slot_to_world(const Slot& s, Wt* wt) {
    float q[4], sc[3];
    if (!kattach::game_split(s.m, q, sc)) return false;
    std::memset(wt->b, 0xCD, sizeof wt->b);
    for (int i = 0; i < 3; ++i) {
        const int64_t p = static_cast<int64_t>(s.m[9 + i] * 4294967296.0f);
        std::memcpy(wt->b + 8 * i, &p, 8);
    }
    std::memcpy(wt->b + kOrient, q, 16);
    std::memcpy(wt->b + kScale, sc, 12);
    return true;
}

// The item as drawn from a WorldTransform: its axes (RenderTransformMatrix) and the grip at its position.
struct Drawn {
    V3 axis[3];
    V3 pos;
};
Drawn drawn(const Wt& wt) {
    float q[4], s[3];
    std::memcpy(q, wt.b + kOrient, 16);
    std::memcpy(s, wt.b + kScale, 12);
    Drawn d{};
    draw_matrix(q, s, d.axis);
    int64_t p[3];
    std::memcpy(p, wt.b, sizeof p);
    d.pos = V3{static_cast<float>(p[0] / 4294967296.0), static_cast<float>(p[1] / 4294967296.0),
               static_cast<float>(p[2] / 4294967296.0)};
    return d;
}

// Visuals_Sword_20's model (9e39ca13-...): LOD0 y from -0.2229 to 1.1761 (the blade along +y, the grip at the origin).
constexpr float kBladeTip = 1.1761f, kPommel = -0.2229f;
// The hand bone's model-space height in an idle stance (assumed: a 1.8 m character's hand at 0.95 m).
constexpr float kHandHeight = 0.95f;

struct Pose {
    const char* name;
    float yaw, pitch, roll;  // the hand bone's orientation in model space (degrees)
};
// Bone y axis (the grip line) pointing forward (+z) and down by the pitch; several rolls and a turned wrist.
const Pose kPoses[] = {
    {"blade 20 deg down", 0, 90 + 20, 0},  {"blade 45 deg down", 0, 90 + 45, 0}, {"blade 70 deg down", 0, 90 + 70, 0},
    {"45 down, wrist rolled 30", 0, 135, 30}, {"turned 60, 30 down", 60, 120, 15}, {"blade up 30", 0, 60, -20},
};
const float kHolderYaws[] = {0.f, 37.f, -120.f};

struct Scale {
    float s[3];
};
const Scale kScales[] = {{{1.4f, 1.f, 1.4f}}, {{0.8f, 1.2f, 0.8f}}, {{1.3f, 0.75f, 1.3f}}, {{1.3f, 1.2f, 1.3f}},
                         {{1.f, 1.f, 1.f}},    {{0.75f, 0.75f, 0.75f}}, {{0.8f, 0.8f, 0.8f}}, {{1.3f, 1.3f, 1.3f}}};

bool uniform(const float s[3]) { return s[0] == s[1] && s[1] == s[2]; }

// The worst grip-axis tilt (degrees) of the game's and Kiln's drawn item against the sheared hand over every pose, holder
// turn and item scale; checks the fix's invariants on the way.
void chain_case(const Scale& sc, float* game_worst, float* kiln_worst) {
    *game_worst = *kiln_worst = 0;
    const bool even = uniform(sc.s);
    for (const Pose& p : kPoses)
        for (float yaw : kHolderYaws)
            for (float si : {1.f, 1.25f}) {
                float qb[4], qh[4];
                quat_ypr(rad(p.yaw), rad(p.pitch), rad(p.roll), qb);
                quat_ypr(rad(yaw), 0, 0, qh);
                const Slot s = slot(qb, 1.f, V3{0.2f, kHandHeight, 0.1f}, qh, sc.s, si);
                Wt game{};
                check(slot_to_world(s, &game), "the game's split takes the slot");
                Wt fixed = game;
                const bool wrote = kattach::fix_slot_world(fixed.b, s.m, kOrient, kScale);
                check(wrote == !even, even ? "a uniformly scaled holder's slot is left alone"
                                           : "a sheared slot gets Kiln's orientation and scale");
                if (even) {
                    check(std::memcmp(fixed.b, game.b, kWtSize) == 0, "uniform: the WorldTransform stays byte for byte");
                    check(kattach::similar(s.m), "uniform: the slot is a similarity");
                }
                check(std::memcmp(fixed.b, game.b, kOrient) == 0, "the position (the hand bone's) stays the game's");
                const V3 hand_y = kattach::row(s.m, 1);  // the sheared hand's grip line
                const Drawn g = drawn(game), k = drawn(fixed);
                *game_worst = std::fmax(*game_worst, angle(g.axis[1], hand_y));
                *kiln_worst = std::fmax(*kiln_worst, angle(k.axis[1], hand_y));
                check(kattach::len(sub(g.pos, k.pos)) == 0.f, "the grip point is where the game puts it");
                if (!even) {
                    // Kiln's orientation: orthonormal, right-handed, its sign kept next to the game's
                    float q[4], gq[4];
                    std::memcpy(q, fixed.b + kOrient, 16);
                    std::memcpy(gq, game.b + kOrient, 16);
                    V3 b[3];
                    kattach::rows_from_quat(q, b);
                    const float det3 = kattach::dot(b[0], kattach::cross(b[1], b[2]));
                    check(std::fabs(det3 - 1.f) < 1e-4f, "Kiln's basis is a rotation");
                    check(q[0] * gq[0] + q[1] * gq[1] + q[2] * gq[2] + q[3] * gq[3] >= 0.f,
                          "Kiln's quaternion keeps the game's sign");
                    // x in the plane of the hand's x and y rows
                    check(std::fabs(kattach::dot(b[0], kattach::cross(kattach::row(s.m, 0), hand_y))) <
                              1e-4f * kattach::len(kattach::cross(kattach::row(s.m, 0), hand_y)),
                          "Kiln's x axis stays in the plane of the hand's x and y");
                    // uniform scale: the holder's mean scale times the bone's and the item's
                    float out[3];
                    std::memcpy(out, fixed.b + kScale, 12);
                    const float want = std::cbrt(sc.s[0] * sc.s[1] * sc.s[2]) * si;
                    check(out[0] == out[1] && out[1] == out[2] && std::fabs(out[0] - want) < 1e-4f * want,
                          "Kiln's scale is the uniform part (cube root of the determinant)");
                }
            }
}

void drift_before_and_after() {
    std::printf("  holder scale        game: worst grip-axis tilt   Kiln: worst tilt\n");
    for (const Scale& sc : kScales) {
        float g = 0, k = 0;
        chain_case(sc, &g, &k);
        std::printf("  (%.2f, %.2f, %.2f)   %8.3f deg                %8.5f deg\n", sc.s[0], sc.s[1], sc.s[2], g, k);
        if (uniform(sc.s)) {
            check(g < 0.01f && k < 0.01f, "uniform scale: no drift, before or after");
        } else {
            check(g > 2.f, "unequal axes: the game's split tilts the item off the hand (the reported fault)");
            check(k < 0.01f, "unequal axes: Kiln's split keeps the grip line on the hand");
        }
    }
}

// The two measured cases (requiredfield, 0.2.0-dev.33.17, World.SetTransformScale on a dedicated server) and the drop
// they describe. Assumed: the hand bone at 0.95 m model height (so the grip at 0.95 x Y in the world), the sword's blade
// 1.1761 m along the bone's y axis, which points forward and 20 or 45 degrees down.
void measured_cases() {
    struct Case {
        float s[3];
        const char* said;
    };
    const Case cases[] = {{{1.3f, 0.75f, 1.3f}, "far lower than the hand, down by the feet"},
                          {{1.3f, 1.2f, 1.3f}, "slightly low; the fist just above the grip"},
                          {{0.75f, 0.75f, 0.75f}, "uniform 0.75: stays in the hand"},
                          {{0.8f, 0.8f, 0.8f}, "uniform 0.8: stays in the hand"}};
    float drop45[4] = {};
    int i = 0;
    std::printf("  measured case                        pitch grip h  tip h: sheared hand  game    Kiln   game tip off  Kiln tilt\n");
    for (const Case& c : cases) {
        for (float pitch : {20.f, 45.f}) {
            float qb[4], qh[4];
            quat_ypr(0, rad(90 + pitch), 0, qb);
            quat_ypr(0, 0, 0, qh);
            const Slot s = slot(qb, 1.f, V3{0.2f, kHandHeight, 0.1f}, qh, c.s, 1.f);
            Wt game{};
            check(slot_to_world(s, &game), "measured: the game's split takes the slot");
            Wt fixed = game;
            (void)kattach::fix_slot_world(fixed.b, s.m, kOrient, kScale);
            const Drawn g = drawn(game), k = drawn(fixed);
            const V3 grip = g.pos;
            const V3 tip_hand = add(grip, kattach::mul(kattach::row(s.m, 1), kBladeTip));  // the sheared hand's line
            const V3 tip_game = add(grip, kattach::mul(g.axis[1], kBladeTip));
            const V3 tip_kiln = add(grip, kattach::mul(k.axis[1], kBladeTip));
            const float off = kattach::len(sub(tip_game, tip_hand));
            const float tilt = angle(k.axis[1], kattach::row(s.m, 1));
            std::printf("  %-36s %4.0f  %6.3f  %8.3f            %6.3f  %6.3f  %8.3f m    %8.5f deg\n", c.said, pitch,
                        grip.y, tip_hand.y, tip_game.y, tip_kiln.y, off, tilt);
            check(std::fabs(grip.y - kHandHeight * c.s[1]) < 1e-4f, "measured: the grip sits at the hand bone's height");
            check(tilt < 0.01f, "measured: Kiln's blade leaves the grip along the hand's line");
            // the pommel stays in the fist side of the grip (no flip)
            check(kattach::dot(add(grip, kattach::mul(k.axis[1], kPommel)), kattach::row(s.m, 1)) <
                      kattach::dot(grip, kattach::row(s.m, 1)),
                  "measured: Kiln's pommel stays behind the grip");
            if (pitch == 45.f) drop45[i] = tip_hand.y - tip_game.y;
        }
        ++i;
    }
    check(drop45[0] > 0.3f, "X/Z 1.3, Y 0.75: the game's blade tip drops far below the hand's line (by the feet)");
    check(drop45[1] > 0.03f && drop45[1] < 0.2f, "X/Z 1.3, Y 1.2: the game's blade tip is a little low");
    check(drop45[0] > drop45[1], "the drop grows as Y falls below X/Z");
    check(std::fabs(drop45[2]) < 1e-4f && std::fabs(drop45[3]) < 1e-4f, "uniform 0.75 and 0.8: no drop");
}

void quaternion_round_trip() {
    // every branch of quat_from_rows: identity, half turns about each axis, and a spread of rotations
    const float cases[][3] = {{0, 0, 0},     {180, 0, 0},   {0, 180, 0},   {0, 0, 180},   {90, 90, 0},
                              {170, -60, 20}, {-45, 135, 75}, {10, 179, -179}, {-170, 5, 95}};
    for (const auto& c : cases) {
        float q[4], r[4];
        quat_ypr(rad(c[0]), rad(c[1]), rad(c[2]), q);
        V3 b[3], b2[3];
        kattach::rows_from_quat(q, b);
        kattach::quat_from_rows(b, r);
        kattach::rows_from_quat(r, b2);
        float err = 0;
        for (int k = 0; k < 3; ++k) err = std::fmax(err, kattach::len(sub(b[k], b2[k])));
        check(err < 1e-5f, "quat_from_rows inverts the game's quaternion-to-rows");
        check(std::fabs(r[0] * r[0] + r[1] * r[1] + r[2] * r[2] + r[3] * r[3] - 1.f) < 1e-5f, "a unit quaternion");
    }
}

// The convention Kiln writes in is the game's draw: rows_from_quat against C 27410447 0x449f0's stores, as literals (row 0
// at +0, row 1 at +0x10, row 2 at +0x20; e.g. +4 = 2(xy + wz), +0x10 = 2(xy - wz), +0x24 = 2(yz - wx)). The round trip
// above cannot see a transposed convention; these values can.
void game_quaternion_convention() {
    const float h = std::sqrt(0.5f);
    struct Case {
        float q[4];
        float rows[9];
    };
    const Case cases[] = {
        {{0, h, 0, h}, {0, 0, -1, 0, 1, 0, 1, 0, 0}},   // a quarter turn about +y: x goes to -z
        {{h, 0, 0, h}, {1, 0, 0, 0, 0, 1, 0, -1, 0}},   // about +x: y goes to +z
        {{0, 0, h, h}, {0, 1, 0, -1, 0, 0, 0, 0, 1}},   // about +z: x goes to +y
        {{0.1f, 0.2f, 0.3f, 0.92736185f},
         {0.74f, 0.5964171f, -0.3109447f, -0.5164171f, 0.8f, 0.3054724f, 0.4309447f, -0.0654724f, 0.9f}},
    };
    for (const Case& c : cases) {
        V3 b[3];
        kattach::rows_from_quat(c.q, b);
        float err = 0;
        for (int k = 0; k < 3; ++k)
            err = std::fmax(err, kattach::len(sub(b[k], V3{c.rows[3 * k], c.rows[3 * k + 1], c.rows[3 * k + 2]})));
        check(err < 1e-5f, "rows_from_quat is the game's quaternion-to-rows (C 0x449f0)");
        float r[4];
        kattach::quat_from_rows(b, r);
        const float d = std::fabs(r[0] * c.q[0] + r[1] * c.q[1] + r[2] * c.q[2] + r[3] * c.q[3]);
        check(std::fabs(d - 1.f) < 1e-5f, "quat_from_rows gives the game's quaternion back (either sign)");
    }
}

void game_split_on_similar() {
    // the rebuilt split is exact on a similarity (the game's own uniform case)
    float qb[4], qh[4];
    quat_ypr(rad(30), rad(120), rad(-40), qb);
    quat_ypr(rad(75), 0, 0, qh);
    const float s3[3] = {1.3f, 1.3f, 1.3f};
    const Slot s = slot(qb, 1.1f, V3{0, 1, 0}, qh, s3, 0.9f);
    float q[4], sc[3], kq[4], ks[3];
    check(kattach::game_split(s.m, q, sc) && kattach::attach_split(s.m, kq, ks), "both splits take a similarity");
    V3 g[3], k[3];
    kattach::rows_from_quat(q, g);
    kattach::rows_from_quat(kq, k);
    float err = 0;
    for (int i = 0; i < 3; ++i) err = std::fmax(err, kattach::len(sub(g[i], k[i])));
    check(err < 1e-5f, "on a similarity the two splits agree (Kiln never runs there anyway)");
    check(std::fabs(sc[0] - 1.3f * 1.1f * 0.9f) < 1e-4f && std::fabs(ks[0] - sc[0]) < 1e-4f, "the scale is the one scale");
}

void refusals() {
    Wt wt{};
    std::memset(wt.b, 0x5A, sizeof wt.b);
    const Wt before = wt;
    // mirrored (determinant < 0) and sheared: the game's answer stays
    const float mirror[12] = {-1.3f, 0, 0, 0.3f, 0.75f, 0, 0, 0, 1.3f, 0, 0, 0};
    check(!kattach::similar(mirror), "a mirrored sheared slot is not a similarity");
    check(!kattach::fix_slot_world(wt.b, mirror, kOrient, kScale), "a mirrored slot is left to the game");
    const float flat[12] = {1.3f, 0, 0, 0, 0, 0, 0, 0, 1.3f, 0, 0, 0};
    check(!kattach::fix_slot_world(wt.b, flat, kOrient, kScale), "a flat slot is left to the game");
    float nan[12] = {1.3f, 0, 0, 0, 0.75f, 0, 0, 0, 1.3f, 0, 0, 0};
    nan[4] = std::numeric_limits<float>::quiet_NaN();
    check(kattach::similar(nan) && !kattach::fix_slot_world(wt.b, nan, kOrient, kScale), "a NaN slot is left to the game");
    const float zero[12] = {};
    check(kattach::similar(zero) && !kattach::fix_slot_world(wt.b, zero, kOrient, kScale), "a zero slot is left alone");
    check(std::memcmp(wt.b, before.b, sizeof wt.b) == 0, "refused slots write nothing");
    // tolerance: 1.00001 on one axis is the game's (its split is off by far less than 0.01 degree there)
    const float near[12] = {1.00001f, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0};
    check(kattach::similar(near), "an axis ratio of 1.00001 counts as uniform");
}

void uneven_scales() {
    const float one[3] = {1, 1, 1}, big[3] = {1.3f, 1.3f, 1.3f}, wide[3] = {1.3f, 0.75f, 1.3f},
                tall[3] = {0.8f, 1.2f, 0.8f}, near[3] = {1.00001f, 1, 1}, mirror[3] = {-1, 1, 1},
                nan[3] = {1, std::numeric_limits<float>::quiet_NaN(), 1}, flat[3] = {1, 1, 1.4f};
    check(!kattach::uneven(one) && !kattach::uneven(big), "uniform scales are even");
    check(kattach::uneven(wide) && kattach::uneven(tall) && kattach::uneven(flat), "unequal axes are uneven");
    check(!kattach::uneven(near), "1.00001 is even");
    check(!kattach::uneven(mirror), "a mirror with equal lengths is even (its slots are not sheared)");
    check(!kattach::uneven(nan), "NaN is never counted");
}

void scan_plan() {
    kattach::Scan s;
    uint64_t step = 1, ran = 0, pass = 0, scans = 0;
    // idle: one scan right away, then every kScanIdle steps, nothing found
    for (; step <= 200; ++step) {
        const uint64_t p = s.next(step, ran, 0);
        if (p && p != pass) ++scans, pass = p;
        if (p) ran = p;  // the program runs it this step
    }
    check(!s.want && scans >= 200 / (kattach::kScanIdle + 1) && scans <= 200 / kattach::kScanIdle + 1,
          "idle: a scan every kScanIdle steps, no link");
    // a holder drawn unevenly: the next answered scan wants the link
    uint32_t found = 3;
    const uint64_t start = step;
    while (!s.want && step < start + 2 * kattach::kScanIdle + 2) {
        const uint64_t p = s.next(step++, ran, found);
        if (p) ran = p;
    }
    check(s.want && step - start <= kattach::kScanIdle + 2, "an uneven holder links within kScanIdle steps");
    // while linked: scans every kScanLinked steps; the holder leaves: unlinked after kCleanScans clean scans
    found = 0;
    const uint64_t left = step;
    while (s.want && step < left + 10 * kattach::kScanLinked) {
        const uint64_t p = s.next(step++, ran, found);
        if (p) ran = p;
    }
    check(!s.want && step - left <= (kattach::kCleanScans + 1) * kattach::kScanLinked + 2,
          "unlinked after kCleanScans clean scans");
    // a scan nobody answers (no holder in the world) counts as clean after kScanWait steps
    kattach::Scan t;
    t.want = true;
    uint64_t st = 1;
    while (t.want && st < 2000) (void)t.next(st++, 0, 0);
    check(!t.want, "unanswered scans count as clean");
    s.reset();
    check(!s.want && s.pending == 0 && s.passes == 0, "reset");
}

}  // namespace

int main() {
    std::printf("body-attach: the game's chain vs Kiln's split (grip-axis tilt against the sheared hand)\n");
    drift_before_and_after();
    measured_cases();
    quaternion_round_trip();
    game_quaternion_convention();
    game_split_on_similar();
    refusals();
    uneven_scales();
    scan_plan();
    if (g_fail) {
        std::fprintf(stderr, "body-attach: %d failure(s)\n", g_fail);
        return 1;
    }
    std::printf("body-attach: PASS\n");
    return 0;
}

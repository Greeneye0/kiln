// SPDX-License-Identifier: MIT
// gate: binder visuals (body proportions' game-free part: bone lengths laid into a pose and thickness into its matrices, through
// the pointers bone_layer.cpp hands it; tests/body_proportions_test.cpp)
// Lengths: a bone's factors scale where its CHILDREN sit: place' = place x (length, thickness, thickness) of the parent (X
// runs along a bone in this skeleton). The head is one block: its own two factors scale everything below it about it. Legs of
// another length move the hips so that the lower foot stays where the game put it.
// Thickness: in the model matrices, the bone's two axes across it (head and shoulders: all three). Nothing is inherited.
#pragma once
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>

#include "bone_clip_core.h"

namespace kbl {

constexpr uint32_t kJoints = kbc::kGameJoints;
constexpr uint32_t kMaxJoints = kbc::kMaxJoints;

// kiln-game-value: record the player character's skeleton (hierarchy 87b29df6): the pelvis, the head and its last bone, the
// shoulders, the two IK helpers at the knees, and each leg from hip to toe
constexpr uint32_t kPelvis = 1, kHead = 17, kHeadLast = 38, kShoulderL = 39, kShoulderR = 69, kFirstHelper = 100;
// kiln-game-value: record the same skeleton: hip, knee, ankle, toe of each leg
constexpr uint32_t kLegs[2][4] = {{2, 3, 4, 5}, {6, 7, 8, 9}};
// kiln-game-value: record the pose's arrays (the game's leaf at anim/PoseStackTop): 16 bytes a joint
constexpr uint32_t kFloats = 4;
// kiln-game-value: record the model matrices anim/PoseMatrices writes: four rows of four floats, the X, Y, Z axes and the place
constexpr uint32_t kMatrixFloats = 16;

// The top frame of a pose: per joint four floats of turn (x, y, z, w), of place and of size, and the hierarchy's parents.
struct Pose {
    float* turns = nullptr;
    float* places = nullptr;
    float* sizes = nullptr;
    const uint16_t* parents = nullptr;  // one per joint, 0xffff: none
};

// Each bone's factors of the game's length and thickness. All 1: nothing is touched.
struct Sizes {
    float length[kJoints];
    float thickness[kJoints];
    Sizes() {
        for (uint32_t i = 0; i < kJoints; ++i) length[i] = thickness[i] = 1.f;
    }
    // a thousand times a bone's length is no body: the line the files' readers draw too
    static bool usable(float f) { return f > 0.f && f <= 1000.f; }
    bool set(uint32_t joint, float l, float t) {
        if (!joint || joint >= kJoints || !usable(l) || !usable(t)) return false;
        length[joint] = l, thickness[joint] = t;
        return true;
    }
    bool any_length() const {
        for (uint32_t i = 0; i < kJoints; ++i)
            if (length[i] != 1.f) return true;
        return false;
    }
    bool any_thickness() const {
        for (uint32_t i = 0; i < kJoints; ++i)
            if (thickness[i] != 1.f) return true;
        return false;
    }
    bool any() const { return any_length() || any_thickness(); }
    // Whether the feet end up elsewhere, so that the hips have to follow them: the hips' own factors and the legs'.
    bool moves_feet() const {
        for (uint32_t i = kPelvis; i <= kLegs[1][3]; ++i)
            if (length[i] != 1.f || thickness[i] != 1.f) return true;
        return false;
    }
};

// A parent that comes before its child, else none: the game lays a hierarchy out parents first.
inline bool has_parent(const uint16_t* parents, uint32_t joint) { return parents[joint] < joint; }

inline kbc::Quat conj(const kbc::Quat& q) { return {-q.x, -q.y, -q.z, q.w}; }

inline kbc::Vec3 rotate(const kbc::Quat& q, const kbc::Vec3& v) {
    const kbc::Quat p = kbc::mul(kbc::mul(q, {v.x, v.y, v.z, 0}), conj(q));
    return {p.x, p.y, p.z};
}

inline kbc::Quat turn_of(const Pose& p, uint32_t j) {
    const float* t = p.turns + size_t{j} * kFloats;
    return kbc::normalized({t[0], t[1], t[2], t[3]});
}
inline kbc::Vec3 place_of(const Pose& p, uint32_t j) {
    const float* t = p.places + size_t{j} * kFloats;
    return {t[0], t[1], t[2]};
}
inline void set_place(const Pose& p, uint32_t j, const kbc::Vec3& v) {
    float* t = p.places + size_t{j} * kFloats;
    t[0] = v.x, t[1] = v.y, t[2] = v.z;
}

// Where a leg's toe is in the pelvis' parent's frame.
inline kbc::Vec3 toe_of(const Pose& p, const uint32_t (&leg)[4]) {
    kbc::Vec3 at = place_of(p, kPelvis);
    kbc::Quat turn = turn_of(p, kPelvis);
    for (uint32_t j : leg) {
        const kbc::Vec3 step = rotate(turn, place_of(p, j));
        at = {at.x + step.x, at.y + step.y, at.z + step.z};
        turn = kbc::mul(turn, turn_of(p, j));
    }
    return at;
}

inline float length_of(const kbc::Vec3& v) { return std::sqrt(v.x * v.x + v.y * v.y + v.z * v.z); }

// Lengths into the pose. `hips_follow`, 0 to 1: how far the legs' new length moves the hips. 1 standing, walking and
// swimming, 0 while the game has put the hips on something (a seat, a mount, a bed, a wall), and between them on the way.
inline void apply_lengths(const Pose& p, const Sizes& s, float hips_follow) {
    if (!s.any()) return;  // the game's pose, bit for bit
    float toe_y[2] = {}, before[2] = {};
    for (int side = 0; side < 2; ++side) {
        toe_y[side] = toe_of(p, kLegs[side]).y;
        for (int i = 1; i < 4; ++i) before[side] += length_of(place_of(p, kLegs[side][i]));
    }

    bool under_head[kJoints] = {};
    for (uint32_t c = 1; c < kJoints; ++c)
        under_head[c] = has_parent(p.parents, c) && (p.parents[c] == kHead || under_head[p.parents[c]]);

    // The head's block, from the places as the game gave them: where each bone below it sits in the head's own frame,
    // scaled there, and given back to its parent.
    if (s.length[kHead] != 1.f || s.thickness[kHead] != 1.f) {
        kbc::Quat turn[kJoints];
        kbc::Vec3 at[kJoints], to[kJoints];
        for (uint32_t c = kHead + 1; c < kJoints; ++c) {
            if (!under_head[c]) continue;
            const uint32_t up = p.parents[c];
            const kbc::Vec3 step = rotate(turn[up], place_of(p, c));  // turn[head] is the identity, at[head] is 0
            at[c] = {at[up].x + step.x, at[up].y + step.y, at[up].z + step.z};
            turn[c] = kbc::mul(turn[up], turn_of(p, c));
            to[c] = {at[c].x * s.length[kHead], at[c].y * s.thickness[kHead], at[c].z * s.thickness[kHead]};
            set_place(p, c, rotate(conj(turn[up]), {to[c].x - to[up].x, to[c].y - to[up].y, to[c].z - to[up].z}));
        }
    }

    for (uint32_t c = 1; c < kFirstHelper; ++c) {
        if (!has_parent(p.parents, c) || under_head[c]) continue;
        const uint32_t up = p.parents[c];
        if (s.length[up] == 1.f && s.thickness[up] == 1.f) continue;
        const kbc::Vec3 v = place_of(p, c);
        set_place(p, c, {v.x * s.length[up], v.y * s.thickness[up], v.z * s.thickness[up]});
    }

    if (!(hips_follow > 0)) return;
    const int low = toe_y[1] < toe_y[0] ? 1 : 0;  // the foot that stands
    float after = 0;
    for (int i = 1; i < 4; ++i) after += length_of(place_of(p, kLegs[low][i]));
    const float ratio = before[low] > 1e-6f ? after / before[low] : 1.f;
    const kbc::Vec3 hips = place_of(p, kPelvis);
    // A foot above its hip stands on nothing (a roll, a somersault): longer legs would push the hips into the ground there.
    // Where the foot passes the hip's height the legs' length makes no difference, so nothing jumps.
    const float hip_y = hips.y + rotate(turn_of(p, kPelvis), place_of(p, kLegs[low][0])).y;
    const float rise = toe_y[low] < hip_y ? toe_of(p, kLegs[low]).y - toe_y[low] : 0.f;
    if (ratio == 1.f && rise == 0.f) return;
    set_place(p, kPelvis, kbc::lerp(hips, {hips.x * ratio, hips.y - rise, hips.z * ratio}, kbc::unit_range(hips_follow)));
}

// The whole body's size, about the character's feet: the size of the joints nothing is above. A model matrix is the joint's
// own times its parent's, so everything below follows, and what hangs on the body's slots too.
inline void apply_height(const Pose& p, float height) {
    if (height == 1.f) return;
    for (uint32_t j = 0; j < kJoints; ++j) {
        if (has_parent(p.parents, j)) continue;
        for (uint32_t i = 0; i < 3; ++i) {
            p.places[size_t{j} * kFloats + i] *= height;
            p.sizes[size_t{j} * kFloats + i] *= height;
        }
    }
}

// The thickness a pose's matrices get: one factor per joint, and whether it takes the bone's own axis too.
struct Thickness {
    uint32_t joints = 0;  // of the hierarchy the pose was made with; another count: left alone
    float factor[kMaxJoints];
    bool round[kMaxJoints];  // all three axes
};

inline bool in_head(uint32_t joint) { return joint >= kHead && joint <= kHeadLast; }
inline bool round_joint(uint32_t joint) { return in_head(joint) || joint == kShoulderL || joint == kShoulderR; }

// `own_parents`: of the bones after the player's (numbers in the set's skeleton), for a pose of a mod's bone set; the
// ones under the head take the head's factor, the others stay. Null and joints == kJoints: the player's own pose.
inline bool thickness_of(const Sizes& s, uint32_t joints, const uint16_t* own_parents, Thickness& out) {
    if (joints < kJoints || joints > kMaxJoints || (joints > kJoints && !own_parents)) return false;
    out.joints = joints;
    bool head[kMaxJoints] = {};
    for (uint32_t j = 0; j < kJoints; ++j) {
        out.factor[j] = s.thickness[j];
        out.round[j] = round_joint(j);
        head[j] = in_head(j);
    }
    bool any = s.any_thickness();
    for (uint32_t j = kJoints; j < joints; ++j) {
        const uint16_t up = own_parents[j - kJoints];
        head[j] = up < j && head[up];
        out.factor[j] = head[j] ? s.thickness[kHead] : 1.f;
        out.round[j] = head[j];
    }
    return any;
}

// The axis rows of each joint's model matrix times its factor. The place row stays.
inline void thicken(float* matrices, const Thickness& t) {
    for (uint32_t j = 0; j < t.joints; ++j) {
        const float f = t.factor[j];
        if (f == 1.f) continue;
        float* m = matrices + size_t{j} * kMatrixFloats;
        for (uint32_t row = t.round[j] ? 0 : 1; row < 3; ++row)
            for (uint32_t i = 0; i < 3; ++i) m[row * kFloats + i] *= f;
    }
}

}  // namespace kbl

// SPDX-License-Identifier: MIT
// Pure host-testable layout verification and 3x3 transform retargeting for client AnimationGraphSlotComponent.
//
// In enshrouded.exe (verified on 598f0973...), client ECS runs:
//   #605 update_animation_graph_slots_2 (0x3202b0 -> 0x324b10)
//   #608 client_entity_attachment       (0x309200)
//   #609 slot_attachment                (0x31c300 -> 0x3254f0)
//
// #605 builds AnimationGraphSlotComponent from the entity's RenderTransform.transform (old_tf):
//   origin        = old_tf.position (3 x int64 32.32 fixed-point metres)
//   localSlots[i] = W_old * B_i     (48-byte keen::float3x4 = 4 columns of float3)
// where W_old has translation (0, 0, 0) relative to origin and upper-left 3x3
//   M_old = R(old_tf.orientation) * diag(old_tf.scale)
// with right-handed column-major quaternion rotation R(x, y, z, w) (0x449f0 + 0xfa28e0).
//
// When #608 snaps RenderTransform.transform from old_tf to new_tf, every column k in {0, 1, 2, 3}
// of localSlots[i] equals M_old * B_i.col[k]. Multiplying all 4 columns by D = M_new * inv(M_old)
// and setting origin = new_tf.position produces the exact AnimationGraphSlotComponent that #605
// would have written had it run after #608.
#pragma once
#include <bit>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <limits>
#include <string>

#include "ai_target_layout.h"
#include "services/kiln_types.h"

namespace kw::client_attachment_slots {

constexpr double kMinDeterminant = 1e-12;
constexpr double kMinQuatNormSq = 1e-24;
constexpr uint32_t kMaxSlots = 64;
constexpr uint32_t kMaxComponentBytes = 1u << 20;

struct WorldTransformData {
    int64_t position[3]{0, 0, 0};
    float orientation[4]{0.0f, 0.0f, 0.0f, 1.0f};  // x, y, z, w
    float scale[3]{1.0f, 1.0f, 1.0f};
};

struct SlotComponentLayout {
    uint32_t render_transform_size = 0;
    uint32_t rt_pos_offset[3]{0, 0, 0};
    uint32_t rt_quat_offset = 0;
    uint32_t rt_scale_offset = 0;
    uint32_t rt_copy_size = 0;

    uint32_t anim_slot_size = 0;
    uint32_t anim_slot_hash = 0;
    uint32_t slots_initialized_offset = 0;
    uint32_t origin_offset[3]{0, 0, 0};
    uint32_t local_slots_offset = 0;
    uint32_t slot_stride = 0;
    uint32_t slot_count = 0;
    uint32_t col_offset[4]{0, 12, 24, 36};
    bool valid = false;
};

// Column-major 3x3 matrix: col[c][r] is column c, row r.
struct Mat3 {
    double col[3][3]{};
};

enum class RetargetStatus : uint8_t {
    Noop = 0,
    Updated = 1,
    Invalid = 2,
    OriginMismatch = 3,
    Faulted = 4,
};

struct RetargetDelta {
    RetargetStatus status = RetargetStatus::Noop;
    bool linear_changed = false;
    int64_t new_position[3]{0, 0, 0};
    Mat3 delta{};
};

inline bool world_transform_equal(const WorldTransformData& a, const WorldTransformData& b) {
    return std::memcmp(a.position, b.position, sizeof(a.position)) == 0 &&
           std::memcmp(a.orientation, b.orientation, sizeof(a.orientation)) == 0 &&
           std::memcmp(a.scale, b.scale, sizeof(a.scale)) == 0;
}

inline bool world_transform_linear_equal(const WorldTransformData& a, const WorldTransformData& b) {
    return std::memcmp(a.orientation, b.orientation, sizeof(a.orientation)) == 0 &&
           std::memcmp(a.scale, b.scale, sizeof(a.scale)) == 0;
}

inline bool origin_matches_position(const int64_t origin[3], const int64_t position[3]) {
    return origin[0] == position[0] && origin[1] == position[1] && origin[2] == position[2];
}

inline uint64_t valid_slot_mask(uint32_t slot_count) {
    if (slot_count == 0) return 0;
    return slot_count >= 64 ? ~uint64_t{0} : ((uint64_t{1} << slot_count) - 1u);
}

inline bool decode_render_transform(const uint8_t* bytes, uint32_t size, const SlotComponentLayout& layout,
                                    WorldTransformData* out) {
    if (!bytes || !out || !layout.valid || size < layout.rt_copy_size) return false;
    WorldTransformData tf{};
    for (unsigned i = 0; i < 3; ++i)
        std::memcpy(&tf.position[i], bytes + layout.rt_pos_offset[i], sizeof(tf.position[i]));
    std::memcpy(tf.orientation, bytes + layout.rt_quat_offset, sizeof(tf.orientation));
    std::memcpy(tf.scale, bytes + layout.rt_scale_offset, sizeof(tf.scale));
    *out = tf;
    return true;
}

inline bool read_slot_header(const uint8_t* bytes, uint32_t size, const SlotComponentLayout& layout,
                             uint64_t* out_mask, int64_t out_origin[3]) {
    if (!bytes || !out_mask || !out_origin || !layout.valid || size < layout.anim_slot_size) return false;
    std::memcpy(out_mask, bytes + layout.slots_initialized_offset, sizeof(*out_mask));
    for (unsigned i = 0; i < 3; ++i)
        std::memcpy(&out_origin[i], bytes + layout.origin_offset[i], sizeof(out_origin[i]));
    return true;
}

inline bool mat3_is_finite(const Mat3& m) {
    for (int c = 0; c < 3; ++c)
        for (int r = 0; r < 3; ++r)
            if (!std::isfinite(m.col[c][r])) return false;
    return true;
}

// Right-handed column-major M = R(q) * diag(s), matching enshrouded.exe 0x449f0 and 0xfa28e0.
// Normalizes q in double precision so slightly drifted or unnormalized quaternions stay proper rotations.
inline bool quat_scale_to_mat3(const float q[4], const float s[3], Mat3* out) {
    if (!q || !s || !out) return false;
    for (int i = 0; i < 4; ++i)
        if (!std::isfinite(q[i])) return false;
    for (int i = 0; i < 3; ++i)
        if (!std::isfinite(s[i])) return false;

    const double qx = static_cast<double>(q[0]);
    const double qy = static_cast<double>(q[1]);
    const double qz = static_cast<double>(q[2]);
    const double qw = static_cast<double>(q[3]);
    const double norm_sq = qx * qx + qy * qy + qz * qz + qw * qw;
    if (!std::isfinite(norm_sq) || norm_sq <= kMinQuatNormSq) return false;

    const double inv_norm = 1.0 / std::sqrt(norm_sq);
    const double x = qx * inv_norm;
    const double y = qy * inv_norm;
    const double z = qz * inv_norm;
    const double w = qw * inv_norm;

    const double xx = 2.0 * x * x;
    const double yy = 2.0 * y * y;
    const double zz = 2.0 * z * z;
    const double xy = 2.0 * x * y;
    const double xz = 2.0 * x * z;
    const double yz = 2.0 * y * z;
    const double wx = 2.0 * w * x;
    const double wy = 2.0 * w * y;
    const double wz = 2.0 * w * z;

    const double sx = static_cast<double>(s[0]);
    const double sy = static_cast<double>(s[1]);
    const double sz = static_cast<double>(s[2]);

    Mat3 m{};
    m.col[0][0] = (1.0 - (yy + zz)) * sx;
    m.col[0][1] = (xy + wz) * sx;
    m.col[0][2] = (xz - wy) * sx;

    m.col[1][0] = (xy - wz) * sy;
    m.col[1][1] = (1.0 - (xx + zz)) * sy;
    m.col[1][2] = (yz + wx) * sy;

    m.col[2][0] = (xz + wy) * sz;
    m.col[2][1] = (yz - wx) * sz;
    m.col[2][2] = (1.0 - (xx + yy)) * sz;

    if (!mat3_is_finite(m)) return false;
    *out = m;
    return true;
}

inline double mat3_det(const Mat3& m) {
    const double* c0 = m.col[0];
    const double* c1 = m.col[1];
    const double* c2 = m.col[2];
    return c0[0] * (c1[1] * c2[2] - c1[2] * c2[1]) +
           c0[1] * (c1[2] * c2[0] - c1[0] * c2[2]) +
           c0[2] * (c1[0] * c2[1] - c1[1] * c2[0]);
}

inline bool mat3_invert(const Mat3& m, Mat3* out, double min_det = kMinDeterminant) {
    if (!out) return false;
    const double* c0 = m.col[0];
    const double* c1 = m.col[1];
    const double* c2 = m.col[2];

    const double r0[3] = {
        c1[1] * c2[2] - c1[2] * c2[1],
        c1[2] * c2[0] - c1[0] * c2[2],
        c1[0] * c2[1] - c1[1] * c2[0],
    };
    const double r1[3] = {
        c2[1] * c0[2] - c2[2] * c0[1],
        c2[2] * c0[0] - c2[0] * c0[2],
        c2[0] * c0[1] - c2[1] * c0[0],
    };
    const double r2[3] = {
        c0[1] * c1[2] - c0[2] * c1[1],
        c0[2] * c1[0] - c0[0] * c1[2],
        c0[0] * c1[1] - c0[1] * c1[0],
    };

    const double det = c0[0] * r0[0] + c0[1] * r0[1] + c0[2] * r0[2];
    if (!std::isfinite(det) || std::abs(det) <= min_det) return false;

    const double inv_det = 1.0 / det;
    Mat3 inv{};
    for (int col = 0; col < 3; ++col) {
        inv.col[col][0] = r0[col] * inv_det;
        inv.col[col][1] = r1[col] * inv_det;
        inv.col[col][2] = r2[col] * inv_det;
    }
    if (!mat3_is_finite(inv)) return false;
    *out = inv;
    return true;
}

inline Mat3 mat3_mul(const Mat3& a, const Mat3& b) {
    Mat3 out{};
    for (int c = 0; c < 3; ++c) {
        for (int r = 0; r < 3; ++r) {
            out.col[c][r] = a.col[0][r] * b.col[c][0] +
                            a.col[1][r] * b.col[c][1] +
                            a.col[2][r] * b.col[c][2];
        }
    }
    return out;
}

inline bool mat3_mul_vec3(const Mat3& m, const float in[3], float out[3]) {
    const double x = in[0], y = in[1], z = in[2];
    for (unsigned row = 0; row < 3; ++row) {
        const double value = m.col[0][row] * x + m.col[1][row] * y + m.col[2][row] * z;
        if (!std::isfinite(value) || std::abs(value) > (std::numeric_limits<float>::max)()) return false;
        out[row] = static_cast<float>(value);
    }
    return true;
}

inline RetargetDelta compute_retarget_delta(const WorldTransformData& old_tf, const WorldTransformData& new_tf) {
    RetargetDelta result{};
    if (world_transform_equal(old_tf, new_tf)) {
        result.status = RetargetStatus::Noop;
        return result;
    }

    Mat3 m_old{};
    Mat3 inv_old{};
    Mat3 m_new{};
    if (!quat_scale_to_mat3(old_tf.orientation, old_tf.scale, &m_old) ||
        !mat3_invert(m_old, &inv_old, kMinDeterminant) ||
        !quat_scale_to_mat3(new_tf.orientation, new_tf.scale, &m_new)) {
        result.status = RetargetStatus::Invalid;
        return result;
    }

    result.new_position[0] = new_tf.position[0];
    result.new_position[1] = new_tf.position[1];
    result.new_position[2] = new_tf.position[2];

    if (world_transform_linear_equal(old_tf, new_tf)) {
        result.linear_changed = false;
        result.status = RetargetStatus::Updated;
        return result;
    }

    const Mat3 delta = mat3_mul(m_new, inv_old);
    if (!mat3_is_finite(delta)) {
        result.status = RetargetStatus::Invalid;
        return result;
    }
    result.delta = delta;
    result.linear_changed = true;
    result.status = RetargetStatus::Updated;
    return result;
}

// Pure POD function (no C++ destructors): safe to invoke directly inside a Windows __try / __except block.
inline RetargetStatus apply_retarget_delta(uint8_t* slot_bytes, uint32_t slot_size,
                                           const SlotComponentLayout& layout,
                                           const RetargetDelta& delta,
                                           const int64_t* expected_origin = nullptr) {
    if (delta.status != RetargetStatus::Updated) return delta.status;
    if (!slot_bytes || !layout.valid || slot_size < layout.anim_slot_size) return RetargetStatus::Invalid;

    uint64_t mask = 0;
    std::memcpy(&mask, slot_bytes + layout.slots_initialized_offset, sizeof(mask));
    uint64_t active = mask & valid_slot_mask(layout.slot_count);
    if (active == 0) return RetargetStatus::Noop;

    if (expected_origin) {
        int64_t current_origin[3]{};
        for (unsigned i = 0; i < 3; ++i)
            std::memcpy(&current_origin[i], slot_bytes + layout.origin_offset[i], sizeof(current_origin[i]));
        if (!origin_matches_position(current_origin, expected_origin)) return RetargetStatus::OriginMismatch;
    }

    if (delta.linear_changed) {
        // A finite scale delta can still overflow a float column. Stage the initialized
        // slots before changing any of them or moving their shared origin.
        float columns[kMaxSlots][4][3];
        for (uint64_t remaining = active; remaining; remaining &= remaining - 1u) {
            const unsigned idx = static_cast<unsigned>(std::countr_zero(remaining));
            const auto* slot_at = slot_bytes + layout.local_slots_offset + static_cast<size_t>(idx) * layout.slot_stride;
            for (unsigned col = 0; col < 4; ++col) {
                float in_col[3];
                std::memcpy(in_col, slot_at + layout.col_offset[col], sizeof(in_col));
                if (!mat3_mul_vec3(delta.delta, in_col, columns[idx][col])) return RetargetStatus::Invalid;
            }
        }
        while (active) {
            const unsigned idx = static_cast<unsigned>(std::countr_zero(active));
            active &= active - 1u;
            auto* slot_at = slot_bytes + layout.local_slots_offset + static_cast<size_t>(idx) * layout.slot_stride;
            for (unsigned col = 0; col < 4; ++col)
                std::memcpy(slot_at + layout.col_offset[col], columns[idx][col], sizeof(columns[idx][col]));
        }
    }
    for (unsigned i = 0; i < 3; ++i)
        std::memcpy(slot_bytes + layout.origin_offset[i], &delta.new_position[i], sizeof(delta.new_position[i]));

    return RetargetStatus::Updated;
}

inline RetargetStatus retarget_animation_graph_slots(uint8_t* slot_bytes, uint32_t slot_size,
                                                     const SlotComponentLayout& layout,
                                                     const WorldTransformData& old_tf,
                                                     const WorldTransformData& new_tf,
                                                     bool require_origin_match = false) {
    const RetargetDelta delta = compute_retarget_delta(old_tf, new_tf);
    if (delta.status != RetargetStatus::Updated) return delta.status;
    return apply_retarget_delta(slot_bytes, slot_size, layout, delta,
                                require_origin_match ? old_tf.position : nullptr);
}

// Verify RenderTransform and AnimationGraphSlotComponent layouts via kiln.types reflection.
inline bool read_layout(const KilnTypesApi* api, SlotComponentLayout* out, std::string* why = nullptr) {
    using namespace kw::aitarget::reflect;
    if (out) *out = SlotComponentLayout{};
    const auto fail = [&](const std::string& reason) {
        if (why) *why = reason;
        return false;
    };
    if (!out) return fail("null layout output");
    if (!api || api->header.size < offsetof(KilnTypesApi, type_field) + sizeof(api->type_field) ||
        !api->type_by_name || !api->type_info || !api->type_field)
        return fail("kiln.types is not loaded");

    const auto fits = [](size_t off, size_t width, size_t total) {
        return off <= total && width <= total - off;
    };
    const auto apart = [](size_t a, size_t an, size_t b, size_t bn) {
        return a + an <= b || b + bn <= a;
    };
    const auto check_float3 = [&](const Type& v, const char* what) -> bool {
        if (!v.handle || v.info.kind != KILN_TYPE_STRUCT || v.info.type_size != 12) {
            if (why) *why = std::string(what) + " is not a 12-byte float3 struct";
            return false;
        }
        const char* lanes[3] = {"x", "y", "z"};
        for (unsigned i = 0; i < 3; ++i) {
            Type lane;
            size_t lane_off = 0;
            if (!field(api, v, lanes[i], &lane_off, &lane) || lane_off != i * 4 ||
                !scalar(api, lane, KILN_TYPE_F32, 4)) {
                if (why) *why = std::string(what) + "." + lanes[i] + " is not a contiguous float32 lane";
                return false;
            }
        }
        return true;
    };
    const auto check_world_pos = [&](const Type& pos, size_t base, size_t total, const char* what,
                                     uint32_t out_off[3]) -> bool {
        if (!pos.handle || pos.info.kind != KILN_TYPE_STRUCT || pos.info.type_size < 24 ||
            !fits(base, pos.info.type_size, total)) {
            if (why) *why = std::string(what) + " is not a WorldPosition struct";
            return false;
        }
        const char* lanes[3] = {"x", "y", "z"};
        for (unsigned i = 0; i < 3; ++i) {
            Type lane;
            size_t lane_off = 0;
            if (!field(api, pos, lanes[i], &lane_off, &lane) || !scalar(api, lane, KILN_TYPE_S64, 8) ||
                !fits(lane_off, 8, pos.info.type_size) || !fits(base + lane_off, 8, total)) {
                if (why) *why = std::string(what) + "." + lanes[i] + " is not an int64 lane";
                return false;
            }
            out_off[i] = static_cast<uint32_t>(base + lane_off);
        }
        if (!apart(out_off[0], 8, out_off[1], 8) || !apart(out_off[0], 8, out_off[2], 8) ||
            !apart(out_off[1], 8, out_off[2], 8)) {
            if (why) *why = std::string(what) + " lanes overlap";
            return false;
        }
        return true;
    };

    SlotComponentLayout l{};

    // 1. keen::ecs::RenderTransform -> transform (keen::WorldTransform)
    const Type rt = named(api, "keen::ecs::RenderTransform");
    if (!rt.handle || rt.info.kind != KILN_TYPE_STRUCT || rt.info.type_size < 52 ||
        rt.info.type_size > kMaxComponentBytes)
        return fail("keen::ecs::RenderTransform is missing or has an unexpected size");
    l.render_transform_size = rt.info.type_size;

    Type wt;
    size_t wt_base = 0;
    if (!field(api, rt, "transform", &wt_base, &wt) || wt.info.kind != KILN_TYPE_STRUCT ||
        !fits(wt_base, wt.info.type_size, l.render_transform_size))
        return fail("RenderTransform.transform is not a reflected WorldTransform");

    Type pos;
    size_t pos_at = 0;
    if (!field(api, wt, "position", &pos_at, &pos) || !fits(pos_at, pos.info.type_size, wt.info.type_size))
        return fail("WorldTransform.position is missing");
    if (!check_world_pos(pos, wt_base + pos_at, l.render_transform_size, "WorldTransform.position", l.rt_pos_offset))
        return false;

    Type quat;
    size_t quat_at = 0;
    if (!field(api, wt, "orientation", &quat_at, &quat) || quat.info.kind != KILN_TYPE_STRUCT ||
        quat.info.type_size != 16 || !fits(quat_at, 16, wt.info.type_size) ||
        !fits(wt_base + quat_at, 16, l.render_transform_size))
        return fail("WorldTransform.orientation is not a 16-byte Quaternion struct");
    const char* q_names[4] = {"x", "y", "z", "w"};
    for (unsigned i = 0; i < 4; ++i) {
        Type lane;
        size_t lane_off = 0;
        if (!field(api, quat, q_names[i], &lane_off, &lane) || lane_off != i * 4 ||
            !scalar(api, lane, KILN_TYPE_F32, 4))
            return fail("WorldTransform.orientation is not contiguous (x, y, z, w) float32");
    }
    l.rt_quat_offset = static_cast<uint32_t>(wt_base + quat_at);

    Type scale;
    size_t scale_at = 0;
    if (!field(api, wt, "scale", &scale_at, &scale) || !fits(scale_at, 12, wt.info.type_size) ||
        !fits(wt_base + scale_at, 12, l.render_transform_size))
        return fail("WorldTransform.scale is missing");
    if (!check_float3(scale, "WorldTransform.scale")) return false;
    l.rt_scale_offset = static_cast<uint32_t>(wt_base + scale_at);

    for (unsigned i = 0; i < 3; ++i) {
        if (!apart(l.rt_pos_offset[i], 8, l.rt_quat_offset, 16) ||
            !apart(l.rt_pos_offset[i], 8, l.rt_scale_offset, 12))
            return fail("RenderTransform.transform fields overlap");
    }
    if (!apart(l.rt_quat_offset, 16, l.rt_scale_offset, 12))
        return fail("RenderTransform.transform orientation and scale overlap");

    uint32_t rt_end = l.rt_quat_offset + 16u;
    if (l.rt_scale_offset + 12u > rt_end) rt_end = l.rt_scale_offset + 12u;
    for (unsigned i = 0; i < 3; ++i)
        if (l.rt_pos_offset[i] + 8u > rt_end) rt_end = l.rt_pos_offset[i] + 8u;
    l.rt_copy_size = rt_end;

    // 2. keen::ecs::AnimationGraphSlotComponent (inherits AnimationGraphSlotComponentBase)
    const Type anim = named(api, "keen::ecs::AnimationGraphSlotComponent");
    if (!anim.handle || anim.info.kind != KILN_TYPE_STRUCT || anim.info.type_size < 80 ||
        anim.info.type_size > kMaxComponentBytes)
        return fail("keen::ecs::AnimationGraphSlotComponent is missing or has an unexpected size");
    l.anim_slot_size = anim.info.type_size;
    l.anim_slot_hash = anim.info.hash;

    Type mask_t;
    size_t mask_off = 0;
    if (!field(api, anim, "slotsInitialized", &mask_off, &mask_t) ||
        mask_t.info.type_size != 8 ||
        (mask_t.info.kind != KILN_TYPE_BITMASK64 && mask_t.info.kind != KILN_TYPE_U64) ||
        !fits(mask_off, 8, l.anim_slot_size))
        return fail("AnimationGraphSlotComponent.slotsInitialized is not an 8-byte bitmask64/uint64");
    l.slots_initialized_offset = static_cast<uint32_t>(mask_off);

    Type origin_t;
    size_t origin_off = 0;
    if (!field(api, anim, "origin", &origin_off, &origin_t))
        return fail("AnimationGraphSlotComponent.origin is missing");
    if (!check_world_pos(origin_t, origin_off, l.anim_slot_size, "AnimationGraphSlotComponent.origin", l.origin_offset))
        return false;

    Type slots_arr, slot_elem;
    size_t slots_off = 0, slot_count = 0;
    if (!field(api, anim, "localSlots", &slots_off, &slots_arr) ||
        !array_of(api, slots_arr, &slot_elem, &slot_count) ||
        slot_count == 0 || slot_count > kMaxSlots || slot_elem.info.type_size < 48 ||
        !fits(slots_off, slot_count * slot_elem.info.type_size, l.anim_slot_size))
        return fail("AnimationGraphSlotComponent.localSlots is not a StaticArray of float3x4");
    l.local_slots_offset = static_cast<uint32_t>(slots_off);
    l.slot_stride = slot_elem.info.type_size;
    l.slot_count = static_cast<uint32_t>(slot_count);

    const char* col_names[4] = {"x", "y", "z", "w"};
    for (unsigned col = 0; col < 4; ++col) {
        Type col_t;
        size_t col_off = 0;
        if (!field(api, slot_elem, col_names[col], &col_off, &col_t) ||
            !fits(col_off, 12, l.slot_stride))
            return fail("float3x4 column field is missing or out of bounds");
        if (!check_float3(col_t, "float3x4 column")) return false;
        l.col_offset[col] = static_cast<uint32_t>(col_off);
    }
    for (unsigned a = 0; a < 4; ++a)
        for (unsigned b = a + 1; b < 4; ++b)
            if (!apart(l.col_offset[a], 12, l.col_offset[b], 12))
                return fail("float3x4 columns overlap");

    const size_t slots_bytes = static_cast<size_t>(l.slot_count) * l.slot_stride;
    if (!apart(l.slots_initialized_offset, 8, l.local_slots_offset, slots_bytes))
        return fail("AnimationGraphSlotComponent slotsInitialized and localSlots overlap");
    for (unsigned i = 0; i < 3; ++i) {
        if (!apart(l.slots_initialized_offset, 8, l.origin_offset[i], 8) ||
            !apart(l.origin_offset[i], 8, l.local_slots_offset, slots_bytes))
            return fail("AnimationGraphSlotComponent origin overlaps slotsInitialized or localSlots");
    }

    l.valid = true;
    *out = l;
    if (why) why->clear();
    return true;
}

}  // namespace kw::client_attachment_slots

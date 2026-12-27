// SPDX-License-Identifier: MIT
// Pure host-testable math, scale/toggle state machine, and part registry for joint-attached creature hit shapes.
// Included by hit_shapes.cpp (production) and native/services/creatures/tests/hit_shapes_test.cpp (host tests).
#pragma once
#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <shared_mutex>
#include <string>
#include <string_view>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#include "services/kiln_creatures.h"
#include "services/kiln_hit_shapes_internal.h"
#include "services/kiln_world.h"

namespace kcr::hit_shapes {

constexpr double kFixedScale = 4294967296.0;  // 2^32 (32.32 fixed-point world metres)
constexpr uint32_t kMaxSkeletonJoints = 65535;  // kiln-game-value: not a game value: uint16_t joint index format bound
constexpr uint32_t kTransformBytes = 52;  // kiln-game-value: not a game value: what read/write_world_transform_bytes copy, checked against the component's size at run time
constexpr double kOffPartLeashMetresSq = 256.0;  // kiln-game-value: not a game value: how far (16 m) a part that is off may lie from its creature's joint before it is moved again
constexpr double kTeleportSnapMetresSq = 64.0;  // kiln-game-value: not a game value: Kiln teleport snap threshold (> 8 m in one step)

// Whether the program that moves the shapes can run: kiln.world took it (`accepted`), and by what program_info answered it
// waits for a world or runs in one. Refused by the world, faulted or skipped by the game: no shape follows a body.
inline bool program_can_run(bool accepted, KilnResult rc, uint32_t state) {
    return accepted && rc == KILN_OK && (state == KILN_PROGRAM_PENDING || state == KILN_PROGRAM_ACTIVE);
}

struct WorldTransformRaw {
    int64_t pos[3]{0, 0, 0};
    float rot[4]{0.0f, 0.0f, 0.0f, 1.0f};  // x, y, z, w
    float scale[3]{1.0f, 1.0f, 1.0f};
};
static_assert(sizeof(WorldTransformRaw) == 56, "aligned host struct; packed wire size is 52 bytes");  // kiln-game-value: not a game value: host scratch struct for unit tests and packed 52-byte transform copy

inline bool read_world_transform_bytes(const uint8_t* src, uint32_t size, WorldTransformRaw* out) {
    if (!src || !out || size < 52) return false;
    std::memcpy(out->pos, src + 0, 24);
    std::memcpy(out->rot, src + 24, 16);
    std::memcpy(out->scale, src + 40, 12);
    for (int i = 0; i < 4; ++i)
        if (!std::isfinite(out->rot[i])) return false;
    for (int i = 0; i < 3; ++i)
        if (!std::isfinite(out->scale[i])) return false;
    return true;
}

inline bool write_world_transform_bytes(uint8_t* dst, uint32_t size, const WorldTransformRaw& tf) {
    if (!dst || size < 52) return false;
    std::memcpy(dst + 0, tf.pos, 24);
    std::memcpy(dst + 24, tf.rot, 16);
    std::memcpy(dst + 40, tf.scale, 12);
    return true;
}

inline void normalize_quat(float q[4]) {
    const double n2 = double{q[0]} * q[0] + double{q[1]} * q[1] + double{q[2]} * q[2] + double{q[3]} * q[3];
    if (!std::isfinite(n2) || n2 <= 1e-24) {
        q[0] = q[1] = q[2] = 0.0f;
        q[3] = 1.0f;
        return;
    }
    const double inv = 1.0 / std::sqrt(n2);
    q[0] = static_cast<float>(q[0] * inv);
    q[1] = static_cast<float>(q[1] * inv);
    q[2] = static_cast<float>(q[2] * inv);
    q[3] = static_cast<float>(q[3] * inv);
}

// Right-handed Hamilton product a * b (xyzw).
inline void quat_mul(const float a[4], const float b[4], float out[4]) {
    const double ax = a[0], ay = a[1], az = a[2], aw = a[3];
    const double bx = b[0], by = b[1], bz = b[2], bw = b[3];
    out[0] = static_cast<float>(aw * bx + ax * bw + ay * bz - az * by);
    out[1] = static_cast<float>(aw * by - ax * bz + ay * bw + az * bx);
    out[2] = static_cast<float>(aw * bz + ax * by - ay * bx + az * bw);
    out[3] = static_cast<float>(aw * bw - ax * bx - ay * by - az * bz);
    normalize_quat(out);
}

// Rotates vector v by unit quaternion q (xyzw), matching right-handed column-major convention.
inline void quat_rotate(const float q[4], const double v[3], double out[3]) {
    const double qx = q[0], qy = q[1], qz = q[2], qw = q[3];
    const double tx = 2.0 * (qy * v[2] - qz * v[1]);
    const double ty = 2.0 * (qz * v[0] - qx * v[2]);
    const double tz = 2.0 * (qx * v[1] - qy * v[0]);
    out[0] = v[0] + qw * tx + (qy * tz - qz * ty);
    out[1] = v[1] + qw * ty + (qz * tx - qx * tz);
    out[2] = v[2] + qw * tz + (qx * ty - qy * tx);
}

// Extracts model-space (pos, unit quat) from a 64-byte column-major keen::float4x4 written by anim/ExportJoints:
//   col 0 = m[0..2] (+X), col 1 = m[4..6] (+Y), col 2 = m[8..10] (+Z), col 3 = m[12..14] (origin).
inline bool extract_joint_pose(const float m[16], float out_pos[3], float out_rot[4]) {
    if (!m || !out_pos || !out_rot) return false;
    for (int i = 0; i < 16; ++i)
        if (!std::isfinite(m[i])) return false;

    out_pos[0] = m[12];
    out_pos[1] = m[13];
    out_pos[2] = m[14];

    double c0[3] = {m[0], m[1], m[2]};
    double c1[3] = {m[4], m[5], m[6]};
    double c2[3] = {m[8], m[9], m[10]};

    const auto norm3 = [](const double v[3]) { return std::sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]); };
    const double l0 = norm3(c0);
    if (l0 <= 1e-8) {
        out_rot[0] = out_rot[1] = out_rot[2] = 0.0f;
        out_rot[3] = 1.0f;
        return true;
    }
    for (int i = 0; i < 3; ++i) c0[i] /= l0;

    // Gram-Schmidt orthogonalize c1 against c0.
    const double dot01 = c0[0] * c1[0] + c0[1] * c1[1] + c0[2] * c1[2];
    for (int i = 0; i < 3; ++i) c1[i] -= dot01 * c0[i];
    const double l1 = norm3(c1);
    if (l1 <= 1e-8) {
        out_rot[0] = out_rot[1] = out_rot[2] = 0.0f;
        out_rot[3] = 1.0f;
        return true;
    }
    for (int i = 0; i < 3; ++i) c1[i] /= l1;

    // Right-handed c2 = c0 x c1.
    c2[0] = c0[1] * c1[2] - c0[2] * c1[1];
    c2[1] = c0[2] * c1[0] - c0[0] * c1[2];
    c2[2] = c0[0] * c1[1] - c0[1] * c1[0];

    // R(row, col) = c_col[row]. Shepperd's method for rotation matrix -> unit quaternion (xyzw).
    const double r00 = c0[0], r01 = c1[0], r02 = c2[0];
    const double r10 = c0[1], r11 = c1[1], r12 = c2[1];
    const double r20 = c0[2], r21 = c1[2], r22 = c2[2];

    const double trace = r00 + r11 + r22;
    double qx, qy, qz, qw;
    if (trace > 0.0) {
        const double s = std::sqrt(trace + 1.0) * 2.0;
        qw = 0.25 * s;
        qx = (r21 - r12) / s;
        qy = (r02 - r20) / s;
        qz = (r10 - r01) / s;
    } else if (r00 > r11 && r00 > r22) {
        const double s = std::sqrt(1.0 + r00 - r11 - r22) * 2.0;
        qw = (r21 - r12) / s;
        qx = 0.25 * s;
        qy = (r01 + r10) / s;
        qz = (r02 + r20) / s;
    } else if (r11 > r22) {
        const double s = std::sqrt(1.0 + r11 - r00 - r22) * 2.0;
        qw = (r02 - r20) / s;
        qx = (r01 + r10) / s;
        qy = 0.25 * s;
        qz = (r12 + r21) / s;
    } else {
        const double s = std::sqrt(1.0 + r22 - r00 - r11) * 2.0;
        qw = (r10 - r01) / s;
        qx = (r02 + r20) / s;
        qy = (r12 + r21) / s;
        qz = 0.25 * s;
    }
    if (qw < 0.0) {
        qx = -qx;
        qy = -qy;
        qz = -qz;
        qw = -qw;
    }
    out_rot[0] = static_cast<float>(qx);
    out_rot[1] = static_cast<float>(qy);
    out_rot[2] = static_cast<float>(qz);
    out_rot[3] = static_cast<float>(qw);
    normalize_quat(out_rot);
    return true;
}

// Composes parent WorldTransform with an unscaled model-space joint frame -> child WorldTransform.
// The child inherits parent's scale so Jolt ScaledShape scales every shape offset & half-extent/radius cleanly.
inline void compose_child_transform(const WorldTransformRaw& parent, const float joint_pos[3],
                                    const float joint_rot[4], WorldTransformRaw* out) {
    float p_rot[4] = {parent.rot[0], parent.rot[1], parent.rot[2], parent.rot[3]};
    normalize_quat(p_rot);
    float j_rot[4] = {joint_rot[0], joint_rot[1], joint_rot[2], joint_rot[3]};
    normalize_quat(j_rot);

    const double sx = std::isfinite(parent.scale[0]) && parent.scale[0] > 1e-4f ? parent.scale[0] : 1.0;
    const double sy = std::isfinite(parent.scale[1]) && parent.scale[1] > 1e-4f ? parent.scale[1] : 1.0;
    const double sz = std::isfinite(parent.scale[2]) && parent.scale[2] > 1e-4f ? parent.scale[2] : 1.0;

    const double scaled_local[3] = {joint_pos[0] * sx, joint_pos[1] * sy, joint_pos[2] * sz};
    double world_off[3]{};
    quat_rotate(p_rot, scaled_local, world_off);

    for (int i = 0; i < 3; ++i)
        out->pos[i] = parent.pos[i] + static_cast<int64_t>(std::llround(world_off[i] * kFixedScale));
    quat_mul(p_rot, j_rot, out->rot);
    out->scale[0] = static_cast<float>(sx);
    out->scale[1] = static_cast<float>(sy);
    out->scale[2] = static_cast<float>(sz);
}

// True when every requested joint index lies strictly inside [0, pose_joint_count).
// anim/ExportJoints does not bounds-check indices, so we must verify against Pose.joint_count before calling it.
inline bool validate_pose_joint_indices(const uint16_t* joints, size_t count, uint64_t pose_joint_count) {
    if (!joints || count == 0 || pose_joint_count == 0 || pose_joint_count > kMaxSkeletonJoints) return false;
    for (size_t i = 0; i < count; ++i) {
        if (static_cast<uint64_t>(joints[i]) >= pose_joint_count) return false;
    }
    return true;
}

// True when a parent creature moved farther than sqrt(kTeleportSnapMetresSq) in a single step (teleport).
inline bool parent_teleported(const int64_t prev_pos[3], const int64_t cur_pos[3]) {
    const double dx = static_cast<double>(cur_pos[0] - prev_pos[0]) / kFixedScale;
    const double dy = static_cast<double>(cur_pos[1] - prev_pos[1]) / kFixedScale;
    const double dz = static_cast<double>(cur_pos[2] - prev_pos[2]) / kFixedScale;
    const double d2 = dx * dx + dy * dy + dz * dz;
    return !std::isfinite(d2) || d2 > kTeleportSnapMetresSq;
}

// Whether a part's transform is written in this step. Each write marks the part as changed, and the game then looks at it again for
// every player near; so a write that says nothing new is left out.
// - settles: a spawn, a switch to on, a teleport or a scale rebuild: always written.
// - now: the part's transform as the world has it in this step, not the one written last, because the game may have moved the part
//   since. Null when it could not be read: written.
// - off: the part has no collider, so nobody meets it where it lies. It is moved only when its creature got away from it: the game
//   removes what is left behind in an area that it unloads, and the part could then never be switched on again.
inline bool must_write_transform(const uint8_t* now, const WorldTransformRaw& next, bool off, bool settles) {
    if (settles || !now) return true;
    if (off) {
        WorldTransformRaw at{};
        if (!read_world_transform_bytes(now, kTransformBytes, &at)) return true;
        double d2 = 0.0;
        for (int i = 0; i < 3; ++i) {
            const double d = (static_cast<double>(next.pos[i]) - static_cast<double>(at.pos[i])) / kFixedScale;
            d2 += d * d;
        }
        return !(d2 <= kOffPartLeashMetresSq);
    }
    uint8_t want[kTransformBytes];
    write_world_transform_bytes(want, sizeof want, next);
    return std::memcmp(now, want, sizeof want) != 0;
}

inline bool scale_changed(float built_scale, float live_scale) {
    if (!std::isfinite(live_scale) || live_scale <= 1e-4f) return false;
    if (!std::isfinite(built_scale) || built_scale <= 1e-4f) return true;
    return std::fabs(live_scale - built_scale) > 1e-4f * std::max(1.0f, std::fabs(built_scale));
}

// Determines ServerToggleState.state for this step:
// - Disabled part: always false (Jolt body destroyed); updates built_scale so re-enabling builds directly at live_scale.
// - Enabled part whose live_scale differs from built_scale while currently active: returns false for THIS 1 step and
//   records built_scale = live_scale, so the next step returns true and the game's collider program cleanly destroys and
//   recreates the Jolt ScaledShape at the new scale.
// - Otherwise: returns true (and records built_scale = live_scale when activating from off).
inline bool next_toggle_state(bool enabled, bool was_active, float live_scale, float* built_scale) {
    const float s = (std::isfinite(live_scale) && live_scale > 1e-4f) ? live_scale : 1.0f;
    if (!enabled) {
        *built_scale = s;
        return false;
    }
    if (was_active && scale_changed(*built_scale, s)) {
        *built_scale = s;
        return false;  // 1-step toggle-off pulse so collider program rebuilds Jolt ScaledShape at new scale
    }
    *built_scale = s;
    return true;
}

// Lock-free 256-bit atomic Bloom filter for AnimationGraphInstance pose pointers.
// Allows on_export_joints_after() to skip non-tracked bodies (all players, villagers, ordinary mobs,
// and client skeletons in hosted worlds) with two atomic loads and zero mutex contention.
class PoseFilter {
public:
    static constexpr size_t kWords = 4;

    static std::pair<uint32_t, uint32_t> bits_for(uintptr_t addr) noexcept {
        uint64_t x = static_cast<uint64_t>(addr);
        x = (x ^ (x >> 30)) * 0xbf58476d1ce4e5b9ULL;
        x = (x ^ (x >> 27)) * 0x94d049bb133111ebULL;
        x = x ^ (x >> 31);
        return {static_cast<uint32_t>(x & 255u), static_cast<uint32_t>((x >> 8) & 255u)};
    }

    static std::array<uint64_t, kWords> mask_of(const std::vector<uintptr_t>& addrs) noexcept {
        std::array<uint64_t, kWords> m{0, 0, 0, 0};
        for (uintptr_t a : addrs) {
            const auto [b1, b2] = bits_for(a);
            m[b1 >> 6] |= (uint64_t{1} << (b1 & 63));
            m[b2 >> 6] |= (uint64_t{1} << (b2 & 63));
        }
        return m;
    }

    bool might_contain(uintptr_t addr) const noexcept {
        const auto [b1, b2] = bits_for(addr);
        const uint64_t w1 = words_[b1 >> 6].load(std::memory_order_acquire);
        if ((w1 & (uint64_t{1} << (b1 & 63))) == 0) return false;
        const uint64_t w2 = words_[b2 >> 6].load(std::memory_order_acquire);
        return (w2 & (uint64_t{1} << (b2 & 63))) != 0;
    }

    void widen(const std::array<uint64_t, kWords>& mask) noexcept {
        for (size_t i = 0; i < kWords; ++i) {
            if (mask[i]) words_[i].fetch_or(mask[i], std::memory_order_acq_rel);
        }
    }

    void store(const std::array<uint64_t, kWords>& mask) noexcept {
        for (size_t i = 0; i < kWords; ++i) words_[i].store(mask[i], std::memory_order_release);
    }

    void clear() noexcept {
        for (size_t i = 0; i < kWords; ++i) words_[i].store(0, std::memory_order_release);
    }

private:
    std::array<std::atomic<uint64_t>, kWords> words_{};
};

struct PoseTarget {
    KilnEntity parent = 0;
    uintptr_t anim_sys = 0;
    uint32_t handle = 0;
    std::vector<uint16_t> joints;

    bool operator==(const PoseTarget& o) const {
        return parent == o.parent && anim_sys == o.anim_sys && handle == o.handle && joints == o.joints;
    }
};

// Thread-safe pose pointer index pairing a lock-free Bloom pre-filter with a shared-locked map.
// Every mutation of map_, filter_, and published_ is serialized under unique_lock(mu_); rebuild() widens filter_
// before swapping map_ and shrinks filter_ after, then publishes (gen << 32) | count with memory_order_release so
// a staying or newly added pose never produces a false negative, and clear() bumps epoch_ so an in-flight rebuild()
// started before a world stop/restart cannot resurrect stale entries.
class PoseIndex {
public:
    uint64_t epoch() const noexcept { return epoch_.load(std::memory_order_acquire); }
    uint32_t count() const noexcept {
        return static_cast<uint32_t>(published_.load(std::memory_order_acquire) & 0xffffffffu);
    }
    bool any_tracked() const noexcept { return count() != 0; }

    bool lookup(uintptr_t pose_addr, KilnEntity* parent, uintptr_t* anim_sys, uint32_t* handle,
                std::vector<uint16_t>& joints) const {
        if ((published_.load(std::memory_order_acquire) & 0xffffffffu) == 0) return false;
        if (!filter_.might_contain(pose_addr)) return false;
        std::shared_lock lock(mu_);
        const auto it = map_.find(pose_addr);
        if (it == map_.end()) return false;
        if (parent) *parent = it->second.parent;
        if (anim_sys) *anim_sys = it->second.anim_sys;
        if (handle) *handle = it->second.handle;
        joints.assign(it->second.joints.begin(), it->second.joints.end());
        return true;
    }

    void rebuild(uint64_t expected_epoch, std::unordered_map<uintptr_t, PoseTarget>&& next_map, uint32_t alive) {
        {
            std::shared_lock rlock(mu_);
            if (epoch_.load(std::memory_order_acquire) != expected_epoch) return;
            if (map_ == next_map && count() == alive) return;
        }
        std::vector<uintptr_t> keys;
        keys.reserve(next_map.size());
        for (const auto& [k, _] : next_map) keys.push_back(k);
        const auto next_mask = PoseFilter::mask_of(keys);

        std::unique_lock lock(mu_);
        if (epoch_.load(std::memory_order_acquire) != expected_epoch) return;
        if (alive == 0) publish_locked(0);
        if (next_map.empty()) {
            map_.clear();
            filter_.clear();
        } else {
            filter_.widen(next_mask);
            map_.swap(next_map);
            filter_.store(next_mask);
        }
        if (alive > 0) publish_locked(alive);
    }

    void erase_parent(KilnEntity parent, uint32_t alive) {
        std::unique_lock lock(mu_);
        if (alive == 0) publish_locked(0);
        bool removed = false;
        for (auto it = map_.begin(); it != map_.end();) {
            if (it->second.parent == parent) {
                it = map_.erase(it);
                removed = true;
            } else {
                ++it;
            }
        }
        if (removed) filter_.store(mask_locked());
        if (alive > 0) publish_locked(alive);
    }

    void erase_parents(const std::vector<KilnEntity>& parents, uint32_t alive) {
        std::unique_lock lock(mu_);
        if (alive == 0) publish_locked(0);
        bool removed = false;
        for (KilnEntity parent : parents) {
            for (auto it = map_.begin(); it != map_.end();) {
                if (it->second.parent == parent) {
                    it = map_.erase(it);
                    removed = true;
                } else {
                    ++it;
                }
            }
        }
        if (removed) filter_.store(mask_locked());
        if (alive > 0) publish_locked(alive);
    }

    void clear() {
        epoch_.fetch_add(1, std::memory_order_acq_rel);
        std::unique_lock lock(mu_);
        publish_locked(0);
        map_.clear();
        filter_.clear();
    }

private:
    void publish_locked(uint32_t alive) noexcept {
        const uint64_t cur = published_.load(std::memory_order_relaxed);
        const uint64_t next = (((cur >> 32) + 1u) << 32) | static_cast<uint64_t>(alive);
        published_.store(next, std::memory_order_release);
    }

    std::array<uint64_t, PoseFilter::kWords> mask_locked() const {
        std::vector<uintptr_t> keys;
        keys.reserve(map_.size());
        for (const auto& [k, _] : map_) keys.push_back(k);
        return PoseFilter::mask_of(keys);
    }

    PoseFilter filter_;
    mutable std::shared_mutex mu_;
    std::unordered_map<uintptr_t, PoseTarget> map_;
    std::atomic<uint64_t> published_{0};
    std::atomic<uint64_t> epoch_{0};
};

// ------------------------------------------------------------------------------------ tracked hit-shapes registry ---

struct JointPose {
    float pos[3]{0.0f, 0.0f, 0.0f};
    float rot[4]{0.0f, 0.0f, 0.0f, 1.0f};
};

struct TrackedPart {
    KilnEntity entity = 0;
    uintptr_t template_info = 0;  // child entity's template_info at bind time (detects recycled entity IDs)
    uint16_t joint_index = 0;
    uint16_t unique_slot = 0;  // index into Creature::unique_joints & poses
    float damage_factor = 1.0f;
    bool enabled = true;
    bool active = false;         // last ServerToggleState.state written
    bool snap_last = true;       // write LastTransform = CurrentTransform on next step (spawn / re-enable / teleport)
    float built_scale = 0.0f;    // scale at which collider was last built (0 = uninitialized)
    uint8_t synced_faction = 0;
    bool has_synced_faction = false;
    JointPose rest{};
    char name[64]{};
};

struct TrackedCreature {
    KilnEntity parent = 0;
    KilnOwner owner = 0;
    uintptr_t template_info = 0;
    std::vector<TrackedPart> parts;
    std::vector<uint16_t> unique_joints;
    std::vector<JointPose> live_poses;  // same size as unique_joints
    bool has_live_pose = false;
    uint64_t pose_step = 0;
    int64_t last_parent_pos[3]{0, 0, 0};
    bool has_last_parent_pos = false;
};

struct PartLookupEntry {
    KilnEntity parent = 0;
    float damage_factor = 1.0f;
    char name[64]{};
};

class Registry {
public:
    bool bind(KilnOwner owner, KilnEntity parent, uintptr_t template_info, const KilnHitShapePartDesc* parts,
              uint32_t count, const uintptr_t* part_templates = nullptr) {
        if (!parent || !parts || count == 0) return false;
        TrackedCreature c;
        c.parent = parent;
        c.owner = owner;
        c.template_info = template_info;
        c.parts.reserve(count);

        std::unordered_map<uint16_t, uint16_t> joint_to_slot;
        std::unordered_set<KilnEntity> seen_parts;
        seen_parts.reserve(count);
        for (uint32_t i = 0; i < count; ++i) {
            const auto& d = parts[i];
            if (d.size < sizeof(KilnHitShapePartDesc) || !d.part_entity || d.part_entity == parent) return false;
            if (!seen_parts.insert(d.part_entity).second) return false;
            if (!std::isfinite(d.damage_factor) || d.damage_factor < 0.0f) return false;
            auto [it, fresh] = joint_to_slot.emplace(d.joint_index, static_cast<uint16_t>(c.unique_joints.size()));
            if (fresh) {
                if (c.unique_joints.size() >= kMaxSkeletonJoints) return false;
                c.unique_joints.push_back(d.joint_index);
            }
            TrackedPart p{};
            p.entity = d.part_entity;
            p.template_info = part_templates ? part_templates[i] : 0;
            p.joint_index = d.joint_index;
            p.unique_slot = it->second;
            p.damage_factor = d.damage_factor;
            p.enabled = d.enabled != 0;
            p.active = false;
            p.snap_last = true;
            p.built_scale = 0.0f;
            for (int k = 0; k < 3; ++k) p.rest.pos[k] = std::isfinite(d.rest_pos[k]) ? d.rest_pos[k] : 0.0f;
            for (int k = 0; k < 4; ++k) p.rest.rot[k] = std::isfinite(d.rest_rot[k]) ? d.rest_rot[k] : (k == 3 ? 1.0f : 0.0f);
            normalize_quat(p.rest.rot);
            std::memcpy(p.name, d.name, 63);
            p.name[63] = '\0';
            c.parts.push_back(p);
        }
        c.live_poses.resize(c.unique_joints.size());

        std::unique_lock lock(mu_);
        erase_locked(parent);
        for (const auto& p : c.parts) {
            PartLookupEntry e{};
            e.parent = parent;
            e.damage_factor = p.damage_factor;
            std::memcpy(e.name, p.name, sizeof e.name);
            by_part_[p.entity] = e;
        }
        creatures_[parent] = std::move(c);
        return true;
    }

    bool unbind(KilnEntity parent) {
        std::unique_lock lock(mu_);
        return erase_locked(parent);
    }

    std::vector<KilnEntity> unbind_owner(KilnOwner owner) {
        std::vector<KilnEntity> removed;
        if (!owner) return removed;
        std::unique_lock lock(mu_);
        for (auto it = creatures_.begin(); it != creatures_.end();) {
            if (it->second.owner == owner) {
                removed.push_back(it->first);
                for (const auto& p : it->second.parts) by_part_.erase(p.entity);
                it = creatures_.erase(it);
            } else {
                ++it;
            }
        }
        return removed;
    }

    void clear() {
        std::unique_lock lock(mu_);
        creatures_.clear();
        by_part_.clear();
    }

    bool set_enabled(KilnEntity parent, std::string_view name, bool enabled, uint32_t* out_matched) {
        if (out_matched) *out_matched = 0;
        if (!parent || name.empty()) return false;
        std::unique_lock lock(mu_);
        auto it = creatures_.find(parent);
        if (it == creatures_.end()) return false;
        uint32_t matched = 0;
        for (auto& p : it->second.parts) {
            if (std::string_view(p.name) == name) {
                if (!p.enabled && enabled) p.snap_last = true;
                p.enabled = enabled;
                ++matched;
            }
        }
        if (out_matched) *out_matched = matched;
        return true;
    }

    bool get(KilnEntity parent, KilnHitShapePartState* out, uint32_t capacity, uint32_t* out_count) const {
        if (out_count) *out_count = 0;
        std::shared_lock lock(mu_);
        auto it = creatures_.find(parent);
        if (it == creatures_.end()) return false;
        const auto& parts = it->second.parts;
        if (out_count) *out_count = static_cast<uint32_t>(parts.size());
        const uint32_t n = std::min<uint32_t>(capacity, static_cast<uint32_t>(parts.size()));
        for (uint32_t i = 0; i < n; ++i) {
            const auto& p = parts[i];
            KilnHitShapePartState s{};
            s.size = sizeof s;
            s.part_entity = p.entity;
            s.joint_index = p.joint_index;
            s.enabled = p.enabled ? 1 : 0;
            s.active = p.active ? 1 : 0;
            s.damage_factor = p.damage_factor;
            std::memcpy(s.name, p.name, sizeof s.name);
            out[i] = s;
        }
        return true;
    }

    // Worker-thread / any-thread safe lookup for kiln.combat.
    bool lookup_part(KilnEntity part_entity, KilnHitShapeHitInfo* out) const {
        if (!part_entity || !out || out->size < sizeof(KilnHitShapeHitInfo)) return false;
        std::shared_lock lock(mu_);
        auto it = by_part_.find(part_entity);
        if (it == by_part_.end()) {
            out->found = 0;
            return false;
        }
        out->parent = it->second.parent;
        out->damage_factor = it->second.damage_factor;
        out->found = 1;
        std::memcpy(out->name, it->second.name, sizeof out->name);
        out->name[63] = '\0';
        return true;
    }

    // Called from ExportJoints After hook (worker thread) with the exported 4x4 matrices matching `unique_joints`.
    bool update_pose_mats(KilnEntity parent, const float* mats, size_t count, uint64_t step) {
        if (!mats || count == 0) return false;
        std::unique_lock lock(mu_);
        auto it = creatures_.find(parent);
        if (it == creatures_.end() || it->second.unique_joints.size() != count) return false;
        for (size_t i = 0; i < count; ++i) {
            JointPose jp{};
            if (extract_joint_pose(mats + i * 16, jp.pos, jp.rot)) it->second.live_poses[i] = jp;
        }
        it->second.has_live_pose = true;
        it->second.pose_step = step;
        return true;
    }

    void stats(uint32_t* out_creatures, uint32_t* out_parts) const {
        std::shared_lock lock(mu_);
        if (out_creatures) *out_creatures = static_cast<uint32_t>(creatures_.size());
        if (out_parts) *out_parts = static_cast<uint32_t>(by_part_.size());
    }

    size_t creature_count() const {
        std::shared_lock lock(mu_);
        return creatures_.size();
    }

    // Prunes dead/gone/recycled parent creatures AND any gone/recycled child parts (keeping by_part_ exact).
    // If all parts of a creature are gone/recycled, the creature entry is also pruned.
    template <typename ParentAliveFn, typename PartAliveFn>
    void prune(ParentAliveFn&& parent_alive, PartAliveFn&& part_alive) {
        std::unique_lock lock(mu_);
        for (auto it = creatures_.begin(); it != creatures_.end();) {
            TrackedCreature& c = it->second;
            if (!parent_alive(c)) {
                for (const auto& p : c.parts) by_part_.erase(p.entity);
                it = creatures_.erase(it);
                continue;
            }
            for (auto pit = c.parts.begin(); pit != c.parts.end();) {
                if (!part_alive(*pit)) {
                    by_part_.erase(pit->entity);
                    pit = c.parts.erase(pit);
                } else {
                    ++pit;
                }
            }
            if (c.parts.empty()) {
                it = creatures_.erase(it);
            } else {
                ++it;
            }
        }
    }

    // Invokes fn(TrackedCreature&) under unique lock (for ECS program update).
    template <typename Fn>
    void for_each_mut(Fn&& fn) {
        std::unique_lock lock(mu_);
        for (auto it = creatures_.begin(); it != creatures_.end();) {
            if (!fn(it->second)) {
                for (const auto& p : it->second.parts) by_part_.erase(p.entity);
                it = creatures_.erase(it);
            } else {
                ++it;
            }
        }
    }

    // Read-only snapshot of creature -> unique_joints for Pre pose-pointer indexing.
    struct JointRequest {
        KilnEntity parent = 0;
        uintptr_t template_info = 0;
        std::vector<uint16_t> joints;
    };
    std::vector<JointRequest> snapshot_requests() const {
        std::shared_lock lock(mu_);
        std::vector<JointRequest> out;
        out.reserve(creatures_.size());
        for (const auto& [parent, c] : creatures_) {
            out.push_back(JointRequest{parent, c.template_info, c.unique_joints});
        }
        return out;
    }

private:
    bool erase_locked(KilnEntity parent) {
        auto it = creatures_.find(parent);
        if (it == creatures_.end()) return false;
        for (const auto& p : it->second.parts) by_part_.erase(p.entity);
        creatures_.erase(it);
        return true;
    }

    mutable std::shared_mutex mu_;
    std::unordered_map<KilnEntity, TrackedCreature> creatures_;
    std::unordered_map<KilnEntity, PartLookupEntry> by_part_;
};

}  // namespace kcr::hit_shapes

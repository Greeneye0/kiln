// SPDX-License-Identifier: MIT
// gate: binder visuals (body physics' game-free core: lock-free entity factor tables, collider pose/reset math, movement collider config copy/scale, and camera profile scale)
// kiln.internal.body_physics (char-1b2-body): the portable pure core, host-tested under ASan/UBSan and TSan
// (tests/body_physics_test.cpp).
//  - Table: double-buffered lock-free open-addressing map (same RCU reader-count protocol as kbody::Table). Tracks
//    monotonic summary counts (live, nonplayer, collider, move, camera) so worker hooks skip quickly and hooks arm lazily.
//  - Owners: per-owner rows with newest-wins across owners, all-or-nothing apply, and (for the server scope) tick-aged
//    reset-pending entries so entities whose Colliders factor returns to 1 rebuild their Jolt shape back to vanilla
//    before the ShapeBuilder hook disarms.
//  - prepare_collider_pose: builds a thread-local pose copy scaled by BodyShape.Colliders and triggers a clean Jolt
//    rebuild (updating record.scale and flipping shapes[0].template_hash when shape_count > 0) whenever the effective
//    scale changes, without ever writing CurrentTransform.scale.
//  - plan_collider: the ShapeBuilder BEFORE hook's whole decision for one call. A row of 1 (or no row) leaves the call
//    and the record alone; a mirror record (made by the game's collider mirror, whose pose scale is the source record's
//    scale, which this hook already keeps at the effective scale) is never multiplied again, only rebuilt when that
//    scale changed.
//  - scale_move_collider: scales a per-call copy of keen::ecs::MovementColliderConfig (width/height by Colliders,
//    maxStepHeightVoxels/Props by Step) without touching the game's shared template.
//  - scale_camera_profile: scales the evaluated 3C camera profile's pivot world Y, local offset XYZ, and boom distance
//    by BodyShape.Camera before state blending and camera collision.
#pragma once
#include "../owner_retire.h"
#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <map>
#include <mutex>
#include <thread>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "body_factor.h"
#include "kiln_api.h"
#include "services/kiln_body_physics.h"

namespace kbody_phys {

struct Factors {
    float colliders = 1.f;
    float step = 1.f;
    float camera = 1.f;
};

inline bool valid(float f) { return std::isfinite(f) && f > 0.f; }
inline bool unit(const Factors& f) { return f.colliders == 1.f && f.step == 1.f && f.camera == 1.f; }

// Reset-only ids live beside the table so a full replacement never displaces an older pending reset.
// kiln-game-value: not a game value: Kiln's active table holds at most 1024 shaped entities at half load.
constexpr uint32_t kMaxRows = 1024;
constexpr uint32_t kCap = 2048;
// kiln-game-value: not a game value: player character ids (1..1023)
constexpr uint32_t kMaxPlayerEntity = 1023;
// kiln-game-value: not a game value: per-entity table entry flag
constexpr uint8_t kEntryResetPending = 1u << 0;

inline uint32_t hash(uint32_t e) {
    e ^= e >> 16;
    e *= 0x7feb352du;
    e ^= e >> 15;
    return e;
}

// Lock-free published entity -> physics/camera factors map. Readers run on any game worker thread; single writer holds
// Owners::mu_.
class Table {
public:
    struct Entry {
        uint32_t entity = 0;
        Factors f;
        uint8_t flags = 0;
    };

    bool publish(const std::vector<Entry>& rows, std::vector<uint32_t> resets = {}) {
        if (rows.size() > kMaxRows) return false;
        for (const Entry& r : rows)
            if (!r.entity) return false;
        const uint32_t target = 1u - active_.load();
        while (readers_[target].load() != 0) std::this_thread::yield();
        Slots& s = tables_[target];
        std::memset(s.key, 0, sizeof s.key);
        std::memset(s.flags, 0, sizeof s.flags);
        uint32_t nonplayer = 0;
        uint32_t colliders = 0;
        uint32_t move = 0;
        uint32_t camera = 0;
        for (const Entry& r : rows) {
            uint32_t i = hash(r.entity) & (kCap - 1);
            while (s.key[i] && s.key[i] != r.entity) i = (i + 1) & (kCap - 1);
            s.key[i] = r.entity;
            s.f[i] = r.f;
            s.flags[i] = r.flags;
            if (r.entity > kMaxPlayerEntity) ++nonplayer;
            if (r.f.colliders != 1.f || (r.flags & kEntryResetPending)) ++colliders;
            if (r.f.colliders != 1.f || r.f.step != 1.f) ++move;
            if (r.f.camera != 1.f) ++camera;
        }
        std::sort(resets.begin(), resets.end());
        for (uint32_t id : resets)
            if (id > kMaxPlayerEntity) ++nonplayer;
        s.resets = std::move(resets);
        colliders += static_cast<uint32_t>(s.resets.size());
        s.count = static_cast<uint32_t>(rows.size() + s.resets.size());
        // Raise summary counts before the flip and lower after, so readers never skip an entry of the live table.
        if (s.count > live_.load()) live_.store(s.count);
        if (nonplayer > nonplayer_.load()) nonplayer_.store(nonplayer);
        if (colliders > colliders_.load()) colliders_.store(colliders);
        if (move > move_.load()) move_.store(move);
        if (camera > camera_.load()) camera_.store(camera);
        active_.store(target);
        live_.store(s.count);
        nonplayer_.store(nonplayer);
        colliders_.store(colliders);
        move_.store(move);
        camera_.store(camera);
        version_.fetch_add(1);
        return true;
    }

    bool may_hold(uint32_t entity) const {
        return entity && live_.load() && (entity <= kMaxPlayerEntity || nonplayer_.load());
    }

    uint32_t live() const { return live_.load(std::memory_order_relaxed); }
    uint32_t nonplayer() const { return nonplayer_.load(std::memory_order_relaxed); }
    uint32_t collider_count() const { return colliders_.load(std::memory_order_relaxed); }
    uint32_t move_count() const { return move_.load(std::memory_order_relaxed); }
    uint32_t camera_count() const { return camera_.load(std::memory_order_relaxed); }
    uint64_t version() const { return version_.load(); }

    // Movement and camera want only active rows. A collider reset from a former host must never
    // shadow a joined world's prediction row for the same player id.
    bool find(uint32_t entity, Factors* out) const { return lookup(entity, out, nullptr); }
    bool find_collider(uint32_t entity, Factors* out, uint8_t* flags) const { return lookup(entity, out, flags); }

private:
    bool lookup(uint32_t entity, Factors* out, uint8_t* out_flags) const {
        if (!entity) return false;
        for (;;) {
            const uint32_t t = active_.load();
            readers_[t].fetch_add(1);
            if (active_.load() != t) {
                readers_[t].fetch_sub(1);
                continue;
            }
            const Slots& s = tables_[t];
            bool hit = false;
            if (s.count) {
                uint32_t i = hash(entity) & (kCap - 1);
                for (uint32_t n = 0; n < kCap && s.key[i]; ++n, i = (i + 1) & (kCap - 1)) {
                    if (s.key[i] == entity) {
                        *out = s.f[i];
                        if (out_flags) *out_flags = s.flags[i];
                        hit = true;
                        break;
                    }
                }
            }
            if (!hit && out_flags && !s.resets.empty() && std::binary_search(s.resets.begin(), s.resets.end(), entity)) {
                *out = Factors{};
                *out_flags = kEntryResetPending;
                hit = true;
            }
            readers_[t].fetch_sub(1);
            return hit;
        }
    }

    struct Slots {
        uint32_t key[kCap] = {};
        Factors f[kCap];
        uint8_t flags[kCap] = {};
        std::vector<uint32_t> resets;
        uint32_t count = 0;
    };
    Slots tables_[2];
    std::atomic<uint32_t> active_{0};
    mutable std::atomic<uint32_t> readers_[2] = {0, 0};
    std::atomic<uint32_t> live_{0}, nonplayer_{0}, colliders_{0}, move_{0}, camera_{0};
    std::atomic<uint64_t> version_{0};
};

// Per-owner row manager for one scope (server or client). Newest row across owners wins per entity.
// When track_collider_resets is true (server scope), entities whose Colliders factor leaves != 1 stay published with
// kEntryResetPending until pruned (prune_resets) or cleared (clear_resets), so ShapeBuilder stays armed and rebuilds
// their Jolt collider cleanly back to 1.0 before disarming.
class Owners {
public:
    explicit Owners(Table& table, bool track_collider_resets = false)
        : table_(table), track_resets_(track_collider_resets) {}

    KilnResult apply(KilnOwner owner, const KilnBodyPhysicsShape* rows, uint32_t count, uint32_t row_size,
                     uint32_t flags) {
        if (!owner || (count && !rows) || (count && row_size < sizeof(KilnBodyPhysicsShape)) ||
            (flags & ~KILN_BODY_PHYSICS_REPLACE) || count > kMaxRows)
            return KILN_ERR_INVALID_ARGUMENT;
        std::vector<KilnBodyPhysicsShape> in(count);
        for (uint32_t i = 0; i < count; ++i) {
            std::memcpy(&in[i], reinterpret_cast<const uint8_t*>(rows) + static_cast<size_t>(i) * row_size,
                        sizeof in[i]);
            const KilnBodyPhysicsShape& r = in[i];
            if (!r.entity || !valid(r.colliders) || !valid(r.step) || !valid(r.camera))
                return KILN_ERR_INVALID_ARGUMENT;
        }
        std::lock_guard lock(mu_);
        if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
        auto mine = owners_[owner];
        if (flags & KILN_BODY_PHYSICS_REPLACE) mine.clear();
        for (const KilnBodyPhysicsShape& r : in) {
            const Factors f{kbody::spatial_factor(r.colliders), kbody::spatial_factor(r.step),
                            kbody::spatial_factor(r.camera)};
            if (unit(f)) mine.erase(r.entity);
            else mine[r.entity] = Row{f, ++seq_};
        }
        auto saved = std::move(owners_[owner]);
        owners_[owner] = std::move(mine);
        if (owners_[owner].empty()) owners_.erase(owner);
        if (!publish_locked()) {
            if (saved.empty()) owners_.erase(owner);
            else owners_[owner] = std::move(saved);
            return KILN_ERR_INVALID_ARGUMENT;
        }
        return KILN_OK;
    }

    void clear_owner(KilnOwner owner) {
        std::lock_guard lock(mu_);
        if (owners_.erase(owner)) publish_locked();
    }

    void clear_all() {
        std::lock_guard lock(mu_);
        owners_.clear();
        active_colliders_.clear();
        pending_resets_.clear();
        publish_locked();
    }

    // World session changed: old ColliderRecords are gone, so pending resets from the old world are discarded.
    void clear_resets() {
        std::lock_guard lock(mu_);
        if (pending_resets_.empty()) return;
        pending_resets_.clear();
        publish_locked();
    }

    // Called once per server Pre tick: ages pending collider resets and drops entries that reached max_ticks.
    void prune_resets(uint32_t max_ticks) {
        std::lock_guard lock(mu_);
        if (pending_resets_.empty()) return;
        bool changed = false;
        for (auto it = pending_resets_.begin(); it != pending_resets_.end();) {
            if (++it->second >= max_ticks) {
                it = pending_resets_.erase(it);
                changed = true;
            } else {
                ++it;
            }
        }
        if (changed) publish_locked();
    }

    size_t rows(KilnOwner owner) const {
        std::lock_guard lock(mu_);
        const auto it = owners_.find(owner);
        return it == owners_.end() ? 0 : it->second.size();
    }

    size_t pending_reset_count() const {
        std::lock_guard lock(mu_);
        return pending_resets_.size();
    }

private:
    struct Row {
        Factors f;
        uint64_t seq = 0;
    };

    bool publish_locked() {
        std::unordered_map<uint32_t, Row> best;
        for (const auto& [owner, mine] : owners_) {
            (void)owner;
            for (const auto& [entity, row] : mine) {
                auto [it, fresh] = best.try_emplace(entity, row);
                if (!fresh && row.seq > it->second.seq) it->second = row;
            }
        }
        if (best.size() > kMaxRows) return false;

        if (track_resets_) {
            std::unordered_set<uint32_t> now_colliders;
            now_colliders.reserve(best.size());
            for (const auto& [entity, row] : best) {
                if (row.f.colliders != 1.f) {
                    now_colliders.insert(entity);
                    pending_resets_.erase(entity);
                }
            }
            for (uint32_t prev : active_colliders_) {
                if (!now_colliders.count(prev)) {
                    pending_resets_[prev] = 0;
                }
            }
            active_colliders_ = std::move(now_colliders);
        }

        std::vector<Table::Entry> out;
        out.reserve(best.size());
        for (const auto& [entity, row] : best) {
            uint8_t fl = 0;
            if (track_resets_ && row.f.colliders == 1.f && pending_resets_.count(entity)) fl |= kEntryResetPending;
            out.push_back(Table::Entry{entity, row.f, fl});
        }
        std::vector<uint32_t> resets;
        resets.reserve(pending_resets_.size());
        for (const auto& [entity, age] : pending_resets_) {
            (void)age;
            if (!best.count(entity)) resets.push_back(entity);
        }
        return table_.publish(out, std::move(resets));
    }

    Table& table_;
    bool track_resets_ = false;
    mutable std::mutex mu_;
    std::map<KilnOwner, std::unordered_map<uint32_t, Row>> owners_;
    std::unordered_set<uint32_t> active_colliders_;
    std::unordered_map<uint32_t, uint32_t> pending_resets_;
    uint64_t seq_ = 0;
};

// ---- 1. Colliders (body/ShapeBuilder) ----

// kiln-game-value: not a game value: upper bound for validated ColliderRecord offsets (highest known is +0x7c)
constexpr uint32_t kColliderRecordMax = 256;
// kiln-game-value: not a game value: float tolerance for deciding whether ColliderRecord's scale needs a Jolt rebuild
constexpr float kScaleEps = 1e-4f;

struct ColliderLayout {
    uint32_t entity_id = 0;      // body/collider.entity_id
    uint32_t shape_count = 0;    // body/collider.shape_count
    uint32_t template_hash = 0;  // body/collider.template_hash
    uint32_t scale = 0;          // body/collider.scale
    uint32_t flags = 0;          // body/collider.flags (u8)
    uint8_t mirror_bit = 0;      // body/collider.mirror_flag: a mirror record's bit in flags
    bool ok = false;
};

inline bool ranges_overlap(uint32_t a, uint32_t asz, uint32_t b, uint32_t bsz) {
    return a < b + bsz && b < a + asz;
}

inline bool collider_layout(uint32_t entity_id, uint32_t shape_count, uint32_t template_hash, uint32_t scale,
                            uint32_t flags, uint32_t mirror_bit, ColliderLayout* out) {
    if (!out) return false;
    if (entity_id + 4 > kColliderRecordMax || shape_count + 1 > kColliderRecordMax ||
        template_hash + 4 > kColliderRecordMax || scale + 4 > kColliderRecordMax || flags + 1 > kColliderRecordMax)
        return false;
    // exactly one bit of the u8 flags byte
    if (mirror_bit == 0 || mirror_bit > 0x80u || (mirror_bit & (mirror_bit - 1)) != 0) return false;
    const uint32_t off[5] = {entity_id, shape_count, template_hash, scale, flags};
    const uint32_t len[5] = {4, 1, 4, 4, 1};
    for (int i = 0; i < 5; ++i)
        for (int j = i + 1; j < 5; ++j)
            if (ranges_overlap(off[i], len[i], off[j], len[j])) return false;
    out->entity_id = entity_id;
    out->shape_count = shape_count;
    out->template_hash = template_hash;
    out->scale = scale;
    out->flags = flags;
    out->mirror_bit = static_cast<uint8_t>(mirror_bit);
    out->ok = true;
    return true;
}

inline bool scale_differs(float a, float b) {
    return !(std::isfinite(a) && std::isfinite(b)) || std::fabs(a - b) > kScaleEps;
}

// Prepares a scaled 32-byte pose copy for body/ShapeBuilder without touching the caller's pose buffer or
// CurrentTransform.scale. When the effective scale differs from record+scale, updates record+scale and (when
// shape_count > 0) flips record+template_hash so ShapeBuilder takes the vanilla destroy-and-rebuild path.
// Returns true iff the caller should substitute `out_pose` as ShapeBuilder's pose argument.
inline bool prepare_collider_pose(uint8_t* record, const float orig_pose[8], const ColliderLayout& l, float factor,
                                  float out_pose[8], bool* out_rebuilt = nullptr) {
    if (out_rebuilt) *out_rebuilt = false;
    if (!record || !orig_pose || !out_pose || !l.ok || !valid(factor)) return false;
    const float orig_scale = orig_pose[3];
    if (!valid(orig_scale)) return false;
    const float scaled = orig_scale * factor;
    if (!valid(scaled) || !kbody::spatial_length(scaled)) return false;

    float rec_scale = 0.f;
    std::memcpy(&rec_scale, record + l.scale, sizeof rec_scale);
    const bool changed = scale_differs(rec_scale, scaled);
    if (factor == 1.f && !changed) return false;

    std::memcpy(out_pose, orig_pose, 8 * sizeof(float));
    out_pose[3] = scaled;

    if (changed) {
        std::memcpy(record + l.scale, &scaled, sizeof scaled);
        const uint8_t sc = record[l.shape_count];
        if (sc > 0) {
            uint32_t th = 0;
            std::memcpy(&th, record + l.template_hash, sizeof th);
            th ^= 1u;
            std::memcpy(record + l.template_hash, &th, sizeof th);
        }
        if (out_rebuilt) *out_rebuilt = true;
    }
    return true;
}

// The ShapeBuilder BEFORE hook's decision for one call on a record whose entity has published factors `f` and table
// entry flags `entry_flags`. Returns true iff the caller substitutes `out_pose` as ShapeBuilder's pose.
//  - Colliders 1 and no pending reset: nothing is read past the flags check and nothing is written (the game's call).
//  - A mirror record (record + flags has mirror_bit): the game's collider mirror copies a main-world collider into a
//    second ColliderWorld with the SOURCE record's scale (+scale) as its pose scale. This hook keeps that source scale at
//    the effective (already multiplied) scale, so the mirror's pose is never multiplied again; the mirror record is only
//    rebuilt when that scale differs from the one it was built at (factor 1 against its own +scale), and its pose stays
//    the game's.
//  - Anything else: prepare_collider_pose with the entity's factor.
inline bool plan_collider(uint8_t* record, const float pose[8], const ColliderLayout& l, const Factors& f,
                          uint8_t entry_flags, float out_pose[8], bool* out_rebuilt = nullptr) {
    if (out_rebuilt) *out_rebuilt = false;
    if (!record || !pose || !out_pose || !l.ok) return false;
    if (f.colliders == 1.f && !(entry_flags & kEntryResetPending)) return false;
    if (record[l.flags] & l.mirror_bit) {
        (void)prepare_collider_pose(record, pose, l, 1.f, out_pose, out_rebuilt);
        return false;
    }
    return prepare_collider_pose(record, pose, l, f.colliders, out_pose, out_rebuilt);
}

// ---- 2. Step height & movement collider (rules/ResolveActorCollider, keen::ecs::MovementColliderConfig) ----

// kiln-game-value: not a game value: upper bound for reflected keen::ecs::MovementColliderConfig size (32 on 27410447)
constexpr uint32_t kMoveCfgMax = 128;
// kiln-game-value: not a game value: mathematical safety floors strictly above the sweep margin (0.005 m) and height divisor so extreme
// factors never divide by zero or pass a non-positive capsule radius to Jolt
constexpr float kMinMoveWidth = 0.01f;
constexpr float kMinMoveHeight = 0.02f;

struct MoveColliderLayout {
    uint32_t size = 0;
    uint32_t off_width = 0;
    uint32_t off_height = 0;
    uint32_t off_step_voxels = 0;
    uint32_t off_step_props = 0;
    bool ok = false;
};

inline bool move_collider_layout(uint32_t size, uint32_t off_width, uint32_t off_height, uint32_t off_step_voxels,
                                 uint32_t off_step_props, MoveColliderLayout* out) {
    if (!out || size < 16 || size > kMoveCfgMax) return false;
    const uint32_t offs[4] = {off_width, off_height, off_step_voxels, off_step_props};
    for (int i = 0; i < 4; ++i) {
        if (offs[i] + 4 > size) return false;
        for (int j = i + 1; j < 4; ++j)
            if (ranges_overlap(offs[i], 4, offs[j], 4)) return false;
    }
    out->size = size;
    out->off_width = off_width;
    out->off_height = off_height;
    out->off_step_voxels = off_step_voxels;
    out->off_step_props = off_step_props;
    out->ok = true;
    return true;
}

// Copies keen::ecs::MovementColliderConfig (`orig` -> `out`) and scales width/height by f.colliders and
// maxStepHeightVoxels/Props by f.step. Returns true iff any field was scaled.
inline bool scale_move_collider(const uint8_t* orig, uint8_t* out, const MoveColliderLayout& l, const Factors& f) {
    if (!orig || !out || !l.ok || (f.colliders == 1.f && f.step == 1.f)) return false;
    if (!valid(f.colliders) || !valid(f.step)) return false;
    if (!kbody::spatial_length(f.colliders) || !kbody::spatial_length(f.step)) return false;
    std::memcpy(out, orig, l.size);
    // Only substitute the copy if the entire configuration is usable. A partial resize can leave a
    // capsule wider than its original height when the height product overflows.
    auto scale = [&](uint32_t off, float factor, float floor) {
        if (factor == 1.f) return true;
        float v;
        std::memcpy(&v, orig + off, sizeof v);
        if (!std::isfinite(v) || v < 0.f || (floor > 0.f && v == 0.f)) return false;
        const float scaled = std::max(v * factor, floor);
        if (v != 0.f && !kbody::spatial_length(scaled)) return false;
        std::memcpy(out + off, &scaled, sizeof scaled);
        return true;
    };
    return scale(l.off_width, f.colliders, kMinMoveWidth) && scale(l.off_height, f.colliders, kMinMoveHeight) &&
           scale(l.off_step_voxels, f.step, 0.f) && scale(l.off_step_props, f.step, 0.f);
}

// ---- 3. Local 3C camera (body/CameraEvaluateProfile) ----

// kiln-game-value: not a game value: upper bound for validated EvaluatedCameraProfile offsets (struct is 80 bytes)
constexpr uint32_t kCameraProfileMax = 128;

struct CameraProfileLayout {
    uint32_t pivot_y = 0;   // body/camera.pivot_y (float)
    uint32_t local_xy = 0;  // body/camera.local_xy (float[2])
    uint32_t local_z = 0;   // body/camera.local_z (float)
    uint32_t distance = 0;  // body/camera.distance (float)
    bool ok = false;
};

inline bool camera_profile_layout(uint32_t pivot_y, uint32_t local_xy, uint32_t local_z, uint32_t distance,
                                  CameraProfileLayout* out) {
    if (!out) return false;
    if (pivot_y + 4 > kCameraProfileMax || local_xy + 8 > kCameraProfileMax || local_z + 4 > kCameraProfileMax ||
        distance + 4 > kCameraProfileMax)
        return false;
    if (ranges_overlap(pivot_y, 4, local_xy, 8) || ranges_overlap(pivot_y, 4, local_z, 4) ||
        ranges_overlap(pivot_y, 4, distance, 4) || ranges_overlap(local_xy, 8, local_z, 4) ||
        ranges_overlap(local_xy, 8, distance, 4) || ranges_overlap(local_z, 4, distance, 4))
        return false;
    out->pivot_y = pivot_y;
    out->local_xy = local_xy;
    out->local_z = local_z;
    out->distance = distance;
    out->ok = true;
    return true;
}

// Scales EvaluatedCameraProfile's pivot world Y, local offset XYZ, and boom arm distance in place by `factor`.
inline bool scale_camera_profile(uint8_t* profile, const CameraProfileLayout& l, float factor) {
    if (!profile || !l.ok || !valid(factor) || factor == 1.f) return false;
    if (!kbody::spatial_length(factor)) return false;
    const uint32_t offsets[] = {l.pivot_y, l.local_xy, l.local_xy + 4, l.local_z, l.distance};
    float scaled[5];
    for (size_t i = 0; i < std::size(offsets); ++i) {
        float v;
        std::memcpy(&v, profile + offsets[i], sizeof v);
        scaled[i] = v * factor;
        if (v != 0.f && !kbody::spatial_length(scaled[i])) return false;
    }
    for (size_t i = 0; i < std::size(offsets); ++i)
        std::memcpy(profile + offsets[i], &scaled[i], sizeof(float));
    return true;
}

}  // namespace kbody_phys

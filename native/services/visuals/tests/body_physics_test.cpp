// SPDX-License-Identifier: MIT
#include "../../owner_retire.h"
// Host unit tests for kiln.internal.body_physics' pure core (body_physics_core.h):
// lock-free RCU table, multi-owner composition, server collider reset-pending tracking, collider pose/rebuild logic,
// MovementColliderConfig copy/scale math, EvaluatedCameraProfile scaling, and proven-interleaving concurrency under TSan.
#include <atomic>
#include <bit>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <limits>
#include <thread>
#include <vector>

#include "body_physics_core.h"

namespace {

int g_fail = 0;

void check(bool ok, const char* msg) {
    if (!ok) {
        std::fprintf(stderr, "FAIL: %s\n", msg);
        ++g_fail;
    }
}

bool near(float a, float b, float eps = 1e-5f) { return std::fabs(a - b) <= eps; }

void table_basics() {
    kbody_phys::Table t;
    check(t.live() == 0 && t.collider_count() == 0 && t.move_count() == 0 && t.camera_count() == 0, "empty table");
    check(!t.may_hold(1) && !t.may_hold(2000), "empty may_hold false");

    check(!t.publish({{0, {2.f, 1.f, 1.f}, 0}}), "entity 0 refused");
    std::vector<kbody_phys::Table::Entry> too_many(kbody_phys::kMaxRows + 1);
    for (uint32_t i = 0; i < too_many.size(); ++i) too_many[i] = {i + 1, {2.f, 1.f, 1.f}, 0};
    check(!t.publish(too_many), "over capacity refused");

    check(t.publish({
              {7, {2.f, 1.f, 1.f}, 0},
              {9, {1.f, 1.5f, 1.f}, 0},
              {11, {1.f, 1.f, 0.75f}, 0},
          }),
          "publish players");
    check(t.live() == 3 && t.nonplayer() == 0, "counts player-only");
    check(t.collider_count() == 1 && t.move_count() == 2 && t.camera_count() == 1, "summary counts");
    check(t.may_hold(7) && t.may_hold(100) && !t.may_hold(2000) && !t.may_hold(0), "player fast path skips non-players");

    kbody_phys::Factors f;
    uint8_t flags = 0xFF;
    check(t.find_collider(7, &f, &flags) && f.colliders == 2.f && f.step == 1.f && f.camera == 1.f && flags == 0, "find 7");
    check(t.find(9, &f) && f.colliders == 1.f && f.step == 1.5f && f.camera == 1.f, "find 9");
    check(t.find(11, &f) && f.colliders == 1.f && f.step == 1.f && f.camera == 0.75f, "find 11");
    check(!t.find(8, &f), "missing entity");

    check(t.publish({{5000, {1.f, 1.f, 1.f}, kbody_phys::kEntryResetPending}}), "nonplayer reset entry");
    check(t.live() == 1 && t.nonplayer() == 1 && t.collider_count() == 1 && t.move_count() == 0 && t.camera_count() == 0,
          "reset-pending counts toward collider_count only");
    check(t.may_hold(5000), "nonplayer fast path open");
    check(t.find_collider(5000, &f, &flags) && (flags & kbody_phys::kEntryResetPending) != 0, "find reset flag");
}

void owners_rules() {
    kbody_phys::Table t;
    kbody_phys::Owners o(t, /*track_collider_resets=*/false);

    const KilnBodyPhysicsShape ok1{5, 1.5f, 1.2f, 1.3f};
    const KilnBodyPhysicsShape bad_e{0, 1.5f, 1.f, 1.f};
    const KilnBodyPhysicsShape bad_nan{5, std::numeric_limits<float>::quiet_NaN(), 1.f, 1.f};
    const KilnBodyPhysicsShape bad_inf{5, 1.f, std::numeric_limits<float>::infinity(), 1.f};
    const KilnBodyPhysicsShape bad_zero{5, 1.f, 1.f, 0.f};
    const KilnBodyPhysicsShape bad_neg{5, -1.f, 1.f, 1.f};

    check(o.apply(0, &ok1, 1, sizeof ok1, 0) == KILN_ERR_INVALID_ARGUMENT, "owner 0 refused");
    check(o.apply(1, nullptr, 1, sizeof ok1, 0) == KILN_ERR_INVALID_ARGUMENT, "null rows with count refused");
    check(o.apply(1, &ok1, 1, sizeof ok1 - 1, 0) == KILN_ERR_INVALID_ARGUMENT, "short row_size refused");
    check(o.apply(1, &ok1, 1, sizeof ok1, 2u) == KILN_ERR_INVALID_ARGUMENT, "unknown flags refused");
    check(o.apply(1, &bad_e, 1, sizeof ok1, 0) == KILN_ERR_INVALID_ARGUMENT, "entity 0 refused");
    check(o.apply(1, &bad_nan, 1, sizeof ok1, 0) == KILN_ERR_INVALID_ARGUMENT, "NaN refused");
    check(o.apply(1, &bad_inf, 1, sizeof ok1, 0) == KILN_ERR_INVALID_ARGUMENT, "Inf refused");
    check(o.apply(1, &bad_zero, 1, sizeof ok1, 0) == KILN_ERR_INVALID_ARGUMENT, "0 refused");
    check(o.apply(1, &bad_neg, 1, sizeof ok1, 0) == KILN_ERR_INVALID_ARGUMENT, "negative refused");

    // All-or-nothing batch validation
    const KilnBodyPhysicsShape mixed[2] = {ok1, bad_neg};
    check(o.apply(1, mixed, 2, sizeof ok1, 0) == KILN_ERR_INVALID_ARGUMENT && t.live() == 0, "all or nothing");

    // Multi-owner newest wins + fallback on clear_owner
    check(o.apply(1, &ok1, 1, sizeof ok1, 0) == KILN_OK, "owner 1 set");
    const KilnBodyPhysicsShape ok2{5, 2.f, 2.f, 2.f};
    check(o.apply(2, &ok2, 1, sizeof ok2, 0) == KILN_OK, "owner 2 overrides");
    kbody_phys::Factors f;
    check(t.find(5, &f) && f.colliders == 2.f && f.step == 2.f && f.camera == 2.f, "newest owner wins");
    o.clear_owner(2);
    kiln::retire::mark(987654);
    check(o.apply(987654, &ok2, 1, sizeof ok2, 0) == KILN_ERR_REVOKED, "retired owner cannot reapply");
    check(t.find(5, &f) && f.colliders == 1.5f && f.step == 1.2f && f.camera == 1.3f, "older owner returns");

    // Unit row removes entity; REPLACE drops owner's previous rows
    const KilnBodyPhysicsShape unit_row{5, 1.f, 1.f, 1.f};
    check(o.apply(1, &unit_row, 1, sizeof unit_row, 0) == KILN_OK && t.live() == 0, "unit row erases");

    const KilnBodyPhysicsShape batch[2] = {{10, 1.2f, 1.f, 1.f}, {11, 1.f, 1.4f, 1.f}};
    check(o.apply(1, batch, 2, sizeof ok1, 0) == KILN_OK && t.live() == 2, "two rows added");
    check(o.apply(1, nullptr, 0, sizeof ok1, KILN_BODY_PHYSICS_REPLACE) == KILN_OK && t.live() == 0,
          "replace with 0 clears owner");

    // Cap enforcement (>1024 active rows across owners rolls back cleanly)
    std::vector<KilnBodyPhysicsShape> full(kbody_phys::kMaxRows);
    for (uint32_t i = 0; i < kbody_phys::kMaxRows; ++i) full[i] = {i + 1, 1.5f, 1.f, 1.f};
    check(o.apply(1, full.data(), kbody_phys::kMaxRows, sizeof ok1, 0) == KILN_OK && t.live() == kbody_phys::kMaxRows,
          "1024 rows fit");
    const KilnBodyPhysicsShape extra{kbody_phys::kMaxRows + 1, 1.5f, 1.f, 1.f};
    check(o.apply(2, &extra, 1, sizeof extra, 0) == KILN_ERR_INVALID_ARGUMENT && o.rows(2) == 0 &&
              t.live() == kbody_phys::kMaxRows,
          "1025th active row rolled back");
    o.clear_all();
    check(t.live() == 0 && o.rows(1) == 0, "clear_all empties everything");
}

void collider_resets() {
    kbody_phys::Table t;
    kbody_phys::Owners srv(t, /*track_collider_resets=*/true);

    const KilnBodyPhysicsShape big{42, 2.f, 1.5f, 1.f};
    check(srv.apply(1, &big, 1, sizeof big, 0) == KILN_OK, "set scaled collider");
    check(t.collider_count() == 1 && srv.pending_reset_count() == 0, "no pending reset while active");

    // Drop colliders back to 1 while keeping step = 1.5 -> entity stays published with kEntryResetPending
    const KilnBodyPhysicsShape step_only{42, 1.f, 1.5f, 1.f};
    check(srv.apply(1, &step_only, 1, sizeof step_only, 0) == KILN_OK, "collider back to 1");
    check(srv.pending_reset_count() == 1 && t.collider_count() == 1, "reset pending keeps collider hook armed");
    kbody_phys::Factors f;
    uint8_t flags = 0;
    check(t.find_collider(42, &f, &flags) && f.colliders == 1.f && f.step == 1.5f &&
              (flags & kbody_phys::kEntryResetPending) != 0,
          "entry carries both step and reset flag");

    // Re-scaling colliders cancels the pending reset
    const KilnBodyPhysicsShape small{42, 0.5f, 1.f, 1.f};
    check(srv.apply(1, &small, 1, sizeof small, 0) == KILN_OK, "re-scale");
    check(srv.pending_reset_count() == 0 && t.collider_count() == 1, "re-scale clears pending reset");

    // Clearing the owner creates a standalone reset-pending entry
    srv.clear_owner(1);
    check(srv.pending_reset_count() == 1 && t.collider_count() == 1 && t.move_count() == 0,
          "clear_owner queues reset-pending");
    check(t.find_collider(42, &f, &flags) && f.colliders == 1.f && (flags & kbody_phys::kEntryResetPending) != 0,
          "standalone reset-pending row readable");
    check(!t.find(42, &f), "old server reset must not mask a new client movement row with the same id");

    // Prune ages pending reset for 19 ticks and drops it on tick 20
    for (int i = 0; i < 19; ++i) srv.prune_resets(20);
    check(srv.pending_reset_count() == 1 && t.collider_count() == 1, "kept for 19 ticks");
    srv.prune_resets(20);
    check(srv.pending_reset_count() == 0 && t.collider_count() == 0 && t.live() == 0, "pruned on tick 20");

    // clear_resets drops immediately (server world session change)
    check(srv.apply(1, &big, 1, sizeof big, 0) == KILN_OK, "set again");
    srv.clear_owner(1);
    check(srv.pending_reset_count() == 1, "pending again");
    srv.clear_resets();
    check(srv.pending_reset_count() == 0 && t.collider_count() == 0, "clear_resets drops immediately");

    const float huge = std::numeric_limits<float>::max();
    const KilnBodyPhysicsShape unsafe{42, huge, huge, huge};
    check(srv.apply(1, &big, 1, sizeof big, 0) == KILN_OK && srv.apply(1, &unsafe, 1, sizeof unsafe, 0) == KILN_OK &&
              t.find_collider(42, &f, &flags) && kbody_phys::unit(f) && (flags & kbody_phys::kEntryResetPending),
          "a finite but unrepresentable size resets an already resized collider");
    srv.clear_resets();

    // Two full replacements before the next physics step. Every former collider needs a chance to rebuild.
    std::vector<KilnBodyPhysicsShape> batch(kbody_phys::kMaxRows);
    for (uint32_t wave = 0; wave < 3; ++wave) {
        for (uint32_t i = 0; i < batch.size(); ++i)
            batch[i] = {wave * kbody_phys::kMaxRows + i + 1, 0.8f, 1.f, 1.f};
        check(srv.apply(1, batch.data(), batch.size(), sizeof big, KILN_BODY_PHYSICS_REPLACE) == KILN_OK,
              "replace a full collider table");
    }
    unsigned missing = 0;
    for (uint32_t i = 1; i <= 2 * kbody_phys::kMaxRows; ++i)
        if (!t.find_collider(i, &f, &flags) || !kbody_phys::unit(f) || !(flags & kbody_phys::kEntryResetPending)) ++missing;
    check(missing == 0, "all dropped collider rows survive until the next physics step");
    srv.prune_resets(1);
    check(t.live() == batch.size() && !t.find(1, &f) && t.find(batch.back().entity, &f) && f.colliders == 0.8f,
          "pruning leaves exactly the current batch");
}

void collider_pose_math() {
    kbody_phys::ColliderLayout bad;
    check(!kbody_phys::collider_layout(0x50, 0x50, 0x04, 0x74, 0x78, 2, &bad), "overlapping collider offsets rejected");
    check(!kbody_phys::collider_layout(0x54, 0x50, 0x04, 0x74, 0x77, 2, &bad), "flags overlapping scale rejected");
    check(!kbody_phys::collider_layout(0x54, 0x50, 0x04, 0x74, 0x78, 0, &bad), "no mirror bit rejected");
    check(!kbody_phys::collider_layout(0x54, 0x50, 0x04, 0x74, 0x78, 3, &bad), "two mirror bits rejected");
    check(!kbody_phys::collider_layout(0x54, 0x50, 0x04, 0x74, 0x78, 0x100, &bad), "mirror bit past a byte rejected");
    check(!kbody_phys::collider_layout(0x100, 0x50, 0x04, 0x74, 0x78, 2, &bad), "out-of-bounds collider offset rejected");

    kbody_phys::ColliderLayout l;
    check(kbody_phys::collider_layout(0x54, 0x50, 0x04, 0x74, 0x78, 2, &l) && l.ok && l.flags == 0x78 && l.mirror_bit == 2,
          "valid collider layout");

    uint8_t record[128]{};
    const uint32_t entity = 17;
    const uint32_t orig_hash = 0x12345678u;
    float rec_scale = 1.f;
    std::memcpy(record + 0x54, &entity, 4);
    std::memcpy(record + 0x04, &orig_hash, 4);
    std::memcpy(record + 0x74, &rec_scale, 4);
    record[0x50] = 0;  // ColliderCreate: shape_count = 0

    const float orig_pose[8] = {10.f, 20.f, 30.f, 1.f, 0.f, 0.f, 0.f, 1.f};
    float out_pose[8]{};
    bool rebuilt = false;

    // 1. Initial create at factor 2.0 (shape_count == 0 -> updates record.scale, does NOT flip template_hash)
    check(kbody_phys::prepare_collider_pose(record, orig_pose, l, 2.f, out_pose, &rebuilt), "initial scaled pose");
    check(rebuilt, "initial marked rebuilt");
    check(near(out_pose[0], 10.f) && near(out_pose[3], 2.f) && near(out_pose[7], 1.f), "scaled pose contents");
    check(near(orig_pose[3], 1.f), "caller pose untouched");
    uint32_t th = 0;
    std::memcpy(&rec_scale, record + 0x74, 4);
    std::memcpy(&th, record + 0x04, 4);
    check(near(rec_scale, 2.f) && th == orig_hash, "shape_count 0 updates record.scale without flipping hash");

    // 2. Subsequent tick with shape_count == 1, same factor 2.0 -> no rebuild, hash untouched, still returns scaled pose
    record[0x50] = 1;
    check(kbody_phys::prepare_collider_pose(record, orig_pose, l, 2.f, out_pose, &rebuilt), "steady state pose");
    check(!rebuilt, "steady state does not rebuild");
    std::memcpy(&th, record + 0x04, 4);
    check(near(out_pose[3], 2.f) && th == orig_hash, "steady state keeps hash and hands scaled pose");

    // 3. Live resize 2.0 -> 0.5 with shape_count == 1 -> flips template_hash ^= 1 and updates record.scale
    check(kbody_phys::prepare_collider_pose(record, orig_pose, l, 0.5f, out_pose, &rebuilt), "live resize");
    check(rebuilt, "live resize triggers rebuild");
    std::memcpy(&rec_scale, record + 0x74, 4);
    std::memcpy(&th, record + 0x04, 4);
    check(near(out_pose[3], 0.5f) && near(rec_scale, 0.5f) && th == (orig_hash ^ 1u), "live resize flips hash");

    // Simulate ShapeBuilder writing real template hash back
    std::memcpy(record + 0x04, &orig_hash, 4);

    // 4. Reset back to factor 1.0 -> flips template_hash ^= 1 and rebuilds back to 1.0
    check(kbody_phys::prepare_collider_pose(record, orig_pose, l, 1.f, out_pose, &rebuilt), "reset to 1.0");
    check(rebuilt, "reset triggers rebuild");
    std::memcpy(&rec_scale, record + 0x74, 4);
    std::memcpy(&th, record + 0x04, 4);
    check(near(out_pose[3], 1.f) && near(rec_scale, 1.f) && th == (orig_hash ^ 1u), "reset restores scale & flips hash");

    // Simulate ShapeBuilder finishing reset
    std::memcpy(record + 0x04, &orig_hash, 4);

    for (const float extreme : {std::numeric_limits<float>::max(), std::numeric_limits<float>::min()}) {
        check(!kbody_phys::prepare_collider_pose(record, orig_pose, l, extreme, out_pose, &rebuilt) && !rebuilt,
              "a scale with unrepresentable squared length never reaches Jolt");
    }

    // 5. Next tick at factor 1.0 -> complete no-op
    check(!kbody_phys::prepare_collider_pose(record, orig_pose, l, 1.f, out_pose, &rebuilt), "already vanilla is no-op");
    check(!rebuilt, "no-op does not rebuild");
}

// The game's collider mirror (docs/re/character-editor-body.md 3.2) copies a main-world record into a second
// ColliderWorld and calls ShapeBuilder with the SOURCE record's +scale as its pose scale: the hook keeps that at the
// effective scale, so a mirror record must never be multiplied again, only rebuilt when that scale changes.
void collider_mirror() {
    kbody_phys::ColliderLayout l;
    check(kbody_phys::collider_layout(0x54, 0x50, 0x04, 0x74, 0x78, 2, &l), "layout");
    const uint32_t hash = 0xCAFE0000u;
    float out_pose[8]{};
    bool rebuilt = false;

    // The main record at factor 2: built at 2, its +scale becomes 2 (what the mirror reads as its pose scale).
    uint8_t src[128]{};
    const float one = 1.f;
    std::memcpy(src + 0x74, &one, 4);
    const float game_pose[8] = {1.f, 2.f, 3.f, 1.f, 0.f, 0.f, 0.f, 1.f};
    const kbody_phys::Factors two{2.f, 1.f, 1.f};
    check(kbody_phys::plan_collider(src, game_pose, l, two, 0, out_pose, &rebuilt) && near(out_pose[3], 2.f) && rebuilt,
          "main record scaled by its factor");
    float src_scale = 0.f;
    std::memcpy(&src_scale, src + 0x74, 4);
    check(near(src_scale, 2.f), "main record +scale is the effective scale");

    // A new mirror record (allocator: shape_count 0, flags bit set, +scale not initialized): pose scale = source +scale.
    uint8_t mir[128];
    std::memset(mir, 0xA5, sizeof mir);
    mir[0x50] = 0;
    mir[0x78] = 2;
    std::memcpy(mir + 0x04, &hash, 4);
    const float mirror_pose[8] = {1.f, 2.f, 3.f, src_scale, 0.f, 0.f, 0.f, 1.f};
    float before[8];
    std::memcpy(before, mirror_pose, sizeof before);
    check(!kbody_phys::plan_collider(mir, mirror_pose, l, two, 0, out_pose, &rebuilt), "mirror pose never substituted");
    check(std::memcmp(before, mirror_pose, sizeof before) == 0, "mirror pose untouched (no second multiply)");
    float mir_scale = 0.f;
    uint32_t th = 0;
    std::memcpy(&mir_scale, mir + 0x74, 4);
    std::memcpy(&th, mir + 0x04, 4);
    check(near(mir_scale, 2.f) && th == hash, "new mirror record: +scale is its built scale, no flip before shapes");

    // Built (shape_count 1), same source scale: nothing happens.
    mir[0x50] = 1;
    uint8_t snap[128];
    std::memcpy(snap, mir, sizeof snap);
    check(!kbody_phys::plan_collider(mir, mirror_pose, l, two, 0, out_pose, &rebuilt) && !rebuilt &&
              std::memcmp(snap, mir, sizeof snap) == 0,
          "steady mirror record is left byte for byte");

    // The factor goes back to 1: the main record rebuilds to 1 (reset pending), then the mirror sees source +scale 1 and
    // rebuilds to 1 too, still without its pose being touched.
    const kbody_phys::Factors unit{1.f, 1.f, 1.f};
    src[0x50] = 1;
    check(kbody_phys::plan_collider(src, game_pose, l, unit, kbody_phys::kEntryResetPending, out_pose, &rebuilt) &&
              rebuilt && near(out_pose[3], 1.f),
          "main record rebuilds back to 1");
    std::memcpy(&src_scale, src + 0x74, 4);
    const float mirror_pose1[8] = {1.f, 2.f, 3.f, src_scale, 0.f, 0.f, 0.f, 1.f};
    check(!kbody_phys::plan_collider(mir, mirror_pose1, l, unit, kbody_phys::kEntryResetPending, out_pose, &rebuilt) &&
              rebuilt,
          "mirror record rebuilds when the source scale changed");
    std::memcpy(&mir_scale, mir + 0x74, 4);
    std::memcpy(&th, mir + 0x04, 4);
    check(near(mir_scale, 1.f) && th == (hash ^ 1u), "mirror record flips its hash to rebuild at 1");
}

void move_collider_math() {
    kbody_phys::MoveColliderLayout bad;
    check(!kbody_phys::move_collider_layout(32, 0, 2, 8, 12, &bad), "overlapping move offsets rejected");
    check(!kbody_phys::move_collider_layout(200, 0, 4, 8, 12, &bad), "oversized move config rejected");

    kbody_phys::MoveColliderLayout l;
    check(kbody_phys::move_collider_layout(32, 0, 4, 8, 12, &l) && l.ok, "valid MovementColliderConfig layout");

    uint8_t orig[32]{}, out[32]{};
    const float init[4] = {0.35f, 1.80f, 0.55f, 0.50f};
    std::memcpy(orig, init, sizeof init);
    orig[0x10] = 1;
    orig[0x11] = 1;
    const uint32_t mask = 0xA55A1234u;
    std::memcpy(orig + 0x14, &mask, 4);
    orig[0x1d] = 2;

    // Unit factors -> no-op
    check(!kbody_phys::scale_move_collider(orig, out, l, {1.f, 1.f, 2.f}), "unit colliders & step returns false");

    // Independent scaling: colliders = 2, step = 1.5
    check(kbody_phys::scale_move_collider(orig, out, l, {2.f, 1.5f, 1.f}), "scaled move collider");
    float got[4]{};
    std::memcpy(got, out, sizeof got);
    check(near(got[0], 0.70f) && near(got[1], 3.60f) && near(got[2], 0.825f) && near(got[3], 0.75f),
          "width/height by colliders, step voxels/props by step");
    check(out[0x10] == 1 && out[0x11] == 1 && out[0x1d] == 2 && std::memcmp(out + 0x14, &mask, 4) == 0,
          "non-scaled bytes preserved verbatim");
    // Original buffer untouched
    float orig_after[4]{};
    std::memcpy(orig_after, orig, sizeof orig_after);
    check(std::memcmp(orig_after, init, sizeof init) == 0, "shared template never mutated");

    check(!kbody_phys::scale_move_collider(orig, out, l, {1.1e19f, 1.f, 1.f}),
          "height squared overflows even when width squared fits");

    // Step only leaves width/height untouched
    check(kbody_phys::scale_move_collider(orig, out, l, {1.f, 3.f, 1.f}), "step only");
    std::memcpy(got, out, sizeof got);
    check(near(got[0], 0.35f) && near(got[1], 1.80f) && near(got[2], 1.65f) && near(got[3], 1.50f),
          "step only keeps width/height");

    const float huge = std::numeric_limits<float>::max();
    check(!kbody_phys::scale_move_collider(orig, out, l, {huge, 1.f, 1.f}),
          "an overflowing capsule never substitutes just its width");
    check(!kbody_phys::scale_move_collider(orig, out, l, {1.f, huge, 1.f}),
          "an unrepresentable step sweep stays vanilla");
    // Extreme small collider factor clamps safely above sweep margin (0.005 m) and divisor 0
    check(kbody_phys::scale_move_collider(orig, out, l, {0.001f, 0.001f, 1.f}), "tiny factor");
    std::memcpy(got, out, sizeof got);
    check(near(got[0], kbody_phys::kMinMoveWidth) && near(got[1], kbody_phys::kMinMoveHeight) &&
              near(got[2], 0.00055f) && near(got[3], 0.0005f),
          "tiny width/height safely floored above sweep margin");
}

void camera_profile_math() {
    kbody_phys::CameraProfileLayout bad;
    check(!kbody_phys::camera_profile_layout(0x30, 0x34, 0x38, 0x40, &bad), "local_z overlapping local_xy rejected");
    check(!kbody_phys::camera_profile_layout(0x30, 0x34, 0x3c, 0x80, &bad), "out-of-bounds distance rejected");

    kbody_phys::CameraProfileLayout l;
    check(kbody_phys::camera_profile_layout(0x30, 0x34, 0x3c, 0x40, &l) && l.ok, "valid camera profile layout");

    uint8_t prof[0x50]{};
    const float fov = 1.22f;
    const int64_t anchor[3] = {1000000LL, 2000000LL, 3000000LL};
    const float pivot_y = 1.75f, lx = 0.4f, ly = 0.1f, lz = -0.2f, dist = 3.0f;
    std::memcpy(prof + 0x14, &fov, 4);
    std::memcpy(prof + 0x18, anchor, sizeof anchor);
    std::memcpy(prof + 0x30, &pivot_y, 4);
    std::memcpy(prof + 0x34, &lx, 4);
    std::memcpy(prof + 0x38, &ly, 4);
    std::memcpy(prof + 0x3c, &lz, 4);
    std::memcpy(prof + 0x40, &dist, 4);

    uint8_t before[sizeof prof];
    std::memcpy(before, prof, sizeof prof);
    check(!kbody_phys::scale_camera_profile(prof, l, std::numeric_limits<float>::max()) &&
              std::memcmp(before, prof, sizeof prof) == 0,
          "camera overflow leaves the entire original profile intact");
    std::memcpy(prof, before, sizeof prof);
    check(!kbody_phys::scale_camera_profile(prof, l, 8.e18f) && std::memcmp(before, prof, sizeof prof) == 0,
          "when only the boom overflows, the camera still keeps the original pivot");
    check(!kbody_phys::scale_camera_profile(prof, l, 1.f), "factor 1 is no-op");
    check(kbody_phys::scale_camera_profile(prof, l, 2.f), "scale camera 2x");

    float got_fov = 0, got_py = 0, got_lx = 0, got_ly = 0, got_lz = 0, got_dist = 0;
    int64_t got_anchor[3]{};
    std::memcpy(&got_fov, prof + 0x14, 4);
    std::memcpy(got_anchor, prof + 0x18, sizeof got_anchor);
    std::memcpy(&got_py, prof + 0x30, 4);
    std::memcpy(&got_lx, prof + 0x34, 4);
    std::memcpy(&got_ly, prof + 0x38, 4);
    std::memcpy(&got_lz, prof + 0x3c, 4);
    std::memcpy(&got_dist, prof + 0x40, 4);
    check(near(got_py, 3.5f) && near(got_lx, 0.8f) && near(got_ly, 0.2f) && near(got_lz, -0.4f) &&
              near(got_dist, 6.0f),
          "pivot_y, local_xyz and distance scaled by 2x");
    check(near(got_fov, fov) && std::memcmp(got_anchor, anchor, sizeof anchor) == 0,
          "fov and world anchor untouched");

    // First-person (distance = 0) stays 0 while pivot_y scales
    const float zero = 0.f;
    std::memcpy(prof + 0x30, &pivot_y, 4);
    std::memcpy(prof + 0x40, &zero, 4);
    check(kbody_phys::scale_camera_profile(prof, l, 0.5f), "first-person 0.5x");
    std::memcpy(&got_py, prof + 0x30, 4);
    std::memcpy(&got_dist, prof + 0x40, 4);
    check(near(got_py, 0.875f) && near(got_dist, 0.f), "first-person distance stays 0");
}

// A shape of exactly 1 (or no shape) is the game's own path, byte for byte: nothing is published, so no hook arms; and
// where a hook is armed for someone else, the decisions body_physics.cpp makes for this entity leave the call's
// arguments and every game byte as they were.
void unit_is_the_game_path() {
    kbody_phys::Table t;
    kbody_phys::Owners srv(t, /*track_collider_resets=*/true);
    kbody_phys::Owners cli(t, /*track_collider_resets=*/false);

    // 1. Exactly 1 (BodyShape.Normal, or a drawn-only size: Colliders = Step = Camera = 1): no row, no hook.
    const KilnBodyPhysicsShape unit{7, 1.f, 1.f, 1.f};
    check(srv.apply(1, &unit, 1, sizeof unit, 0) == KILN_OK && cli.apply(1, &unit, 1, sizeof unit, 0) == KILN_OK,
          "unit rows accepted");
    kbody_phys::Factors f;
    check(t.live() == 0 && t.collider_count() == 0 && t.move_count() == 0 && t.camera_count() == 0 && !t.find(7, &f),
          "unit rows publish nothing: the collider, step and camera hooks stay unsubscribed");

    // 2. Hooks armed for another entity: an entity with no row is not found, so each hook returns before reading
    //    anything of the call. An entity whose only factor is the camera passes the collider and step hooks untouched.
    const KilnBodyPhysicsShape other{8, 2.f, 1.5f, 1.f};
    const KilnBodyPhysicsShape cam_only{9, 1.f, 1.f, 1.25f};
    check(srv.apply(1, &other, 1, sizeof other, 0) == KILN_OK && srv.apply(1, &cam_only, 1, sizeof cam_only, 0) == KILN_OK,
          "armed for others");
    check(t.collider_count() == 1 && t.move_count() == 1 && t.camera_count() == 1 && !t.find(7, &f), "7 still absent");

    kbody_phys::ColliderLayout l;
    check(kbody_phys::collider_layout(0x54, 0x50, 0x04, 0x74, 0x78, 2, &l), "layout");
    uint8_t record[128];
    for (int i = 0; i < 128; ++i) record[i] = static_cast<uint8_t>(i * 7 + 3);
    const float game_scale = 1.f;
    std::memcpy(record + 0x74, &game_scale, 4);
    record[0x50] = 2;
    uint8_t record_before[128];
    std::memcpy(record_before, record, sizeof record);
    const float pose[8] = {4.f, 5.f, 6.f, 1.f, 0.f, 0.7071f, 0.f, 0.7071f};
    float out_pose[8]{};
    bool rebuilt = true;
    uint8_t flags = 0xFF;
    check(t.find_collider(9, &f, &flags) && flags == 0, "camera-only entity found without a reset flag");
    check(!kbody_phys::plan_collider(record, pose, l, f, flags, out_pose, &rebuilt) && !rebuilt &&
              std::memcmp(record, record_before, sizeof record) == 0,
          "colliders 1: ShapeBuilder keeps the game's pose and the record is untouched");
    uint8_t cfg[32];
    for (int i = 0; i < 32; ++i) cfg[i] = static_cast<uint8_t>(0x40 + i);
    uint8_t cfg_before[32], copy[32]{};
    std::memcpy(cfg_before, cfg, sizeof cfg);
    kbody_phys::MoveColliderLayout ml;
    check(kbody_phys::move_collider_layout(32, 0, 4, 8, 12, &ml), "move layout");
    check(!kbody_phys::scale_move_collider(cfg, copy, ml, f) && std::memcmp(cfg, cfg_before, sizeof cfg) == 0,
          "colliders and step 1: ResolveActorCollider keeps the game's arg5");

    // 3. The camera hook with factor 1 leaves the evaluated profile byte for byte.
    kbody_phys::CameraProfileLayout cl;
    check(kbody_phys::camera_profile_layout(0x30, 0x34, 0x3c, 0x40, &cl), "camera layout");
    uint8_t prof[0x50], prof_before[0x50];
    for (int i = 0; i < 0x50; ++i) prof[i] = static_cast<uint8_t>(0x11 * (i & 7));
    std::memcpy(prof_before, prof, sizeof prof);
    check(!kbody_phys::scale_camera_profile(prof, cl, 1.f) && std::memcmp(prof, prof_before, sizeof prof) == 0,
          "camera 1: profile untouched");

    // 4. After a reset to 1 finished (the record is back at the game's scale), a reset-pending entry is a no-op too.
    srv.clear_owner(1);
    check(srv.apply(1, &other, 1, sizeof other, 0) == KILN_OK, "8 shaped again");
    const KilnBodyPhysicsShape other_unit{8, 1.f, 1.f, 1.f};
    check(srv.apply(1, &other_unit, 1, sizeof other_unit, 0) == KILN_OK && srv.pending_reset_count() == 1, "8 pending");
    check(t.find_collider(8, &f, &flags) && (flags & kbody_phys::kEntryResetPending) != 0 && f.colliders == 1.f, "8 reset entry");
    check(!kbody_phys::plan_collider(record, pose, l, f, flags, out_pose, &rebuilt) && !rebuilt &&
              std::memcmp(record, record_before, sizeof record) == 0,
          "reset pending on a record already at the game's scale: untouched");
    srv.clear_all();
    check(!t.live() && !t.collider_count() && !srv.pending_reset_count(),
          "a stopped server needs no more ticks to forget collider resets");
}

// Proven-interleaving concurrency test: 4 readers race a writer republishing until every reader has observed rows
// from at least 2 distinct publishes during the live write loop (zero torn rows, ASan + TSan clean).
void concurrent(int min_rounds) {
    constexpr int kReaders = 4;
    kbody_phys::Table t;
    std::atomic<bool> stop{false};
    std::atomic<int> started{0}, raced{0};
    std::atomic<uint64_t> reads{0}, torn{0};
    std::vector<std::thread> readers;
    for (int k = 0; k < kReaders; ++k) {
        readers.emplace_back([&] {
            kbody_phys::Factors f;
            uint8_t flags = 0;
            uint64_t n = 0;
            uint32_t seen = 0;
            bool counted = false;
            started.fetch_add(1);
            while (!stop.load()) {
                for (uint32_t e = 1; e <= 64; ++e) {
                    if (!t.find_collider(e, &f, &flags)) continue;
                    ++n;
                    if (flags && (flags != kbody_phys::kEntryResetPending || !kbody_phys::unit(f) || e <= 32))
                        torn.fetch_add(1);
                    if (!(f.colliders == f.step && f.step == f.camera && f.colliders >= 1.f && f.colliders <= 7.f)) {
                        torn.fetch_add(1);
                        continue;
                    }
                    seen |= 1u << static_cast<uint32_t>(f.colliders);
                }
                if (!counted && std::popcount(seen) >= 2) {
                    counted = true;
                    raced.fetch_add(1);
                }
            }
            reads.fetch_add(n);
        });
    }
    while (started.load() < kReaders) std::this_thread::yield();
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(120);
    std::vector<kbody_phys::Table::Entry> rows;
    int round = 0;
    for (; round < min_rounds || raced.load() < kReaders; ++round) {
        if (std::chrono::steady_clock::now() > deadline) break;
        const float v = 1.f + static_cast<float>(round % 7);
        rows.assign(round % 3 == 0 ? 32 : 64, kbody_phys::Table::Entry{});
        for (uint32_t i = 0; i < rows.size(); ++i) rows[i] = {i + 1, {v, v, v}, 0};
        std::vector<uint32_t> resets;
        for (uint32_t i = rows.size() + 1; i <= 64; ++i) resets.push_back(i);
        check(t.publish(rows, std::move(resets)), "publish while readers read");
        std::this_thread::yield();
    }
    stop.store(true);
    for (auto& th : readers) th.join();
    check(torn.load() == 0, "no reader saw a torn row");
    check(raced.load() == kReaders, "every reader observed rows from >= 2 publishes while writer ran");
    std::printf("body-physics: %d publishes raced %d readers (%llu reads)\n", round, kReaders,
                static_cast<unsigned long long>(reads.load()));
}

}  // namespace

int main(int argc, char** argv) {
    const bool threads_only = argc > 1 && std::strcmp(argv[1], "--threads-only") == 0;
    if (!threads_only) {
        table_basics();
        owners_rules();
        collider_resets();
        collider_pose_math();
        collider_mirror();
        unit_is_the_game_path();
        move_collider_math();
        camera_profile_math();
    }
    concurrent(threads_only ? 1000 : 400);
    if (g_fail) {
        std::fprintf(stderr, "body-physics: %d failure(s)\n", g_fail);
        return 1;
    }
    std::printf("body-physics: PASS\n");
    return 0;
}

// SPDX-License-Identifier: MIT
// Host unit + thread-safety tests for joint-attached creature hit shapes (hit_shapes_math.h).
#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>
#include <thread>
#include <vector>

#include "../hit_shapes_math.h"

namespace {

using namespace kcr::hit_shapes;

constexpr float kEps = 1e-4f;
int g_checks = 0;

void check(bool cond, const char* msg) {
    ++g_checks;
    if (!cond) {
        std::fprintf(stderr, "FAIL: %s\n", msg);
        std::abort();
    }
}

bool nearf(float a, float b, float eps = kEps) { return std::fabs(a - b) <= eps; }
bool neard(double a, double b, double eps = 1e-4) { return std::fabs(a - b) <= eps; }

// Build a column-major 4x4 matrix from rotation quaternion (x,y,z,w), translation (tx,ty,tz) and uniform scale s.
void make_col_major(const float q[4], const float t[3], float s, float m[16]) {
    const double x_in[3] = {s, 0.0, 0.0};
    const double y_in[3] = {0.0, s, 0.0};
    const double z_in[3] = {0.0, 0.0, s};
    double rx[3]{}, ry[3]{}, rz[3]{};
    quat_rotate(q, x_in, rx);
    quat_rotate(q, y_in, ry);
    quat_rotate(q, z_in, rz);
    m[0] = static_cast<float>(rx[0]); m[1] = static_cast<float>(rx[1]); m[2] = static_cast<float>(rx[2]); m[3] = 0.0f;
    m[4] = static_cast<float>(ry[0]); m[5] = static_cast<float>(ry[1]); m[6] = static_cast<float>(ry[2]); m[7] = 0.0f;
    m[8] = static_cast<float>(rz[0]); m[9] = static_cast<float>(rz[1]); m[10] = static_cast<float>(rz[2]); m[11] = 0.0f;
    m[12] = t[0]; m[13] = t[1]; m[14] = t[2]; m[15] = 1.0f;
}

void test_extract_joint_pose() {
    float m[16]{};
    const float id_q[4] = {0.0f, 0.0f, 0.0f, 1.0f};
    const float id_t[3] = {1.5f, -2.25f, 3.75f};
    make_col_major(id_q, id_t, 1.0f, m);
    float pos[3]{}, rot[4]{};
    check(extract_joint_pose(m, pos, rot), "identity matrix extracts");
    check(nearf(pos[0], 1.5f) && nearf(pos[1], -2.25f) && nearf(pos[2], 3.75f), "identity pos");
    check(nearf(std::fabs(rot[3]), 1.0f), "identity rot w");

    // 90-degree, 180-degree and arbitrary rotations with scale != 1 (Gram-Schmidt orthonormalizes)
    const float h = std::sqrt(0.5f);
    float arb[4] = {0.25f, -0.5f, 0.75f, 0.35f};
    normalize_quat(arb);
    const float qs[7][4] = {
        {h, 0, 0, h},
        {0, h, 0, h},
        {0, 0, h, h},
        {arb[0], arb[1], arb[2], arb[3]},
        {1, 0, 0, 0},
        {0, 1, 0, 0},
        {0, 0, 1, 0},
    };
    const float t[3] = {0.3f, 1.1f, -0.8f};
    const double probe[3] = {1.0, 2.0, -0.5};
    for (int i = 0; i < 7; ++i) {
        make_col_major(qs[i], t, 2.5f, m);
        check(extract_joint_pose(m, pos, rot), "rotated+scaled matrix extracts");
        double want[3]{}, got[3]{};
        quat_rotate(qs[i], probe, want);
        quat_rotate(rot, probe, got);
        check(neard(want[0], got[0]) && neard(want[1], got[1]) && neard(want[2], got[2]),
              "extracted quat matches rotation");
    }

    // Non-finite entry fails cleanly
    m[0] = std::nanf("");
    check(!extract_joint_pose(m, pos, rot), "NaN matrix rejected");
}

void test_compose_child_transform() {
    // Parent at (10, 5, -20), rotated +90 deg around Y, scale = 2.0
    const float h = std::sqrt(0.5f);
    WorldTransformRaw parent{};
    parent.pos[0] = static_cast<int64_t>(std::llround(10.0 * kFixedScale));
    parent.pos[1] = static_cast<int64_t>(std::llround(5.0 * kFixedScale));
    parent.pos[2] = static_cast<int64_t>(std::llround(-20.0 * kFixedScale));
    parent.rot[0] = 0.0f; parent.rot[1] = h; parent.rot[2] = 0.0f; parent.rot[3] = h;
    parent.scale[0] = parent.scale[1] = parent.scale[2] = 2.0f;

    // Joint at unscaled model-space (1.0, 0.5, 0.0), rotated +90 deg around Z
    const float jpos[3] = {1.0f, 0.5f, 0.0f};
    const float jrot[4] = {0.0f, 0.0f, h, h};

    WorldTransformRaw child{};
    compose_child_transform(parent, jpos, jrot, &child);

    // Scaled joint pos = (2, 1, 0). Rotated +90 deg around Y: (x,y,z) -> (z, y, -x) = (0, 1, -2).
    // World pos = (10, 5, -20) + (0, 1, -2) = (10, 6, -22).
    check(neard(static_cast<double>(child.pos[0]) / kFixedScale, 10.0), "child world X");
    check(neard(static_cast<double>(child.pos[1]) / kFixedScale, 6.0), "child world Y");
    check(neard(static_cast<double>(child.pos[2]) / kFixedScale, -22.0), "child world Z");
    check(nearf(child.scale[0], 2.0f) && nearf(child.scale[1], 2.0f) && nearf(child.scale[2], 2.0f),
          "child inherits scale");

    // Combined rotation transforms local +X (1,0,0) -> joint +90Z -> (0,1,0) -> parent +90Y -> (0,1,0)
    const double x_axis[3] = {1.0, 0.0, 0.0};
    double out_v[3]{};
    quat_rotate(child.rot, x_axis, out_v);
    check(neard(out_v[0], 0.0) && neard(out_v[1], 1.0) && neard(out_v[2], 0.0), "child combined rotation");

    // Round-trip through 52-byte wire format
    uint8_t buf[52]{};
    check(write_world_transform_bytes(buf, sizeof buf, child), "write transform bytes");
    WorldTransformRaw rt{};
    check(read_world_transform_bytes(buf, sizeof buf, &rt), "read transform bytes");
    check(rt.pos[0] == child.pos[0] && rt.pos[1] == child.pos[1] && rt.pos[2] == child.pos[2], "pos round-trip");
    check(nearf(rt.scale[0], 2.0f), "scale round-trip");
}

// Whether a new creature may give up its own colliders for hit shapes: only while the program that moves them can run.
void test_program_can_run() {
    check(program_can_run(true, KILN_OK, KILN_PROGRAM_PENDING), "accepted and waiting for the world: it will run");
    check(program_can_run(true, KILN_OK, KILN_PROGRAM_ACTIVE), "running");
    check(!program_can_run(false, KILN_OK, KILN_PROGRAM_ACTIVE), "kiln.world never took it (its table is full)");
    check(!program_can_run(true, KILN_OK, KILN_PROGRAM_REFUSED), "the world refused it (a component it doesn't know)");
    check(!program_can_run(true, KILN_OK, KILN_PROGRAM_FAULTED), "off after a fault");
    check(!program_can_run(true, KILN_OK, KILN_PROGRAM_SKIPPED), "the game skips it");
    check(!program_can_run(true, KILN_ERR_NOT_FOUND, KILN_PROGRAM_PENDING), "kiln.world doesn't know it");
}

void test_toggle_and_live_scale_rebuild() {
    float built_scale = 0.0f;
    bool active = false;

    // Initial sync while enabled at scale 1.0 -> turns ON, records built_scale = 1.0
    active = next_toggle_state(true, active, 1.0f, &built_scale);
    check(active && nearf(built_scale, 1.0f), "initial enable turns ON at scale 1.0");

    // Steady scale 1.0 -> stays ON
    active = next_toggle_state(true, active, 1.0f, &built_scale);
    check(active && nearf(built_scale, 1.0f), "steady scale stays ON");

    // Runtime scale change 1.0 -> 2.0 while active -> 1-step OFF pulse so game collider program rebuilds ScaledShape
    active = next_toggle_state(true, active, 2.0f, &built_scale);
    check(!active && nearf(built_scale, 2.0f), "scale change pulses OFF for 1 step");

    // Next step -> turns back ON at scale 2.0
    active = next_toggle_state(true, active, 2.0f, &built_scale);
    check(active && nearf(built_scale, 2.0f), "next step turns back ON at scale 2.0");

    // Toggle disabled -> OFF
    active = next_toggle_state(false, active, 2.0f, &built_scale);
    check(!active && nearf(built_scale, 2.0f), "disable turns OFF");

    // Scale change while disabled -> stays OFF and tracks new scale 3.0
    active = next_toggle_state(false, active, 3.0f, &built_scale);
    check(!active && nearf(built_scale, 3.0f), "disabled tracks scale 3.0 without turning ON");

    // Re-enable at scale 3.0 -> turns ON immediately
    active = next_toggle_state(true, active, 3.0f, &built_scale);
    check(active && nearf(built_scale, 3.0f), "re-enable turns ON directly at scale 3.0");
}

void test_registry_many_shapes_and_toggles() {
    Registry reg;
    // 30 parts across 25 distinct joints (joints 0..4 each carry 2 shapes; proves >= 24 shapes & 0 slots!)
    std::vector<KilnHitShapePartDesc> descs;
    for (uint32_t i = 0; i < 30; ++i) {
        KilnHitShapePartDesc d{};
        d.size = sizeof d;
        d.part_entity = 5000u + i;
        d.joint_index = static_cast<uint16_t>(i % 25);
        d.enabled = (i == 28 || i == 29) ? 0 : 1;
        d.damage_factor = (i == 0) ? 2.0f : (i == 1) ? 0.25f : (i == 2) ? 0.0f : 1.0f;
        d.rest_pos[0] = static_cast<float>(i) * 0.1f;
        d.rest_rot[3] = 1.0f;
        std::string nm;
        if (i == 0) nm = "head";
        else if (i == 1 || i == 2) nm = "shell";
        else if (i == 28) nm = "claw_L";
        else if (i == 29) nm = "claw_R";
        else if (i % 7 == 0) nm = "";
        else nm = "seg_" + std::to_string(i);
        std::strncpy(d.name, nm.c_str(), sizeof(d.name) - 1);
        descs.push_back(d);
    }

    check(reg.bind(1, 1001, 0x1234, descs.data(), static_cast<uint32_t>(descs.size())), "bind 30 parts");
    uint32_t cc = 0, pc = 0;
    reg.stats(&cc, &pc);
    check(cc == 1 && pc == 30, "stats 1 creature 30 parts");

    // Verify lookup_part for named, shared, unnamed, and 0x/2x factors
    KilnHitShapeHitInfo info{};
    info.size = sizeof info;
    check(reg.lookup_part(5000, &info) && info.found && info.parent == 1001 &&
              nearf(info.damage_factor, 2.0f) && std::strcmp(info.name, "head") == 0,
          "lookup head 2.0x");
    check(reg.lookup_part(5001, &info) && info.found && nearf(info.damage_factor, 0.25f) &&
              std::strcmp(info.name, "shell") == 0,
          "lookup shell 0.25x");
    check(reg.lookup_part(5002, &info) && info.found && nearf(info.damage_factor, 0.0f) &&
              std::strcmp(info.name, "shell") == 0,
          "lookup shell 0.0x");
    check(reg.lookup_part(5007, &info) && info.found && nearf(info.damage_factor, 1.0f) && info.name[0] == '\0',
          "lookup unnamed shape");
    check(!reg.lookup_part(9999, &info) && !info.found, "unknown part returns not found");

    // Toggle shared name "shell" off -> matches 2 parts
    uint32_t matched = 0;
    check(reg.set_enabled(1001, "shell", false, &matched) && matched == 2, "disable shared name matches 2");
    check(reg.set_enabled(1001, "claw_L", true, &matched) && matched == 1, "enable claw_L matches 1");

    std::vector<KilnHitShapePartState> states(30);
    for (auto& s : states) s.size = sizeof s;
    uint32_t total = 0;
    check(reg.get(1001, states.data(), 30, &total) && total == 30, "get 30 parts");
    check(states[0].enabled == 1, "head still enabled");
    check(states[1].enabled == 0 && states[2].enabled == 0, "both shell parts disabled");
    check(states[28].enabled == 1 && states[29].enabled == 0, "claw_L on, claw_R still off");

    // Export pose mats update on unique joints (25 unique indices for 30 parts)
    const auto reqs = reg.snapshot_requests();
    check(reqs.size() == 1 && reqs[0].joints.size() == 25, "25 unique joints requested for 30 parts");
    std::vector<float> mats(25 * 16, 0.0f);
    const float id_q[4] = {0, 0, 0, 1};
    for (size_t j = 0; j < 25; ++j) {
        const float jt[3] = {static_cast<float>(j), 1.0f, -2.0f};
        make_col_major(id_q, jt, 1.0f, &mats[j * 16]);
    }
    check(reg.update_pose_mats(1001, mats.data(), 25, 42), "update_pose_mats succeeds");

    int verified_joint3 = 0;
    reg.for_each_mut([&](TrackedCreature& cr) {
        check(cr.has_live_pose && cr.pose_step == 42, "live pose recorded at step 42");
        for (const auto& pt : cr.parts) {
            if (pt.joint_index == 3) {
                const auto& lp = cr.live_poses[pt.unique_slot];
                check(nearf(lp.pos[0], 3.0f) && nearf(lp.pos[1], 1.0f) && nearf(lp.pos[2], -2.0f),
                      "joint 3 pose synced to all parts on joint 3");
                ++verified_joint3;
            }
        }
        return true;
    });
    check(verified_joint3 == 2, "two parts share joint 3");

    check(reg.unbind(1001), "unbind succeeds");
    reg.stats(&cc, &pc);
    check(cc == 0 && pc == 0, "empty after unbind");
    check(!reg.lookup_part(5000, &info), "part lookup empty after unbind");
}

void test_concurrent_tsan() {
    Registry reg;
    KilnHitShapePartDesc d{};
    d.size = sizeof d;
    d.part_entity = 8001;
    d.joint_index = 4;
    d.enabled = 1;
    d.damage_factor = 1.5f;
    d.rest_rot[3] = 1.0f;
    std::strcpy(d.name, "tail_tip");
    check(reg.bind(1, 2001, 0x5678, &d, 1), "tsan bind");

    std::thread combat_worker([&] {
        for (int i = 0; i < 4000; ++i) {
            KilnHitShapeHitInfo info{};
            info.size = sizeof info;
            if (reg.lookup_part(8001, &info)) {
                check(nearf(info.damage_factor, 1.5f), "concurrent lookup factor");
            }
        }
    });
    std::thread anim_worker([&] {
        float m[16]{};
        const float id_q[4] = {0, 0, 0, 1};
        for (int i = 0; i < 2000; ++i) {
            const float jt[3] = {static_cast<float>(i) * 0.01f, 0.0f, 0.0f};
            make_col_major(id_q, jt, 1.0f, m);
            reg.update_pose_mats(2001, m, 1, static_cast<uint64_t>(i));
        }
    });
    for (int i = 0; i < 1000; ++i) {
        uint32_t m = 0;
        reg.set_enabled(2001, "tail_tip", (i & 1) == 0, &m);
    }
    combat_worker.join();
    anim_worker.join();
    reg.clear();
}

void test_scale_pulse_vs_same_step_mod_toggle() {
    // Case 1: Active at scale 1.0 -> same step: scale changes 1.0 -> 2.0 AND mod toggles OFF -> OFF wins and STAYS OFF.
    {
        float built = 1.0f;
        bool active = true;
        float next_built = built;
        bool want = next_toggle_state(false, active, 2.0f, &next_built);
        check(!want && nearf(next_built, 2.0f), "same-step scale + mod disable turns OFF");
        active = want;
        built = next_built;
        // Next step: stays OFF (does NOT pulse back ON!)
        want = next_toggle_state(false, active, 2.0f, &next_built);
        check(!want && nearf(next_built, 2.0f), "same-step mod disable stays OFF on next step");
    }

    // Case 2: Active at scale 1.0 -> step 1: scale changes 1.0 -> 2.0 (pulse OFF); before step 2: mod toggles OFF -> stays OFF.
    {
        float built = 1.0f;
        bool active = true;
        float next_built = built;
        bool want = next_toggle_state(true, active, 2.0f, &next_built);
        check(!want && nearf(next_built, 2.0f), "step 1 scale pulse OFF");
        active = want;
        built = next_built;
        want = next_toggle_state(false, active, 2.0f, &next_built);
        check(!want && nearf(next_built, 2.0f), "step 2 mod disable during pulse stays OFF");
    }

    // Case 3: Disabled at scale 1.0 -> same step: scale changes 1.0 -> 2.0 AND mod toggles ON -> activates directly at 2.0.
    {
        float built = 1.0f;
        bool active = false;
        float next_built = built;
        bool want = next_toggle_state(true, active, 2.0f, &next_built);
        check(want && nearf(next_built, 2.0f), "same-step scale + mod enable activates directly at new scale");
    }

    // Case 4: Transient write failure during scale pulse does not lose built_scale; retries on next step.
    {
        float built = 1.0f;
        bool active = true;
        float next_built = built;
        bool want = next_toggle_state(true, active, 2.5f, &next_built);
        check(!want && nearf(next_built, 2.5f), "pulse wants OFF");
        // Simulate write_other failure -> do NOT commit active or built!
        float retry_built = built;
        bool retry_want = next_toggle_state(true, active, 2.5f, &retry_built);
        check(!retry_want && nearf(retry_built, 2.5f), "failed toggle write retries OFF pulse on next step");
    }
}

void test_pose_bounds_teleport_and_owner_release() {
    // Pose joint bounds check prevents OOB access in anim/ExportJoints
    const uint16_t ok_joints[3] = {0, 12, 49};
    const uint16_t oob_joints[3] = {0, 50, 12};
    check(validate_pose_joint_indices(ok_joints, 3, 50), "indices < joint_count pass");
    check(!validate_pose_joint_indices(oob_joints, 3, 50), "index == joint_count rejected");
    check(!validate_pose_joint_indices(ok_joints, 3, 0), "joint_count == 0 rejected");
    check(!validate_pose_joint_indices(ok_joints, 3, 70000), "absurd joint_count rejected");
    check(!validate_pose_joint_indices(nullptr, 1, 50), "null joints rejected");

    // Teleport detection threshold (> 8 m snaps LastTransform)
    const int64_t p0[3] = {0, 0, 0};
    const int64_t p_walk[3] = {static_cast<int64_t>(0.5 * kFixedScale), 0, 0};
    const int64_t p_tp[3] = {static_cast<int64_t>(12.0 * kFixedScale), 0, 0};
    check(!parent_teleported(p0, p_walk), "normal 0.5 m step is not a teleport");
    check(parent_teleported(p0, p_tp), "12 m jump is a teleport");

    // Owner release removes only that owner's creatures; no artificial 256/512 cap
    Registry reg;
    std::vector<KilnHitShapePartDesc> many;
    for (uint32_t i = 0; i < 600; ++i) {
        KilnHitShapePartDesc d{};
        d.size = sizeof d;
        d.part_entity = 10000u + i;
        d.joint_index = static_cast<uint16_t>(i % 300);  // 300 unique joints > old 256 cap, 600 parts > old 512 cap
        d.enabled = 1;
        d.damage_factor = 1.0f;
        d.rest_rot[3] = 1.0f;
        many.push_back(d);
    }
    check(reg.bind(11, 3001, 0x1111, many.data(), static_cast<uint32_t>(many.size())), "bind 600 parts / 300 joints without artificial cap");

    KilnHitShapePartDesc other{};
    other.size = sizeof other;
    other.part_entity = 20001;
    other.joint_index = 2;
    other.enabled = 1;
    other.damage_factor = 1.5f;
    other.rest_rot[3] = 1.0f;
    check(reg.bind(22, 3002, 0x2222, &other, 1), "bind owner 22 creature");

    const auto removed = reg.unbind_owner(11);
    check(removed.size() == 1 && removed[0] == 3001, "unbind_owner removes owner 11 creature");
    uint32_t cc = 0, pc = 0;
    reg.stats(&cc, &pc);
    check(cc == 1 && pc == 1, "owner 22 creature remains intact");
    KilnHitShapeHitInfo info{};
    info.size = sizeof info;
    check(!reg.lookup_part(10000, &info), "owner 11 part removed");
    check(reg.lookup_part(20001, &info) && info.parent == 3002, "owner 22 part still present");
}

void test_pose_filter_and_part_recycle_prune() {
    // 1. Lock-free PoseFilter: zero false negatives, low false positive rate, concurrent widen/store TSan-safe.
    PoseFilter filter;
    const std::vector<uintptr_t> tracked = {0x140001000ULL, 0x140002800ULL, 0x140009400ULL};
    const auto mask = PoseFilter::mask_of(tracked);
    filter.widen(mask);
    filter.store(mask);
    for (uintptr_t a : tracked) check(filter.might_contain(a), "tracked pose always passes filter");

    int non_tracked_rejected = 0;
    for (uintptr_t i = 0; i < 1000; ++i) {
        const uintptr_t other = 0x200000000ULL + i * 0x400ULL;
        if (!filter.might_contain(other)) ++non_tracked_rejected;
    }
    check(non_tracked_rejected > 950, "PoseFilter rejects >95% of unrelated skeletons without locking");

    // Concurrent readers + writer under TSan
    std::atomic<bool> stop{false};
    std::thread reader([&] {
        while (!stop.load(std::memory_order_relaxed)) {
            (void)filter.might_contain(0x140001000ULL);
            (void)filter.might_contain(0x999900000ULL);
        }
    });
    for (int i = 0; i < 2000; ++i) {
        const auto m2 = PoseFilter::mask_of({0x140001000ULL, 0x140000000ULL + static_cast<uintptr_t>(i) * 64});
        filter.widen(m2);
        filter.store(m2);
    }
    stop.store(true, std::memory_order_relaxed);
    reader.join();
    filter.clear();
    check(!filter.might_contain(0x140001000ULL), "cleared PoseFilter rejects everything");

    // 2. Child part entity ID recycling & duplicate/self-part rejection
    Registry reg;
    KilnHitShapePartDesc bad_self{};
    bad_self.size = sizeof bad_self;
    bad_self.part_entity = 4001;  // equals parent
    bad_self.rest_rot[3] = 1.0f;
    check(!reg.bind(1, 4001, 0xAAAA, &bad_self, 1), "parent cannot bind itself as a child part");

    KilnHitShapePartDesc dup[2]{};
    dup[0].size = dup[1].size = sizeof(KilnHitShapePartDesc);
    dup[0].part_entity = dup[1].part_entity = 5001;
    dup[0].rest_rot[3] = dup[1].rest_rot[3] = 1.0f;
    check(!reg.bind(1, 4001, 0xAAAA, dup, 2), "duplicate part_entity in one bind rejected");

    KilnHitShapePartDesc parts[2]{};
    parts[0].size = parts[1].size = sizeof(KilnHitShapePartDesc);
    parts[0].part_entity = 6001;
    parts[0].joint_index = 1;
    parts[0].damage_factor = 2.0f;
    parts[0].enabled = 1;
    parts[0].rest_rot[3] = 1.0f;
    std::strcpy(parts[0].name, "head");
    parts[1].part_entity = 6002;
    parts[1].joint_index = 2;
    parts[1].damage_factor = 0.5f;
    parts[1].enabled = 1;
    parts[1].rest_rot[3] = 1.0f;
    std::strcpy(parts[1].name, "shell");
    const uintptr_t part_tpls[2] = {0xB001, 0xB002};
    check(reg.bind(1, 4001, 0xAAAA, parts, 2, part_tpls), "bind with child template_infos");

    // Simulate part 6002's entity ID being recycled to an unrelated template 0xDEAD while parent & 6001 stay alive.
    reg.prune(
        [](const TrackedCreature& c) { return c.parent == 4001 && c.template_info == 0xAAAA; },
        [](const TrackedPart& p) {
            const uintptr_t live_tpl = (p.entity == 6002) ? 0xDEAD : p.template_info;
            return live_tpl == p.template_info;
        });

    uint32_t cc = 0, pc = 0;
    reg.stats(&cc, &pc);
    check(cc == 1 && pc == 1, "recycled child part pruned while parent and healthy part survive");
    KilnHitShapeHitInfo info{};
    info.size = sizeof info;
    check(reg.lookup_part(6001, &info) && info.found, "healthy part 6001 still resolves");
    check(!reg.lookup_part(6002, &info) && !info.found, "recycled part 6002 removed from by_part_");

    // When the remaining part is also gone, parent entry is removed cleanly.
    reg.prune([](const TrackedCreature&) { return true; }, [](const TrackedPart&) { return false; });
    reg.stats(&cc, &pc);
    check(cc == 0 && pc == 0, "creature removed once all child parts are gone");

    // 3. PoseIndex concurrent rebuild: staying pose NEVER suffers a false negative while other poses churn,
    // and clear() bumps epoch so a stale rebuild started before clear() never resurrects cleared entries.
    PoseIndex idx;
    const uintptr_t stay_pose = 0x140001000ULL;
    const uint64_t ep0 = idx.epoch();
    std::unordered_map<uintptr_t, PoseTarget> init_map;
    init_map.emplace(stay_pose, PoseTarget{101, 0x9000, 0x01000001u, {1, 2, 3}});
    idx.rebuild(ep0, std::move(init_map), 1);

    std::atomic<bool> stop_idx{false};
    std::atomic<uint64_t> misses{0};
    std::thread pose_reader([&] {
        std::vector<uint16_t> joints;
        while (!stop_idx.load(std::memory_order_relaxed)) {
            KilnEntity p = 0;
            uintptr_t sys = 0;
            uint32_t h = 0;
            if (!idx.lookup(stay_pose, &p, &sys, &h, joints) || p != 101 || joints.size() != 3) {
                misses.fetch_add(1, std::memory_order_relaxed);
            }
            (void)idx.lookup(0x777770000ULL, &p, &sys, &h, joints);
        }
    });
    for (int i = 0; i < 1500; ++i) {
        std::unordered_map<uintptr_t, PoseTarget> m;
        m.emplace(stay_pose, PoseTarget{101, 0x9000, 0x01000001u, {1, 2, 3}});
        if ((i & 1) == 0) {
            const uintptr_t churn = 0x150000000ULL + static_cast<uintptr_t>(i) * 0x100ULL;
            m.emplace(churn, PoseTarget{200u + static_cast<uint32_t>(i), 0x9000, 0x01000002u, {4, 5}});
        }
        idx.rebuild(ep0, std::move(m), static_cast<uint32_t>(m.size()));
    }
    stop_idx.store(true, std::memory_order_relaxed);
    pose_reader.join();
    check(misses.load() == 0, "PoseIndex never produces a false negative for a staying pose across concurrent rebuilds");

    // Stale rebuild after clear() must NOT resurrect entries.
    const uint64_t before_clear = idx.epoch();
    idx.clear();
    check(!idx.any_tracked() && idx.epoch() != before_clear, "PoseIndex::clear resets count and bumps epoch");
    std::unordered_map<uintptr_t, PoseTarget> stale_map;
    stale_map.emplace(stay_pose, PoseTarget{101, 0x9000, 0x01000001u, {1, 2, 3}});
    idx.rebuild(before_clear, std::move(stale_map), 1);
    std::vector<uint16_t> out_j;
    KilnEntity out_p = 0;
    check(!idx.any_tracked() && !idx.lookup(stay_pose, &out_p, nullptr, nullptr, out_j),
          "stale rebuild after clear() cannot resurrect entries");
}

void test_must_write_transform() {
    const auto metres = [](double m) { return static_cast<int64_t>(m * kFixedScale); };
    const auto bytes_of = [](const WorldTransformRaw& tf) {
        std::array<uint8_t, kTransformBytes> out{};
        write_world_transform_bytes(out.data(), kTransformBytes, tf);
        return out;
    };
    constexpr bool on = false, off = true, settles = true;

    WorldTransformRaw parent{};
    parent.pos[0] = metres(3845.25);
    parent.pos[1] = metres(766.0);
    parent.pos[2] = metres(-1480.5);
    const float joint_pos[3] = {0.3f, 1.2f, -0.1f};
    const float joint_rot[4] = {0.0f, 0.38268343f, 0.0f, 0.92387953f};
    WorldTransformRaw first{};
    compose_child_transform(parent, joint_pos, joint_rot, &first);
    const auto now = bytes_of(first);

    WorldTransformRaw again{};
    compose_child_transform(parent, joint_pos, joint_rot, &again);
    check(!must_write_transform(now.data(), again, on, false), "a part whose place is the same is not written");
    check(must_write_transform(now.data(), again, on, settles), "spawn, switch to on and teleport are written, also to the same place");
    check(must_write_transform(nullptr, again, on, false), "a part whose place cannot be read is written");
    check(must_write_transform(nullptr, again, off, false), "a part that is off and cannot be read is written");

    WorldTransformRaw moved = first;
    moved.pos[2] += 1;
    check(must_write_transform(now.data(), moved, on, false), "the smallest step of a place is written");
    moved = first;
    moved.rot[0] = std::nextafter(moved.rot[0], 1.0f);
    check(must_write_transform(now.data(), moved, on, false), "the smallest turn is written");
    const float other_pos[3] = {0.3f, 1.25f, -0.1f};
    compose_child_transform(parent, other_pos, joint_rot, &moved);
    check(must_write_transform(now.data(), moved, on, false), "a changed offset on the joint is written");
    WorldTransformRaw bigger = parent;
    bigger.scale[0] = bigger.scale[1] = bigger.scale[2] = 1.5f;
    const float at_joint[3] = {0.0f, 0.0f, 0.0f};
    WorldTransformRaw small{}, big{};
    compose_child_transform(parent, at_joint, joint_rot, &small);
    compose_child_transform(bigger, at_joint, joint_rot, &big);
    check(must_write_transform(bytes_of(small).data(), big, on, false), "another size at the same place is written");

    // The game moved the part after the last write: what Kiln wants is what it wrote before, and the world has something else.
    WorldTransformRaw by_the_game = first;
    by_the_game.pos[1] -= metres(0.5);
    check(must_write_transform(bytes_of(by_the_game).data(), first, on, false), "a part that the game moved is put back");

    WorldTransformRaw away = first;
    away.pos[0] += metres(15.9);
    check(!must_write_transform(now.data(), away, off, false), "a part that is off is not written while its creature is near");
    away.pos[0] = first.pos[0] + metres(12.0);
    away.pos[2] = first.pos[2] + metres(12.0);
    check(must_write_transform(now.data(), away, off, false), "a part that is off is not left behind");
    away.pos[0] = INT64_MAX;
    away.pos[2] = INT64_MIN;
    check(must_write_transform(now.data(), away, off, false), "a place at the end of the numbers is far away");
    auto broken = now;
    const float nan = std::nanf("");
    std::memcpy(broken.data() + 24, &nan, sizeof nan);
    check(must_write_transform(broken.data(), first, on, false) && must_write_transform(broken.data(), first, off, false),
          "a transform that is no number is replaced");
}

}  // namespace

int main() {
    test_must_write_transform();
    test_extract_joint_pose();
    test_compose_child_transform();
    test_program_can_run();
    test_toggle_and_live_scale_rebuild();
    test_scale_pulse_vs_same_step_mod_toggle();
    test_pose_bounds_teleport_and_owner_release();
    test_registry_many_shapes_and_toggles();
    test_pose_filter_and_part_recycle_prune();
    test_concurrent_tsan();
    std::printf("hit-shapes-test: %d checks passed, 0 failed\n", g_checks);
    return 0;
}

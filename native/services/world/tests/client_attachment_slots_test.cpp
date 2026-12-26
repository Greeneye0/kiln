// SPDX-License-Identifier: MIT
// Host unit tests for client_attachment_slots_math.h and client_attachment_slots.cpp.
// Verifies:
//   1. Exact 3x3 math equivalence M_new * B == (M_new * inv(M_old)) * (M_old * B) across arbitrary
//      rotations, translations, non-uniform scales, and all 36 slot bitmasks.
//   2. Position-only fast path, no-op cases, origin-mismatch guard, singular/zero/NaN/Inf/unnormalized
//      quaternion safety.
//   3. Reflected layout validation across every client build dump in sigdb/types/client/*.json plus
//      negative mutation tests and shifted-offset layouts.
//   4. End-to-end client_attachment_slots.cpp wrap lifecycle (server skip, client ready/pre/wrap,
//      empty slice, mounted rider retargeting, >16 entity overflow, ClientEntityAnimation/DespawnLink
//      exclusion, wrong storage, world stop/restart, and wrap refusal).
//   5. A rider on their way (rider_view.cpp): the program sees the place of the frame, the component gets the server's back,
//      and what the rider holds comes along.
//   6. A rider on a slot of the mount (rider_seat.h): the program sees them where the slot of this frame puts them.
#include <array>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <map>
#include <memory>
#include <string>
#include <thread>
#include <vector>

#include "game_functions/world.g.h"
#include "nlohmann/json.hpp"
#include "services/game_functions_core.h"
#include "../client_attachment_slots.h"
#include "../client_attachment_slots_math.h"
#include "../drawn_slots.h"
#include "../rider_seat.h"
#include "../rider_view.h"
#include "../world_internal.h"
#include "../wraps.h"
#include "ai_target_builds.h"

namespace kw {

// ---- Fake kiln.world environment for linking and driving client_attachment_slots.cpp ----
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 42;
Layout L{};
Features F{};

void logf(int, const char*, ...) {}

uint32_t fnv1a(std::string_view s, uint32_t h) {
    for (unsigned char c : s) h = (h ^ c) * 0x01000193u;
    return h;
}

uint32_t component_hash(std::string_view name) {
    if (name.find("::") != std::string_view::npos) return fnv1a(name);
    return fnv1a(name, fnv1a("keen::ecs::"));
}

namespace {

struct FakeEntityData {
    std::vector<uint8_t> render_tf;
    std::vector<uint8_t> next_render_tf;
    std::vector<uint8_t> anim_slots;
    std::vector<uint8_t> attachment;       // EntityAttachment as the server sent it
    std::vector<uint8_t> seen_attachment;  // and as the program read it
    bool follows = false;                  // the program moves the rider's x by the offset it reads
    bool has_anim_slots = false;
    bool has_anim_graph2 = false;
    bool has_client_entity_anim = false;
    bool has_despawn_link = false;
};

struct FakeWorldEnv {
    uint32_t side = KILN_SIDE_CLIENT;
    bool feat_programs = true;
    bool feat_lifecycle = true;
    const KilnTypesApi* types = nullptr;
    uintptr_t client_world_addr = 0;
    uint64_t client_session = 0;
    bool has_client_dir = false;
    int32_t prog_index = 608;
    bool prog_present = true;
    std::vector<std::string> write_list = {"RenderTransform"};
    std::vector<std::string> read_list = {"EntityAttachment"};
    const void* rider_table = nullptr;
    const void* drawn_table = nullptr;  // published once a process: reset() leaves it
    int read_slots = 0;

    KilnHandle next_wrap = 100;
    KilnHandle active_wrap = 0;
    KilnWrapStageFn wrap_fn = nullptr;
    void* wrap_user = nullptr;
    int32_t wrap_stage = -1;
    uint32_t wrap_world_kind = 99;
    KilnResult wrap_rc = KILN_OK;
    uint32_t wrap_info_state = KILN_WRAP_ACTIVE;
    uint32_t wrap_info_disabled = KILN_WRAP_OK;
    std::string wrap_info_detail;
    int unwrap_calls = 0;
    uint32_t fault_component_hash = 0;

    std::map<KilnEntity, FakeEntityData> entities;
    std::vector<KilnEntity> slice_entities;
    std::atomic<int> orig_calls{0};
    std::atomic<int> iter_calls{0};
    uint8_t dummy_tag = 1;

    void reset() {
        side = KILN_SIDE_CLIENT;
        feat_programs = true;
        feat_lifecycle = true;
        types = nullptr;
        client_world_addr = 0;
        client_session = 0;
        has_client_dir = false;
        prog_index = 608;
        prog_present = true;
        write_list = {"RenderTransform"};
        read_list = {"EntityAttachment"};
        read_slots = 0;
        next_wrap = 100;
        active_wrap = 0;
        wrap_fn = nullptr;
        wrap_user = nullptr;
        wrap_stage = -1;
        wrap_world_kind = 99;
        wrap_rc = KILN_OK;
        wrap_info_state = KILN_WRAP_ACTIVE;
        wrap_info_disabled = KILN_WRAP_OK;
        wrap_info_detail.clear();
        unwrap_calls = 0;
        fault_component_hash = 0;
        entities.clear();
        slice_entities.clear();
        orig_calls.store(0);
        iter_calls.store(0);
    }
} g_env;

struct FakeSliceRange {
    const KilnEntity* entities = nullptr;
    size_t count = 0;
};

thread_local uint64_t t_current_iter[4]{};
thread_local KilnEntity t_current_iter_entity = 0;

uint32_t KILN_CALL fake_side() { return g_env.side; }
bool KILN_CALL fake_feature(KilnStr name) {
    const std::string_view n(name.ptr ? name.ptr : "", name.len);
    if (n == "world.programs") return g_env.feat_programs;
    if (n == "world.lifecycle") return g_env.feat_lifecycle;
    return false;
}
KilnResult KILN_CALL fake_register_service(KilnOwner, KilnStr name, const void* table) {
    if (std::string_view(name.ptr, name.len) == "kiln.internal.rider_view") g_env.rider_table = table;
    if (std::string_view(name.ptr, name.len) == "kiln.internal.drawn_slots") g_env.drawn_table = table;
    return KILN_OK;
}
uintptr_t KILN_CALL fake_world(uint32_t kind) {
    return kind == KILN_WORLD_CLIENT ? g_env.client_world_addr : 0;
}

}  // namespace

const KilnTypesApi* program_types() { return g_env.types; }

bool seh_copy(void* out, const void* source, size_t size) {
    if (!out || !source) return false;
    std::memcpy(out, source, size);
    return true;
}

uint64_t KILN_CALL game_world_session(uint32_t kind) {
    return kind == KILN_WORLD_CLIENT ? g_env.client_session : 0;
}

int32_t KILN_CALL game_program_find(uint32_t kind, KilnStr name) {
    if (kind != KILN_WORLD_CLIENT || !g_env.has_client_dir || !g_env.prog_present) return -1;
    if (std::string_view(name.ptr, name.len) == "client_entity_attachment") return g_env.prog_index;
    return -1;
}

bool game_programs_has_directory(uint32_t kind) {
    return kind == KILN_WORLD_CLIENT && g_env.has_client_dir;
}

int32_t KILN_CALL game_program_list(uint32_t kind, int32_t index, int32_t list, KilnStr* names, uint32_t cap) {
    if (kind != KILN_WORLD_CLIENT || index != g_env.prog_index ||
        (list != KILN_GAME_LIST_WRITE && list != KILN_GAME_LIST_READ)) return -1;
    const auto& from = list == KILN_GAME_LIST_WRITE ? g_env.write_list : g_env.read_list;
    const uint32_t n = static_cast<uint32_t>(from.size());
    for (uint32_t i = 0; i < n && i < cap; ++i) names[i] = KilnStr{from[i].data(), from[i].size()};
    return static_cast<int32_t>(n);
}

KilnResult KILN_CALL game_program_wrap(KilnOwner, uint32_t world_kind, int32_t index, int32_t stage, int32_t,
                                       KilnWrapStageFn fn_cb, void* user, KilnHandle* out) {
    if (out) *out = 0;
    if (g_env.wrap_rc != KILN_OK) return g_env.wrap_rc;
    if (world_kind != KILN_WORLD_CLIENT || index != g_env.prog_index) return KILN_ERR_INVALID_ARGUMENT;
    g_env.active_wrap = g_env.next_wrap++;
    g_env.wrap_fn = fn_cb;
    g_env.wrap_user = user;
    g_env.wrap_stage = stage;
    g_env.wrap_world_kind = world_kind;
    if (out) *out = g_env.active_wrap;
    return KILN_OK;
}

KilnResult KILN_CALL game_program_unwrap(KilnHandle h) {
    ++g_env.unwrap_calls;
    if (h == g_env.active_wrap) {
        g_env.active_wrap = 0;
        g_env.wrap_fn = nullptr;
    }
    return KILN_OK;
}

KilnResult KILN_CALL game_wrap_info(KilnHandle h, KilnGameWrapInfo* out) {
    if (!out || h != g_env.active_wrap) return KILN_ERR_NOT_FOUND;
    const uint32_t sz = out->size;
    std::memset(out, 0, sizeof(*out));
    out->size = sz;
    out->state = g_env.wrap_info_state;
    out->disabled = g_env.wrap_info_disabled;
    std::snprintf(out->detail, sizeof(out->detail), "%s", g_env.wrap_info_detail.c_str());
    return KILN_OK;
}

KilnResult KILN_CALL game_slice_iterate(KilnGameSlice* slice, KilnSliceEntityFn each, void* user) {
    g_env.iter_calls.fetch_add(1, std::memory_order_relaxed);
    const KilnEntity* ptr = g_env.slice_entities.data();
    size_t n = g_env.slice_entities.size();
    if (slice && slice->internal) {
        const auto* range = static_cast<const FakeSliceRange*>(slice->internal);
        ptr = range->entities;
        n = range->count;
    }
    for (uint32_t row = 0; row < n; ++row) {
        t_current_iter_entity = ptr[row];
        if (each(t_current_iter, row, t_current_iter_entity, user)) break;
    }
    t_current_iter_entity = 0;
    return KILN_OK;
}

void* KILN_CALL game_slice_slot(KilnGameSlice*, const uint64_t* iter, int32_t list, int32_t i,
                                uint32_t* size, uint8_t* writable) {
    if (size) *size = 0;
    if (writable) *writable = 0;
    if (iter == t_current_iter && list == KILN_GAME_LIST_READ && i >= 0 && static_cast<size_t>(i) < g_env.read_list.size() &&
        g_env.read_list[static_cast<size_t>(i)] == "EntityAttachment") {
        ++g_env.read_slots;
        const auto rider = g_env.entities.find(t_current_iter_entity);
        if (rider == g_env.entities.end() || rider->second.attachment.empty()) return nullptr;
        if (size) *size = static_cast<uint32_t>(rider->second.attachment.size());
        return rider->second.attachment.data();
    }
    if (iter != t_current_iter || list != KILN_GAME_LIST_WRITE || i < 0 ||
        static_cast<size_t>(i) >= g_env.write_list.size())
        return nullptr;
    if (g_env.write_list[static_cast<size_t>(i)] != "RenderTransform") return nullptr;
    const auto it = g_env.entities.find(t_current_iter_entity);
    if (it == g_env.entities.end()) return nullptr;
    if (size) *size = static_cast<uint32_t>(it->second.render_tf.size());
    if (writable) *writable = 1;
    return it->second.render_tf.data();
}

KilnResult KILN_CALL game_slice_run_original(KilnGameSlice* slice) {
    g_env.orig_calls.fetch_add(1, std::memory_order_relaxed);
    const KilnEntity* ptr = g_env.slice_entities.data();
    size_t n = g_env.slice_entities.size();
    if (slice && slice->internal) {
        const auto* range = static_cast<const FakeSliceRange*>(slice->internal);
        ptr = range->entities;
        n = range->count;
    }
    for (size_t i = 0; i < n; ++i) {
        auto it = g_env.entities.find(ptr[i]);
        if (it != g_env.entities.end() && !it->second.next_render_tf.empty()) {
            it->second.render_tf = it->second.next_render_tf;
        }
        if (it != g_env.entities.end() && !it->second.attachment.empty()) {
            auto& e = it->second;
            e.seen_attachment = e.attachment;
            if (e.follows) {
                float x = 0;
                std::memcpy(&x, e.attachment.data() + 4, sizeof x);
                int64_t place = 0;
                std::memcpy(&place, e.render_tf.data(), sizeof place);
                place += static_cast<int64_t>(std::llround(double(x) * 4294967296.0));
                std::memcpy(e.render_tf.data(), &place, sizeof place);
            }
        }
    }
    return KILN_OK;
}

}  // namespace kw

namespace {

using namespace kw::client_attachment_slots;

int g_checks = 0;
int g_failures = 0;

void check(bool ok, const char* why) {
    ++g_checks;
    if (!ok) {
        ++g_failures;
        std::fprintf(stderr, "FAIL: %s\n", why);
    }
}

bool near_d(double a, double b, double eps) {
    return std::isfinite(a) && std::isfinite(b) && std::abs(a - b) <= eps;
}

bool near_f(float a, float b, float eps) {
    return std::isfinite(a) && std::isfinite(b) && std::abs(a - b) <= eps;
}

int64_t to_fixed(double metres) {
    return static_cast<int64_t>(std::llround(metres * 4294967296.0));
}

void quat_from_axis_angle(double ax, double ay, double az, double rad, float out[4]) {
    const double len = std::sqrt(ax * ax + ay * ay + az * az);
    const double s = std::sin(rad * 0.5) / len;
    const double c = std::cos(rad * 0.5);
    out[0] = static_cast<float>(ax * s);
    out[1] = static_cast<float>(ay * s);
    out[2] = static_cast<float>(az * s);
    out[3] = static_cast<float>(c);
}

// Reference model of enshrouded.exe #605 update_animation_graph_slots_2 (0x324b10 + 0xfa28e0 + 0x449f0 + 0xea420).
struct BoneMat3x4 {
    float col[4][3]{};
};

SlotComponentLayout standard_layout() {
    SlotComponentLayout l{};
    l.render_transform_size = 176;
    l.rt_pos_offset[0] = 0;
    l.rt_pos_offset[1] = 8;
    l.rt_pos_offset[2] = 16;
    l.rt_quat_offset = 24;
    l.rt_scale_offset = 40;
    l.rt_copy_size = 52;
    l.anim_slot_size = 1760;
    l.anim_slot_hash = kw::component_hash("AnimationGraphSlotComponent");
    l.slots_initialized_offset = 0;
    l.origin_offset[0] = 8;
    l.origin_offset[1] = 16;
    l.origin_offset[2] = 24;
    l.local_slots_offset = 32;
    l.slot_stride = 48;
    l.slot_count = 36;
    l.col_offset[0] = 0;
    l.col_offset[1] = 12;
    l.col_offset[2] = 24;
    l.col_offset[3] = 36;
    l.valid = true;
    return l;
}

void encode_render_transform(uint8_t* dst, const SlotComponentLayout& l, const WorldTransformData& tf) {
    for (unsigned i = 0; i < 3; ++i)
        std::memcpy(dst + l.rt_pos_offset[i], &tf.position[i], sizeof(tf.position[i]));
    std::memcpy(dst + l.rt_quat_offset, tf.orientation, sizeof(tf.orientation));
    std::memcpy(dst + l.rt_scale_offset, tf.scale, sizeof(tf.scale));
}

void fill_slots_like_605(uint8_t* slot_bytes, const SlotComponentLayout& l, const WorldTransformData& tf,
                         uint64_t mask, const std::array<BoneMat3x4, 36>& bones, uint8_t sentinel = 0xA5) {
    std::memset(slot_bytes, sentinel, l.anim_slot_size);
    std::memcpy(slot_bytes + l.slots_initialized_offset, &mask, sizeof(mask));
    for (unsigned i = 0; i < 3; ++i)
        std::memcpy(slot_bytes + l.origin_offset[i], &tf.position[i], sizeof(tf.position[i]));

    Mat3 m{};
    const bool ok = quat_scale_to_mat3(tf.orientation, tf.scale, &m);
    check(ok, "reference #605 transform matrix is valid");

    for (uint32_t i = 0; i < l.slot_count; ++i) {
        if (((mask >> i) & 1u) == 0) continue;
        uint8_t* slot_at = slot_bytes + l.local_slots_offset + static_cast<size_t>(i) * l.slot_stride;
        for (unsigned col = 0; col < 4; ++col) {
            float out_col[3]{};
            mat3_mul_vec3(m, bones[i].col[col], out_col);
            std::memcpy(slot_at + l.col_offset[col], out_col, sizeof(out_col));
        }
    }
}

std::array<BoneMat3x4, 36> make_test_bones() {
    std::array<BoneMat3x4, 36> bones{};
    for (uint32_t i = 0; i < 36; ++i) {
        float q[4]{};
        quat_from_axis_angle(1.0 + 0.3 * i, -0.7 + 0.2 * i, 0.5 + 0.1 * i, 0.17 * i + 0.4, q);
        const float s[3] = {1.0f + 0.02f * i, 0.9f + 0.01f * i, 1.1f - 0.01f * i};
        Mat3 r{};
        quat_scale_to_mat3(q, s, &r);
        for (int c = 0; c < 3; ++c)
            for (int row = 0; row < 3; ++row)
                bones[i].col[c][row] = static_cast<float>(r.col[c][row]);
        // Non-zero bone translation relative to entity origin (hand/shield/quiver offset in metres).
        bones[i].col[3][0] = -0.45f + 0.05f * static_cast<float>(i);
        bones[i].col[3][1] = 0.85f + 0.03f * static_cast<float>(i);
        bones[i].col[3][2] = 0.30f - 0.04f * static_cast<float>(i);
    }
    return bones;
}

void compare_slots_against_reference(const uint8_t* actual, const uint8_t* expected,
                                     const SlotComponentLayout& l, uint64_t mask,
                                     float eps, const char* label) {
    uint64_t mask_a = 0, mask_e = 0;
    int64_t orig_a[3]{}, orig_e[3]{};
    check(read_slot_header(actual, l.anim_slot_size, l, &mask_a, orig_a) &&
              read_slot_header(expected, l.anim_slot_size, l, &mask_e, orig_e),
          label);
    check(mask_a == mask_e && origin_matches_position(orig_a, orig_e), label);

    for (uint32_t i = 0; i < l.slot_count; ++i) {
        const uint8_t* sa = actual + l.local_slots_offset + static_cast<size_t>(i) * l.slot_stride;
        const uint8_t* se = expected + l.local_slots_offset + static_cast<size_t>(i) * l.slot_stride;
        if (((mask >> i) & 1u) == 0) {
            check(std::memcmp(sa, se, l.slot_stride) == 0, label);
            continue;
        }
        for (unsigned col = 0; col < 4; ++col) {
            float va[3]{}, ve[3]{};
            std::memcpy(va, sa + l.col_offset[col], sizeof(va));
            std::memcpy(ve, se + l.col_offset[col], sizeof(ve));
            for (int r = 0; r < 3; ++r) {
                if (!near_f(va[r], ve[r], eps)) {
                    std::fprintf(stderr, "  mismatch %s slot=%u col=%u row=%d: actual=%g expected=%g diff=%g\n",
                                 label, i, col, r, va[r], ve[r], std::abs(va[r] - ve[r]));
                    check(false, label);
                    return;
                }
            }
        }
    }
    check(true, label);
}

void test_quat_and_mat3_basics() {
    const float q_id[4] = {0, 0, 0, 1};
    const float s_one[3] = {1, 1, 1};
    Mat3 m{};
    check(quat_scale_to_mat3(q_id, s_one, &m), "identity quat to mat3");
    check(near_d(m.col[0][0], 1, 1e-12) && near_d(m.col[1][1], 1, 1e-12) && near_d(m.col[2][2], 1, 1e-12) &&
              near_d(m.col[0][1], 0, 1e-12) && near_d(m.col[1][0], 0, 1e-12) && near_d(mat3_det(m), 1, 1e-12),
          "identity matrix entries and det");

    // +90 deg about +Z: +X -> +Y, +Y -> -X, +Z -> +Z (exact right-handed column-major convention of 0x449f0).
    float qz[4]{};
    quat_from_axis_angle(0, 0, 1, 3.14159265358979323846 * 0.5, qz);
    check(quat_scale_to_mat3(qz, s_one, &m), "+Z 90deg quat to mat3");
    check(near_d(m.col[0][0], 0, 1e-6) && near_d(m.col[0][1], 1, 1e-6) && near_d(m.col[0][2], 0, 1e-6) &&
              near_d(m.col[1][0], -1, 1e-6) && near_d(m.col[1][1], 0, 1e-6) && near_d(m.col[1][2], 0, 1e-6) &&
              near_d(m.col[2][2], 1, 1e-6),
          "+Z 90deg rotation matches enshrouded.exe 0x449f0");

    // +90 deg about +Y: +Z -> +X, +X -> -Z, +Y -> +Y.
    float qy[4]{};
    quat_from_axis_angle(0, 1, 0, 3.14159265358979323846 * 0.5, qy);
    check(quat_scale_to_mat3(qy, s_one, &m), "+Y 90deg quat to mat3");
    check(near_d(m.col[0][2], -1, 1e-6) && near_d(m.col[2][0], 1, 1e-6) && near_d(m.col[1][1], 1, 1e-6),
          "+Y 90deg rotation matches right-handed basis");

    // Non-uniform scale multiplies columns 0, 1, 2 (matching 0xfa28e0).
    const float s_nonu[3] = {2.0f, 3.0f, 5.0f};
    Mat3 ms{}, inv{};
    check(quat_scale_to_mat3(qz, s_nonu, &ms), "non-uniform scale matrix");
    check(near_d(ms.col[0][1], 2.0, 1e-6) && near_d(ms.col[1][0], -3.0, 1e-6) && near_d(ms.col[2][2], 5.0, 1e-6),
          "non-uniform scale scales each column");
    check(mat3_invert(ms, &inv), "invert scaled matrix");
    const Mat3 prod = mat3_mul(ms, inv);
    for (int c = 0; c < 3; ++c)
        for (int r = 0; r < 3; ++r)
            check(near_d(prod.col[c][r], c == r ? 1.0 : 0.0, 1e-12), "M * inv(M) == I");

    // -q and unnormalized 3.5*q produce identical rotation matrix to q.
    float q_neg[4] = {-qz[0], -qz[1], -qz[2], -qz[3]};
    float q_scaled[4] = {qz[0] * 3.5f, qz[1] * 3.5f, qz[2] * 3.5f, qz[3] * 3.5f};
    Mat3 m_neg{}, m_scaled{};
    check(quat_scale_to_mat3(q_neg, s_nonu, &m_neg) && quat_scale_to_mat3(q_scaled, s_nonu, &m_scaled),
          "negated and unnormalized quaternions convert");
    for (int c = 0; c < 3; ++c)
        for (int r = 0; r < 3; ++r)
            check(near_d(ms.col[c][r], m_neg.col[c][r], 1e-12) &&
                      near_d(ms.col[c][r], m_scaled.col[c][r], 1e-6),
                  "-q and 3.5*q match R(q)");
}

void test_retarget_equivalence_and_bitmasks() {
    const SlotComponentLayout layout = standard_layout();
    const auto bones = make_test_bones();

    struct Scenario {
        const char* name;
        WorldTransformData old_tf;
        WorldTransformData new_tf;
    };

    WorldTransformData t1_old{{to_fixed(125.4), to_fixed(42.1), to_fixed(-880.25)}, {0, 0, 0, 1}, {1, 1, 1}};
    quat_from_axis_angle(0.2, 0.9, -0.3, 1.15, t1_old.orientation);
    WorldTransformData t1_new{{to_fixed(128.9), to_fixed(43.8), to_fixed(-875.0)}, {0, 0, 0, 1}, {1, 1, 1}};
    quat_from_axis_angle(-0.6, 0.5, 0.7, 2.35, t1_new.orientation);

    // Non-uniform scales + 180-degree rotation + large negative/positive world coords.
    WorldTransformData t2_old{{to_fixed(-9421.75), to_fixed(-120.5), to_fixed(8123.125)}, {0, 0, 0, 1}, {0.65f, 1.85f, 1.25f}};
    quat_from_axis_angle(0, 1, 0, 3.14159265358979323846, t2_old.orientation);
    WorldTransformData t2_new{{to_fixed(7321.5), to_fixed(610.25), to_fixed(-4192.0)}, {0, 0, 0, 1}, {1.4f, 0.75f, 2.3f}};
    quat_from_axis_angle(1.0, -2.0, 0.5, 0.87, t2_new.orientation);

    // Unnormalized quaternions + negative reflection scale.
    WorldTransformData t3_old{{to_fixed(10.0), to_fixed(20.0), to_fixed(30.0)}, {0, 0, 0, 1}, {-1.2f, 0.9f, 1.5f}};
    quat_from_axis_angle(0.3, -0.4, 0.8, 1.9, t3_old.orientation);
    for (float& c : t3_old.orientation) c *= 2.75f;
    WorldTransformData t3_new{{to_fixed(-5.0), to_fixed(22.5), to_fixed(44.25)}, {0, 0, 0, 1}, {1.1f, -1.3f, 0.8f}};
    quat_from_axis_angle(-0.8, 0.2, 0.5, 2.7, t3_new.orientation);
    for (float& c : t3_new.orientation) c *= 0.4f;

    const Scenario scenarios[] = {
        {"arbitrary rotation + translation", t1_old, t1_new},
        {"non-uniform scale + 180deg flip + large world coords", t2_old, t2_new},
        {"unnormalized quats + negative scale", t3_old, t3_new},
    };

    // Test every individual slot bit 0..35 plus composite masks plus out-of-range high bits.
    std::vector<uint64_t> masks;
    for (uint32_t bit = 0; bit < 36; ++bit) masks.push_back(uint64_t{1} << bit);
    masks.push_back((uint64_t{1} << 8) | (uint64_t{1} << 9) | (uint64_t{1} << 16));  // HandR + HandL + quiver/Generic00
    masks.push_back(0xAAAAAAAAFull);
    masks.push_back(0x555555555ull);
    masks.push_back(0xFFFFFFFFFull);
    masks.push_back(0xFFFFFFFFFull | (uint64_t{1} << 40) | (uint64_t{1} << 63));  // high bits must be ignored safely

    std::vector<uint8_t> actual(layout.anim_slot_size);
    std::vector<uint8_t> expected(layout.anim_slot_size);

    for (const auto& sc : scenarios) {
        for (uint64_t mask : masks) {
            fill_slots_like_605(actual.data(), layout, sc.old_tf, mask, bones, 0x5C);
            fill_slots_like_605(expected.data(), layout, sc.new_tf, mask, bones, 0x5C);

            const RetargetStatus rc = retarget_animation_graph_slots(
                actual.data(), static_cast<uint32_t>(actual.size()), layout, sc.old_tf, sc.new_tf, true);
            check(rc == RetargetStatus::Updated, sc.name);
            compare_slots_against_reference(actual.data(), expected.data(), layout, mask, 2e-5f, sc.name);
        }
    }

    // Position-only fast path: localSlots must stay bit-for-bit identical while origin updates.
    WorldTransformData pos_new = t1_old;
    pos_new.position[0] = to_fixed(999.125);
    pos_new.position[1] = to_fixed(-50.5);
    pos_new.position[2] = to_fixed(4321.75);
    const uint64_t full_mask = 0xFFFFFFFFFull;
    fill_slots_like_605(actual.data(), layout, t1_old, full_mask, bones, 0x33);
    const std::vector<uint8_t> before_pos_only = actual;
    const RetargetDelta pos_delta = compute_retarget_delta(t1_old, pos_new);
    check(pos_delta.status == RetargetStatus::Updated && !pos_delta.linear_changed, "position-only fast path detected");
    check(apply_retarget_delta(actual.data(), static_cast<uint32_t>(actual.size()), layout, pos_delta,
                               t1_old.position) == RetargetStatus::Updated,
          "position-only apply succeeds");
    int64_t new_orig[3]{};
    uint64_t read_mask = 0;
    check(read_slot_header(actual.data(), static_cast<uint32_t>(actual.size()), layout, &read_mask, new_orig) &&
              origin_matches_position(new_orig, pos_new.position),
          "position-only updates origin");
    check(std::memcmp(actual.data() + layout.local_slots_offset,
                      before_pos_only.data() + layout.local_slots_offset,
                      static_cast<size_t>(layout.slot_count) * layout.slot_stride) == 0,
          "position-only leaves localSlots bit-exact");

    // Multi-frame riding sequence (200 frames): gravity drop + rollback vs smooth Hermite horse movement.
    for (int frame = 0; frame < 200; ++frame) {
        const double t = frame * (1.0 / 60.0);
        WorldTransformData pred_tf{};
        pred_tf.position[0] = to_fixed(100.0 + 4.5 * t);
        pred_tf.position[1] = to_fixed(50.0 - 0.5 * 9.81 * std::fmod(t, 0.1) * std::fmod(t, 0.1));
        pred_tf.position[2] = to_fixed(-200.0 + 2.0 * std::sin(t));
        quat_from_axis_angle(0.05, 1.0, -0.02, 0.4 * t, pred_tf.orientation);
        pred_tf.scale[0] = pred_tf.scale[1] = pred_tf.scale[2] = 1.0f;

        WorldTransformData horse_tf{};
        horse_tf.position[0] = to_fixed(100.0 + 4.5 * (t - 0.06667));
        horse_tf.position[1] = to_fixed(51.2 + 0.15 * std::sin(8.0 * t));
        horse_tf.position[2] = to_fixed(-200.0 + 2.0 * std::sin(t - 0.06667));
        quat_from_axis_angle(0.08 * std::sin(3.0 * t), 1.0, 0.06 * std::cos(3.0 * t), 0.4 * (t - 0.06667) + 0.12,
                             horse_tf.orientation);
        horse_tf.scale[0] = horse_tf.scale[1] = horse_tf.scale[2] = 1.0f;

        const uint64_t rider_mask = (uint64_t{1} << 8) | (uint64_t{1} << 9) | (uint64_t{1} << 2) | (uint64_t{1} << 16);
        fill_slots_like_605(actual.data(), layout, pred_tf, rider_mask, bones, 0x77);
        fill_slots_like_605(expected.data(), layout, horse_tf, rider_mask, bones, 0x77);
        check(retarget_animation_graph_slots(actual.data(), static_cast<uint32_t>(actual.size()), layout,
                                             pred_tf, horse_tf, true) == RetargetStatus::Updated,
              "riding frame retargets");
        compare_slots_against_reference(actual.data(), expected.data(), layout, rider_mask, 1e-5f, "riding frame");
    }
}

void test_noop_and_malformed_inputs() {
    const SlotComponentLayout layout = standard_layout();
    const auto bones = make_test_bones();
    const uint64_t mask = (uint64_t{1} << 8) | (uint64_t{1} << 9);

    WorldTransformData valid_old{{to_fixed(1.0), to_fixed(2.0), to_fixed(3.0)}, {0, 0, 0, 1}, {1, 1, 1}};
    WorldTransformData valid_new{{to_fixed(4.0), to_fixed(5.0), to_fixed(6.0)}, {0, 0, 0, 1}, {1, 1, 1}};
    quat_from_axis_angle(0, 1, 0, 0.7, valid_new.orientation);

    std::vector<uint8_t> buf(layout.anim_slot_size);
    fill_slots_like_605(buf.data(), layout, valid_old, mask, bones, 0x42);
    const std::vector<uint8_t> untouched = buf;

    // 1. old_tf == new_tf -> Noop, bytes unchanged.
    check(retarget_animation_graph_slots(buf.data(), static_cast<uint32_t>(buf.size()), layout,
                                         valid_old, valid_old, true) == RetargetStatus::Noop &&
              buf == untouched,
          "old_tf == new_tf is a no-op");

    // 2. slotsInitialized == 0 -> Noop, bytes unchanged.
    std::vector<uint8_t> zero_mask_buf = untouched;
    uint64_t zero_mask = 0;
    std::memcpy(zero_mask_buf.data() + layout.slots_initialized_offset, &zero_mask, sizeof(zero_mask));
    const std::vector<uint8_t> zero_mask_before = zero_mask_buf;
    check(retarget_animation_graph_slots(zero_mask_buf.data(), static_cast<uint32_t>(zero_mask_buf.size()), layout,
                                         valid_old, valid_new, true) == RetargetStatus::Noop &&
              zero_mask_buf == zero_mask_before,
          "slotsInitialized == 0 is a no-op");

    // 3. Only out-of-range bits (>= 36) set -> Noop, bytes unchanged.
    std::vector<uint8_t> high_mask_buf = untouched;
    uint64_t high_mask = (uint64_t{1} << 36) | (uint64_t{1} << 60);
    std::memcpy(high_mask_buf.data() + layout.slots_initialized_offset, &high_mask, sizeof(high_mask));
    const std::vector<uint8_t> high_mask_before = high_mask_buf;
    check(retarget_animation_graph_slots(high_mask_buf.data(), static_cast<uint32_t>(high_mask_buf.size()), layout,
                                         valid_old, valid_new, true) == RetargetStatus::Noop &&
              high_mask_buf == high_mask_before,
          "out-of-range-only slot mask is a no-op");

    // 4. Origin mismatch -> OriginMismatch, bytes unchanged.
    WorldTransformData wrong_old = valid_old;
    wrong_old.position[0] += 1;
    check(retarget_animation_graph_slots(buf.data(), static_cast<uint32_t>(buf.size()), layout,
                                         wrong_old, valid_new, true) == RetargetStatus::OriginMismatch &&
              buf == untouched,
          "origin mismatch leaves component untouched");

    // 5. Singular / zero / near-zero / NaN / Inf scales and zero / NaN quaternions.
    const float nan_f = std::numeric_limits<float>::quiet_NaN();
    const float inf_f = std::numeric_limits<float>::infinity();

    struct BadCase {
        const char* label;
        WorldTransformData old_tf;
        WorldTransformData new_tf;
    };
    const BadCase bad_cases[] = {
        {"zero old scale x", {{to_fixed(1), to_fixed(2), to_fixed(3)}, {0, 0, 0, 1}, {0, 1, 1}}, valid_new},
        {"zero old scale y", {{to_fixed(1), to_fixed(2), to_fixed(3)}, {0, 0, 0, 1}, {1, 0, 1}}, valid_new},
        {"zero old scale z", {{to_fixed(1), to_fixed(2), to_fixed(3)}, {0, 0, 0, 1}, {1, 1, 0}}, valid_new},
        {"near-singular old scale (det=1e-15)", {{to_fixed(1), to_fixed(2), to_fixed(3)}, {0, 0, 0, 1}, {1e-5f, 1e-5f, 1e-5f}}, valid_new},
        {"NaN old scale", {{to_fixed(1), to_fixed(2), to_fixed(3)}, {0, 0, 0, 1}, {nan_f, 1, 1}}, valid_new},
        {"Inf old scale", {{to_fixed(1), to_fixed(2), to_fixed(3)}, {0, 0, 0, 1}, {1, inf_f, 1}}, valid_new},
        {"NaN new scale", valid_old, {{to_fixed(4), to_fixed(5), to_fixed(6)}, {0, 0, 0, 1}, {1, 1, nan_f}}},
        {"Inf new scale", valid_old, {{to_fixed(4), to_fixed(5), to_fixed(6)}, {0, 0, 0, 1}, {-inf_f, 1, 1}}},
        {"zero old quat", {{to_fixed(1), to_fixed(2), to_fixed(3)}, {0, 0, 0, 0}, {1, 1, 1}}, valid_new},
        {"subnormal old quat", {{to_fixed(1), to_fixed(2), to_fixed(3)}, {1e-20f, 0, 0, 0}, {1, 1, 1}}, valid_new},
        {"NaN old quat", {{to_fixed(1), to_fixed(2), to_fixed(3)}, {0, 0, nan_f, 1}, {1, 1, 1}}, valid_new},
        {"zero new quat", valid_old, {{to_fixed(4), to_fixed(5), to_fixed(6)}, {0, 0, 0, 0}, {1, 1, 1}}},
        {"Inf new quat", valid_old, {{to_fixed(4), to_fixed(5), to_fixed(6)}, {0, inf_f, 0, 1}, {1, 1, 1}}},
        {"singular old scale even on position-only", {{to_fixed(1), to_fixed(2), to_fixed(3)}, {0, 0, 0, 1}, {0, 1, 1}},
         {{to_fixed(4), to_fixed(5), to_fixed(6)}, {0, 0, 0, 1}, {0, 1, 1}}},
    };
    for (const auto& bc : bad_cases) {
        buf = untouched;
        const RetargetStatus rc = retarget_animation_graph_slots(
            buf.data(), static_cast<uint32_t>(buf.size()), layout, bc.old_tf, bc.new_tf, false);
        check(rc == RetargetStatus::Invalid && buf == untouched, bc.label);
    }

    // Reject a bad late column before changing the origin or any earlier slot.
    for (float value : {nan_f, std::numeric_limits<float>::max()}) {
        auto malformed = untouched;
        const auto offset = layout.local_slots_offset + 9 * layout.slot_stride + layout.col_offset[3];
        std::memcpy(malformed.data() + offset, &value, sizeof(value));
        const auto before = malformed;
        auto scaled = valid_new;
        scaled.scale[0] = 2;
        check(retarget_animation_graph_slots(malformed.data(), layout.anim_slot_size, layout,
                                             valid_old, scaled, true) == RetargetStatus::Invalid &&
                  malformed == before,
              "non-finite or overflowing attachment leaves all slots and origin intact");
    }

    // 6. Zero scale on new_tf (valid old_tf) is mathematically well-defined: M_new = 0 -> zeroes active slots.
    WorldTransformData zero_new = valid_new;
    zero_new.scale[0] = zero_new.scale[1] = zero_new.scale[2] = 0.0f;
    buf = untouched;
    check(retarget_animation_graph_slots(buf.data(), static_cast<uint32_t>(buf.size()), layout,
                                         valid_old, zero_new, true) == RetargetStatus::Updated,
          "zero new scale succeeds cleanly");
    std::vector<uint8_t> zero_expected(layout.anim_slot_size);
    fill_slots_like_605(zero_expected.data(), layout, zero_new, mask, bones, 0x42);
    compare_slots_against_reference(buf.data(), zero_expected.data(), layout, mask, 1e-6f, "zero new scale matches #605");
}

aibuilds::Build load_type_dump(const std::filesystem::path& path) {
    std::ifstream in(path);
    nlohmann::json doc;
    in >> doc;
    aibuilds::Build result;
    for (const auto& t : doc.at("types")) {
        aibuilds::Node node{t.at("qualifiedName"), t.at("kind").get<uint8_t>(), t.at("size"), t.value("inner", ""), {}};
        if (t.contains("fields")) {
            for (const auto& f : t.at("fields"))
                node.fields.push_back({f.at("name"), f.at("offset"), f.at("type")});
        }
        result.add(std::move(node));
    }
    return result;
}

void test_reflection_builds(const std::filesystem::path& types_dir) {
    // Null api refuses cleanly.
    SlotComponentLayout l{};
    std::string why;
    check(!read_layout(nullptr, &l, &why) && !l.valid && !why.empty(), "null KilnTypesApi refuses with reason");

    const std::filesystem::path client_dir = types_dir / "client";
    int checked_builds = 0;
    bool saw_598f = false;
    aibuilds::Build saved_598f;

    for (const auto& entry : std::filesystem::directory_iterator(client_dir)) {
        if (entry.path().extension() != ".json") continue;
        aibuilds::Build b = load_type_dump(entry.path());
        const KilnTypesApi* api = aibuilds::serve(b);
        SlotComponentLayout rl{};
        why.clear();
        const bool ok = read_layout(api, &rl, &why);
        check(ok && rl.valid && why.empty(), entry.path().filename().c_str());
        check(rl.render_transform_size == 176 &&
                  rl.rt_pos_offset[0] == 0 && rl.rt_pos_offset[1] == 8 && rl.rt_pos_offset[2] == 16 &&
                  rl.rt_quat_offset == 24 && rl.rt_scale_offset == 40 && rl.rt_copy_size == 52,
              "RenderTransform reflected offsets match 176 B layout");
        check(rl.anim_slot_size == 1760 && rl.slots_initialized_offset == 0 &&
                  rl.origin_offset[0] == 8 && rl.origin_offset[1] == 16 && rl.origin_offset[2] == 24 &&
                  rl.local_slots_offset == 32 && rl.slot_stride == 48 && rl.slot_count == 36 &&
                  rl.col_offset[0] == 0 && rl.col_offset[1] == 12 && rl.col_offset[2] == 24 && rl.col_offset[3] == 36,
              "AnimationGraphSlotComponent reflected offsets match 1760 B layout");
        ++checked_builds;
        if (entry.path().filename().string().starts_with("598f0973")) {
            saw_598f = true;
            saved_598f = std::move(b);
        }
    }
    check(checked_builds >= 5 && saw_598f, "checked all client type dumps including 598f0973...");

    // Negative reflection mutation tests on 598f0973...
    if (saw_598f) {
        auto mutate_and_expect_fail = [&](const char* label, auto mutator) {
            aibuilds::Build copy = saved_598f;
            mutator(copy);
            SlotComponentLayout bad{};
            std::string reason;
            check(!read_layout(aibuilds::serve(copy), &bad, &reason) && !bad.valid && !reason.empty(), label);
        };
        mutate_and_expect_fail("missing RenderTransform.transform", [](aibuilds::Build& b) {
            b.find("keen::ecs::RenderTransform")->fields[0].name = "moved";
        });
        mutate_and_expect_fail("missing WorldTransform.orientation", [](aibuilds::Build& b) {
            for (auto& f : b.find("keen::WorldTransform")->fields)
                if (f.name == "orientation") f.name = "moved";
        });
        mutate_and_expect_fail("missing AnimationGraphSlotComponentBase.slotsInitialized", [](aibuilds::Build& b) {
            for (auto& f : b.find("keen::ecs::AnimationGraphSlotComponentBase")->fields)
                if (f.name == "slotsInitialized") f.name = "moved";
        });
        mutate_and_expect_fail("wrong slotsInitialized width", [](aibuilds::Build& b) {
            b.find("keen::Bitmask64<keen::AttachmentSlot>")->size = 4;
        });
        mutate_and_expect_fail("missing AnimationGraphSlotComponentBase.localSlots", [](aibuilds::Build& b) {
            for (auto& f : b.find("keen::ecs::AnimationGraphSlotComponentBase")->fields)
                if (f.name == "localSlots") f.name = "moved";
        });
        mutate_and_expect_fail("broken float3x4 column layout", [](aibuilds::Build& b) {
            b.find("keen::float3x4")->fields[3].name = "broken";
        });
    }

    // Synthetic shifted-offset layout works cleanly without hardcoded offsets.
    {
        aibuilds::Build shifted = saved_598f;
        shifted.find("keen::ecs::RenderTransform")->size = 192;
        shifted.find("keen::ecs::RenderTransform")->fields[0].offset = 16;
        auto* agb = shifted.find("keen::ecs::AnimationGraphSlotComponentBase");
        shifted.find("keen::ecs::AnimationGraphSlotComponent")->size = 1800;
        agb->size = 1800;
        for (auto& f : agb->fields) f.offset += 16;

        SlotComponentLayout sl{};
        std::string reason;
        check(read_layout(aibuilds::serve(shifted), &sl, &reason) && sl.valid, "shifted layout resolves");
        check(sl.rt_pos_offset[0] == 16 && sl.rt_quat_offset == 40 && sl.rt_scale_offset == 56 &&
                  sl.slots_initialized_offset == 16 && sl.origin_offset[0] == 24 && sl.local_slots_offset == 48,
              "shifted field offsets reflect cleanly");

        const auto bones = make_test_bones();
        WorldTransformData old_tf{{to_fixed(10), to_fixed(20), to_fixed(30)}, {0, 0, 0, 1}, {1, 1, 1}};
        WorldTransformData new_tf{{to_fixed(12), to_fixed(25), to_fixed(28)}, {0, 0, 0, 1}, {1.2f, 0.8f, 1.0f}};
        quat_from_axis_angle(0, 1, 0, 1.0, new_tf.orientation);
        std::vector<uint8_t> actual(sl.anim_slot_size), expected(sl.anim_slot_size);
        const uint64_t mask = (uint64_t{1} << 8) | (uint64_t{1} << 9);
        fill_slots_like_605(actual.data(), sl, old_tf, mask, bones, 0x22);
        fill_slots_like_605(expected.data(), sl, new_tf, mask, bones, 0x22);
        check(retarget_animation_graph_slots(actual.data(), static_cast<uint32_t>(actual.size()), sl,
                                             old_tf, new_tf, true) == RetargetStatus::Updated,
              "shifted layout retargets");
        compare_slots_against_reference(actual.data(), expected.data(), sl, mask, 1e-5f, "shifted layout match");
    }
}

void test_runtime_wrap_lifecycle(const std::filesystem::path& types_dir) {
    aibuilds::Build b598f =
        load_type_dump(types_dir / "client" / "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6.json");
    const KilnTypesApi* types_api = aibuilds::serve(b598f);

    static KilnApi api{};
    api.size = sizeof(api);
    api.abi_version = KILN_ABI_VERSION;
    api.side = &kw::fake_side;
    api.feature = &kw::fake_feature;
    api.world = &kw::fake_world;
    api.register_service = &kw::fake_register_service;
    kw::g_api = &api;
    kw::F.programs = true;
    kw::L.world_storage = 0x100;

    namespace gf = kiln::gate::functions;
    std::unique_ptr<kiln::gate::GameFunctionsCore> gf_core;
    gf::ScopedFake get_comp_fake;
    auto init_game_functions = [&](bool resolve_get_component) {
        get_comp_fake.reset();
        gf::bind(nullptr);
        gf_core.reset();
        kiln::gate::GameFunctionsEnv env{};
        env.side = KILN_SIDE_CLIENT;
        env.resolve_symbol = resolve_get_component
                                 ? [](void*, std::string_view, uintptr_t* out) -> bool {
                                       *out = 0x2000;
                                       return true;
                                   }
                                 : [](void*, std::string_view sym, uintptr_t* out) -> bool {
                                       if (sym == "GetComponent") return false;
                                       *out = 0x2000;
                                       return true;
                                   };
        env.install_entry_hook = [](void*, uint32_t, uintptr_t, uint32_t, uint32_t, bool, KilnTypedFn, void*,
                                    KilnHandle* out) -> KilnResult {
            *out = 1;
            return KILN_OK;
        };
        gf_core = std::make_unique<kiln::gate::GameFunctionsCore>(env);
        gf::bind(gf_core->table());
        if (resolve_get_component) {
            get_comp_fake = gf::world::getComponent::set_fake(
                gf_core->table(),
                [](void* result_out, void* world, uint32_t hash, uint32_t entity) -> gf::CallResult<void*> {
                    auto* out = static_cast<kw::Slice*>(result_out);
                    *out = kw::Slice{};
                    const auto world_addr = reinterpret_cast<uintptr_t>(world);
                    if (!world_addr || world_addr != kw::g_env.client_world_addr)
                        return {KILN_GF_ERR_FAULTED, nullptr};
                    if (kw::g_env.fault_component_hash && hash == kw::g_env.fault_component_hash)
                        return {KILN_GF_ERR_FAULTED, nullptr};
                    const auto it = kw::g_env.entities.find(entity);
                    if (it == kw::g_env.entities.end()) return {KILN_OK, result_out};
                    const auto& e = it->second;
                    if (hash == kw::component_hash("AnimationGraphSlotComponent")) {
                        if (e.has_anim_slots) {
                            out->ptr = e.anim_slots.data();
                            out->size = e.anim_slots.size();
                        }
                    } else if (hash == kw::component_hash("RenderTransform")) {
                        out->ptr = e.render_tf.data();
                        out->size = e.render_tf.size();
                    } else if (hash == kw::component_hash("AnimationGraphComponent2")) {
                        if (e.has_anim_graph2) {
                            out->ptr = &kw::g_env.dummy_tag;
                            out->size = 1;
                        }
                    } else if (hash == kw::component_hash("ClientEntityAnimation")) {
                        if (e.has_client_entity_anim) {
                            out->ptr = &kw::g_env.dummy_tag;
                            out->size = 1;
                        }
                    } else if (hash == kw::component_hash("DespawnLink")) {
                        if (e.has_despawn_link) {
                            out->ptr = &kw::g_env.dummy_tag;
                            out->size = 1;
                        }
                    }
                    return {KILN_OK, result_out};
                });
        }
    };
    init_game_functions(true);

    // 1. Server-only side skips gracefully without registering any wrap.
    kw::g_env.reset();
    kw::g_env.side = KILN_SIDE_SERVER;
    kw::g_env.types = types_api;
    kw::client_attachment_slots::ready();
    kw::client_attachment_slots::pre(nullptr);
    check(kw::g_env.active_wrap == 0, "server-only skips cleanly");

    // 2. Client side initializes from 598f0973... reflection and registers KILN_WRAP_REPLACE wrap on Pre.
    kw::g_env.reset();
    kw::g_env.side = KILN_SIDE_CLIENT;
    kw::g_env.types = types_api;
    alignas(16) uint8_t fake_world_mem[0x200]{};
    kw::g_env.client_world_addr = reinterpret_cast<uintptr_t>(fake_world_mem);
    kw::g_env.client_session = 1;
    kw::g_env.has_client_dir = true;
    kw::client_attachment_slots::ready();
    const bool newly_wrapped = kw::client_attachment_slots::pre(nullptr);
    check(newly_wrapped && kw::g_env.active_wrap != 0 && kw::g_env.wrap_fn != nullptr &&
              kw::g_env.wrap_stage == KILN_WRAP_REPLACE && kw::g_env.wrap_world_kind == KILN_WORLD_CLIENT,
          "client Pre registers KILN_WRAP_REPLACE on client_entity_attachment and signals immediate activation");
    check(!kw::client_attachment_slots::pre(nullptr),
          "subsequent client Pre in the same session does not re-queue activation");

    const SlotComponentLayout layout = standard_layout();
    const auto bones = make_test_bones();
    const uint64_t rider_mask = (uint64_t{1} << 8) | (uint64_t{1} << 9) | (uint64_t{1} << 16);

    uintptr_t job_storage = kw::storage_of(kw::g_env.client_world_addr);
    kw::ProgramCtx prog_ctx{reinterpret_cast<uint8_t*>(&job_storage), 0, 0};

    auto run_slice = [&](uint32_t world_kind, uint32_t count) {
        if (!kw::g_env.wrap_fn) return;
        KilnGameSlice slice{};
        slice.size = sizeof(slice);
        slice.world_kind = world_kind;
        slice.program_ctx = reinterpret_cast<KilnProgramCtx*>(&prog_ctx);
        slice.count = count;
        kw::g_env.wrap_fn(&slice, kw::g_env.wrap_user);
    };

    // 3. Empty slice: calls original directly, never calls game_slice_iterate.
    kw::g_env.iter_calls = 0;
    kw::g_env.orig_calls = 0;
    run_slice(KILN_WORLD_CLIENT, 0);
    check(kw::g_env.orig_calls == 1 && kw::g_env.iter_calls == 0, "empty slice bypasses iteration");

    // 4. Slice with mixed entities:
    //    - entity 1: mounted player (AnimationGraphSlotComponent + AnimationGraphComponent2) -> retargeted!
    //    - entity 2: has ClientEntityAnimation -> excluded (no race with #607)!
    //    - entity 3: has DespawnLink -> excluded!
    //    - entity 4: slotsInitialized == 0 -> excluded!
    //    - entity 5: origin != old_tf.position -> excluded!
    //    - entities 10..29 (20 entities): overflow beyond kInlineCap=16 -> all 20 retargeted!
    WorldTransformData old_tf{{to_fixed(10), to_fixed(20), to_fixed(30)}, {0, 0, 0, 1}, {1, 1, 1}};
    quat_from_axis_angle(0.1, 1.0, 0.0, 0.3, old_tf.orientation);
    WorldTransformData new_tf{{to_fixed(15), to_fixed(22), to_fixed(34)}, {0, 0, 0, 1}, {1.1f, 0.95f, 1.05f}};
    quat_from_axis_angle(-0.2, 0.8, 0.4, 1.4, new_tf.orientation);

    std::vector<uint8_t> expected_slots(layout.anim_slot_size);
    fill_slots_like_605(expected_slots.data(), layout, new_tf, rider_mask, bones, 0x61);

    auto make_entity = [&](KilnEntity id, bool anim_slots, bool ag2, bool cea, bool despawn,
                           uint64_t mask, bool match_origin) {
        kw::FakeEntityData e;
        e.render_tf.assign(layout.render_transform_size, 0);
        e.next_render_tf.assign(layout.render_transform_size, 0);
        encode_render_transform(e.render_tf.data(), layout, old_tf);
        encode_render_transform(e.next_render_tf.data(), layout, new_tf);
        e.has_anim_slots = anim_slots;
        e.has_anim_graph2 = ag2;
        e.has_client_entity_anim = cea;
        e.has_despawn_link = despawn;
        if (anim_slots) {
            e.anim_slots.resize(layout.anim_slot_size);
            WorldTransformData slot_tf = old_tf;
            if (!match_origin) slot_tf.position[0] += to_fixed(1.0);
            fill_slots_like_605(e.anim_slots.data(), layout, slot_tf, mask, bones, 0x61);
        }
        kw::g_env.entities[id] = std::move(e);
        kw::g_env.slice_entities.push_back(id);
    };

    kw::g_env.entities.clear();
    kw::g_env.slice_entities.clear();
    make_entity(1, true, true, false, false, rider_mask, true);
    make_entity(2, true, true, true, false, rider_mask, true);
    make_entity(3, true, true, false, true, rider_mask, true);
    make_entity(4, true, true, false, false, 0, true);
    make_entity(5, true, true, false, false, rider_mask, false);
    for (KilnEntity id = 10; id < 30; ++id)
        make_entity(id, true, true, false, false, rider_mask, true);

    const std::vector<uint8_t> e2_before = kw::g_env.entities[2].anim_slots;
    const std::vector<uint8_t> e3_before = kw::g_env.entities[3].anim_slots;
    const std::vector<uint8_t> e4_before = kw::g_env.entities[4].anim_slots;
    const std::vector<uint8_t> e5_before = kw::g_env.entities[5].anim_slots;

    kw::g_env.orig_calls = 0;
    kw::g_env.iter_calls = 0;
    run_slice(KILN_WORLD_CLIENT, static_cast<uint32_t>(kw::g_env.slice_entities.size()));
    check(kw::g_env.orig_calls == 1 && kw::g_env.iter_calls == 1, "wrap iterated once and ran original once");
    compare_slots_against_reference(kw::g_env.entities[1].anim_slots.data(), expected_slots.data(),
                                    layout, rider_mask, 1e-5f, "mounted rider entity 1 retargeted");
    check(kw::g_env.entities[2].anim_slots == e2_before, "ClientEntityAnimation entity excluded");
    check(kw::g_env.entities[3].anim_slots == e3_before, "DespawnLink entity excluded");
    check(kw::g_env.entities[4].anim_slots == e4_before, "zero slotsInitialized entity excluded");
    check(kw::g_env.entities[5].anim_slots == e5_before, "origin-mismatch entity excluded");
    for (KilnEntity id = 10; id < 30; ++id)
        compare_slots_against_reference(kw::g_env.entities[id].anim_slots.data(), expected_slots.data(),
                                        layout, rider_mask, 1e-5f, "overflow entity retargeted");

    // 5. Wrong storage pointer in job: skips retargeting safely while still running original.
    kw::g_env.entities.clear();
    kw::g_env.slice_entities.clear();
    make_entity(1, true, true, false, false, rider_mask, true);
    const std::vector<uint8_t> wrong_storage_before = kw::g_env.entities[1].anim_slots;
    uintptr_t bad_storage = job_storage + 0x10;
    prog_ctx.job = reinterpret_cast<uint8_t*>(&bad_storage);
    kw::g_env.orig_calls = 0;
    kw::g_env.iter_calls = 0;
    run_slice(KILN_WORLD_CLIENT, 1);
    check(kw::g_env.orig_calls == 1 && kw::g_env.iter_calls == 0 &&
              kw::g_env.entities[1].anim_slots == wrong_storage_before,
          "wrong storage pointer safely skips retargeting");
    prog_ctx.job = reinterpret_cast<uint8_t*>(&job_storage);

    // 6. Client world STOPPING resets session-scoped write slot, next world Pre re-arms existing wrap.
    KilnWorldEvent stop_ev{};
    stop_ev.size = sizeof(stop_ev);
    stop_ev.kind = KILN_WORLD_CLIENT;
    stop_ev.event = KILN_WORLD_STOPPING;
    kw::client_attachment_slots::world_event(&stop_ev);
    kw::g_env.iter_calls = 0;
    run_slice(KILN_WORLD_CLIENT, 1);
    check(kw::g_env.iter_calls == 0, "after STOPPING, slice does not iterate until next world Pre");

    kw::g_env.client_session = 2;
    kw::client_attachment_slots::pre(nullptr);
    kw::g_env.entities.clear();
    kw::g_env.slice_entities.clear();
    make_entity(1, true, true, false, false, rider_mask, true);
    kw::g_env.iter_calls = 0;
    run_slice(KILN_WORLD_CLIENT, 1);
    check(kw::g_env.iter_calls == 1, "world #2 Pre re-arms slot index for existing wrap");
    compare_slots_against_reference(kw::g_env.entities[1].anim_slots.data(), expected_slots.data(),
                                    layout, rider_mask, 1e-5f, "world #2 retarget works");

    // 6b. A mod's read of where a body's slots are drawn (drawn_slots.h): nothing is copied until somebody asks, and the next
    //     client step answers.
    const auto* drawn = static_cast<const kw::drawn_slots::Table*>(kw::g_env.drawn_table);
    check(drawn && drawn->header.size == sizeof(kw::drawn_slots::Table), "drawn slots are published");
    if (drawn) {
        kw::g_env.entities.clear();
        kw::g_env.slice_entities.clear();
        make_entity(7, true, false, false, false, rider_mask, true);
        const float none[3] = {0, 0, 0};
        kw::drawn_slots::Answer a{};
        auto ask = [&](KilnEntity body, uint32_t slot) {
            a = {};
            a.size = sizeof a;
            return drawn->read(body, slot, none, &a) == KILN_OK ? a.state : -1;
        };
        check(ask(7, 8) == kw::drawn_slots::kWaiting && ask(8, 8) == kw::drawn_slots::kWaiting, "a first ask waits");
        kw::client_attachment_slots::pre(nullptr);
        check(ask(7, 8) == kw::drawn_slots::kDrawn && near_d(a.at[0], 10, 8) && near_d(a.at[1], 20, 8) && near_d(a.at[2], 30, 8),
              "after a client step the slot is where the body is");
        check(ask(7, 0) == kw::drawn_slots::kNoSlot, "a slot the body has not set");
        check(ask(8, 8) == kw::drawn_slots::kNotHere, "a body this game has not");
    }

    // 7. Concurrent chunked worker slices across 4 threads (disjoint entities per slice).
    kw::g_env.entities.clear();
    kw::g_env.slice_entities.clear();
    for (KilnEntity id = 100; id < 132; ++id)
        make_entity(id, true, true, false, false, rider_mask, true);
    kw::g_env.orig_calls.store(0);
    kw::g_env.iter_calls.store(0);
    std::vector<std::thread> workers;
    std::array<std::vector<KilnEntity>, 4> chunks;
    for (int t = 0; t < 4; ++t) {
        for (int k = 0; k < 8; ++k) chunks[t].push_back(static_cast<KilnEntity>(100 + t * 8 + k));
        workers.emplace_back([&, t]() {
            kw::ProgramCtx local_ctx{reinterpret_cast<uint8_t*>(&job_storage), 0, 0};
            kw::FakeSliceRange range{chunks[t].data(), chunks[t].size()};
            KilnGameSlice slice{};
            slice.size = sizeof(slice);
            slice.world_kind = KILN_WORLD_CLIENT;
            slice.program_ctx = reinterpret_cast<KilnProgramCtx*>(&local_ctx);
            slice.count = static_cast<uint32_t>(chunks[t].size());
            slice.internal = &range;
            kw::g_env.wrap_fn(&slice, kw::g_env.wrap_user);
        });
    }
    for (auto& w : workers) w.join();
    check(kw::g_env.orig_calls.load() == 4 && kw::g_env.iter_calls.load() == 4,
          "4 concurrent worker slices all ran cleanly");
    for (KilnEntity id = 100; id < 132; ++id)
        compare_slots_against_reference(kw::g_env.entities[id].anim_slots.data(), expected_slots.data(),
                                        layout, rider_mask, 1e-5f, "concurrent slice entity retargeted");

    // 8. Verify FNV-1a component hashes match enshrouded.exe 598f0973... type table.
    check(kw::component_hash("RenderTransform") == 0x3B8476DDu &&
              kw::component_hash("AnimationGraphSlotComponent") == 0xD90DBEC4u &&
              kw::component_hash("AnimationGraphComponent2") == 0xB4C3563Eu &&
              kw::component_hash("ClientEntityAnimation") == 0xFDABBF2Bu &&
              kw::component_hash("DespawnLink") == 0x7A10128Fu,
          "component hashes match enshrouded.exe type table");

    // 9. Refused wrap disables cleanly on Pre.
    kw::g_env.wrap_info_state = KILN_WRAP_REFUSED;
    kw::g_env.wrap_info_detail = "another wrap replaces client_entity_attachment";
    kw::client_attachment_slots::pre(nullptr);
    kw::client_attachment_slots::shutdown();
    check(true, "refusal and shutdown clean");

    // 10. Active wrap disabled by budget/fault MUST call game_program_unwrap to release the REPLACE slot.
    {
        kw::g_env.reset();
        kw::g_env.side = KILN_SIDE_CLIENT;
        kw::g_env.types = types_api;
        kw::g_env.client_world_addr = reinterpret_cast<uintptr_t>(fake_world_mem);
        kw::g_env.client_session = 10;
        kw::g_env.has_client_dir = true;
        kw::client_attachment_slots::ready();
        kw::client_attachment_slots::pre(nullptr);
        check(kw::g_env.active_wrap != 0, "disabled-wrap test installed wrap");
        const int unwraps_before = kw::g_env.unwrap_calls;
        kw::g_env.wrap_info_state = KILN_WRAP_ACTIVE;
        kw::g_env.wrap_info_disabled = KILN_WRAP_BUDGET;
        kw::g_env.wrap_info_detail = "over its budget";
        kw::client_attachment_slots::pre(nullptr);
        check(kw::g_env.unwrap_calls == unwraps_before + 1 && kw::g_env.active_wrap == 0,
              "disabled active wrap calls game_program_unwrap to retire REPLACE stage");
        kw::client_attachment_slots::shutdown();
    }

    // 11. SEH fault during ClientEntityAnimation or DespawnLink exclusion probe MUST fail closed and disable wrap.
    for (const char* fault_comp : {"ClientEntityAnimation", "DespawnLink"}) {
        kw::g_env.reset();
        kw::g_env.side = KILN_SIDE_CLIENT;
        kw::g_env.types = types_api;
        kw::g_env.client_world_addr = reinterpret_cast<uintptr_t>(fake_world_mem);
        kw::g_env.client_session = 11;
        kw::g_env.has_client_dir = true;
        kw::client_attachment_slots::ready();
        kw::client_attachment_slots::pre(nullptr);
        check(kw::g_env.active_wrap != 0, "SEH probe fault test installed wrap");

        make_entity(1, true, true, false, false, rider_mask, true);
        const std::vector<uint8_t> before_fault = kw::g_env.entities[1].anim_slots;
        kw::g_env.fault_component_hash = kw::component_hash(fault_comp);
        kw::g_env.orig_calls = 0;
        run_slice(KILN_WORLD_CLIENT, 1);
        check(kw::g_env.orig_calls == 1 && kw::g_env.entities[1].anim_slots == before_fault,
              "SEH fault on exclusion probe fails closed without mutating slots");

        const int unwraps_before = kw::g_env.unwrap_calls;
        kw::client_attachment_slots::pre(nullptr);
        check(kw::g_env.unwrap_calls == unwraps_before + 1 && kw::g_env.active_wrap == 0,
              "SEH fault on exclusion probe unwraps and disables on next Pre");
        kw::client_attachment_slots::shutdown();
    }

    // 12. Immediate KILN_WRAP_REFUSED from game_program_wrap disables on the same Pre.
    {
        kw::g_env.reset();
        kw::g_env.side = KILN_SIDE_CLIENT;
        kw::g_env.types = types_api;
        kw::g_env.client_world_addr = reinterpret_cast<uintptr_t>(fake_world_mem);
        kw::g_env.client_session = 12;
        kw::g_env.has_client_dir = true;
        kw::g_env.wrap_info_state = KILN_WRAP_REFUSED;
        kw::g_env.wrap_info_detail = "owner 7 replaces client_entity_attachment already";
        kw::client_attachment_slots::ready();
        kw::client_attachment_slots::pre(nullptr);
        make_entity(1, true, true, false, false, rider_mask, true);
        kw::g_env.iter_calls = 0;
        run_slice(KILN_WORLD_CLIENT, 1);
        check(kw::g_env.iter_calls == 0, "immediate wrap refusal disarms slice callback on same Pre");
        kw::client_attachment_slots::shutdown();
    }

    // 13. KILN_WORLD_STARTED without prior STOPPING resets write slot until next Pre re-verifies it.
    {
        kw::g_env.reset();
        kw::g_env.side = KILN_SIDE_CLIENT;
        kw::g_env.types = types_api;
        kw::g_env.client_world_addr = reinterpret_cast<uintptr_t>(fake_world_mem);
        kw::g_env.client_session = 13;
        kw::g_env.has_client_dir = true;
        kw::client_attachment_slots::ready();
        kw::client_attachment_slots::pre(nullptr);
        KilnWorldEvent start_ev{};
        start_ev.size = sizeof(start_ev);
        start_ev.kind = KILN_WORLD_CLIENT;
        start_ev.event = KILN_WORLD_STARTED;
        kw::client_attachment_slots::world_event(&start_ev);
        make_entity(1, true, true, false, false, rider_mask, true);
        kw::g_env.iter_calls = 0;
        run_slice(KILN_WORLD_CLIENT, 1);
        check(kw::g_env.iter_calls == 0, "KILN_WORLD_STARTED resets write slot before next Pre");
        kw::g_env.client_session = 14;
        kw::client_attachment_slots::pre(nullptr);
        kw::g_env.iter_calls = 0;
        run_slice(KILN_WORLD_CLIENT, 1);
        check(kw::g_env.iter_calls == 1, "Pre after STARTED re-arms write slot");
        // shutdown() unwraps active wrap and suppresses further Pre registrations.
        const int unwraps_before = kw::g_env.unwrap_calls;
        kw::client_attachment_slots::shutdown();
        check(kw::g_env.unwrap_calls == unwraps_before + 1 && kw::g_env.active_wrap == 0,
              "shutdown() unwraps active wrap cleanly");
        kw::client_attachment_slots::pre(nullptr);
        check(kw::g_env.active_wrap == 0, "Pre after shutdown() does not re-wrap");
    }

    // 13b. A rider on their way: the program reads the place of this frame, and the component keeps the server's.
    {
        namespace rv = kw::rider_view;
        static double now = 50;
        rv::clock = [] { return now; };
        kw::g_env.reset();
        kw::g_env.side = KILN_SIDE_CLIENT;
        kw::g_env.types = types_api;
        kw::g_env.client_world_addr = reinterpret_cast<uintptr_t>(fake_world_mem);
        kw::g_env.client_session = 15;
        kw::g_env.has_client_dir = true;
        kw::client_attachment_slots::ready();
        const auto* view = static_cast<const rv::Table*>(kw::g_env.rider_table);
        check(view && view->header.version == 1 && view->header.size == sizeof(rv::Table), "the riders' table is published");
        if (!view) return;
        const rv::Pose there{{1, 0, 0}, {0, 0, 0, 1}};
        check(view->glide(1, 77, &there, 1.0f) == KILN_ERR_UNAVAILABLE, "no wrap in a client world yet: refused");
        kw::client_attachment_slots::pre(nullptr);

        const auto ride = [&](KilnEntity id, uint32_t mount, float x) {
            make_entity(id, true, true, false, false, rider_mask, true);
            auto& e = kw::g_env.entities[id];
            const rv::Attachment sent{mount, {x, 0, 0}, {0, 0, 0}, {0, 0, 0, 1}};
            e.attachment.resize(sizeof sent);
            std::memcpy(e.attachment.data(), &sent, sizeof sent);
            e.follows = true;
        };
        const auto drawn_x = [&](KilnEntity id) {
            float x = -1;
            std::memcpy(&x, kw::g_env.entities[id].seen_attachment.data() + 4, sizeof x);
            return x;
        };
        const auto frame = [&](double seconds) {
            now += seconds;
            for (auto& [id, e] : kw::g_env.entities) {
                encode_render_transform(e.render_tf.data(), layout, old_tf);
                fill_slots_like_605(e.anim_slots.data(), layout, old_tf, rider_mask, bones, 0x61);
            }
            run_slice(KILN_WORLD_CLIENT, static_cast<uint32_t>(kw::g_env.slice_entities.size()));
        };
        kw::g_env.entities.clear();
        kw::g_env.slice_entities.clear();
        ride(1, 77, 0.0f);
        ride(2, 78, 0.25f);
        frame(0.01);
        check(kw::g_env.read_slots == 0 && drawn_x(1) == 0 && drawn_x(2) == 0.25f, "nobody on their way: the component isn't even looked at");

        check(view->glide(1, 77, &there, 1.0f) == KILN_OK, "a way is taken");
        check(view->glide(1, 77, nullptr, 1.0f) == KILN_ERR_INVALID_ARGUMENT, "but not one to nowhere");
        frame(0.0);
        const std::vector<uint8_t> sent = kw::g_env.entities[1].attachment;
        frame(0.5);
        check(near_f(drawn_x(1), 0.5f, 1e-4f) && drawn_x(2) == 0.25f, "half the time, half the way, and only this rider");
        check(kw::g_env.entities[1].attachment == sent, "the server's offset is back in the component");
        WorldTransformData held = new_tf;
        held.position[0] += to_fixed(0.5);
        std::vector<uint8_t> expected(layout.anim_slot_size);
        fill_slots_like_605(expected.data(), layout, held, rider_mask, bones, 0x61);
        compare_slots_against_reference(kw::g_env.entities[1].anim_slots.data(), expected.data(), layout, rider_mask, 2e-4f,
                                        "what the rider holds comes along");
        frame(0.55);
        check(drawn_x(1) == 1.0f && kw::g_env.entities[1].attachment == sent, "at the end held there until the server's place comes");
        std::memcpy(kw::g_env.entities[1].attachment.data() + 4, &there.at[0], sizeof(float));
        frame(0.01);
        const int looked = kw::g_env.read_slots;
        frame(0.01);
        check(drawn_x(1) == 1.0f && kw::g_env.read_slots == looked, "then the game's again");

        // Each screen has its own last picture. At 60 Hz an offer takes nine frames each way.
        // Lose the first snapshot carrying the attachment, then receive the next one two frames later.
        // The reliable Kiln message can arrive before the first replicated attachment.
        {
            make_entity(77, true, true, false, false, rider_mask, true);
            kw::g_env.slice_entities.pop_back();
            const auto& view_of = [&](uint64_t id) {
                rv::Arrival a{};
                check(view->arrival(1, id, &a) == KILN_OK, "arrival can be read");
                return a;
            };
            uint64_t id = 0;
            // How the parent flies, where and how fast the child falls, the longest way that is drawn, and the largest step allowed.
            struct Flight { double speed, turn, climb, above, fall; float limit; double most; };
            constexpr Flight round{15, 1, 0, 3, 10, 8, 0.55};
            // 24 m/s in a rising turn of 22 degrees a second, caught 4.5 m below at a fall of 20 m/s, with AttachmentEase's default.
            constexpr Flight fast{24, 0.384, 6, -4.5, 20, 16, 1.1};
            const auto simulate = [&](const char* who, const Flight& fly, int lag, int child_lag, int body_lag) {
                ++id;
                double worst = 0, raw = 0;
                const auto mount = [&fly](double t) {
                    // A circle. Put the world origin far from the action.
                    const double radius = std::sqrt(fly.speed * fly.speed - fly.climb * fly.climb) / fly.turn, a = fly.turn * t;
                    rv::Pose p{{float(radius * std::sin(a)), float(fly.climb * t), float(radius * (std::cos(a) - 1))}, {}};
                    quat_from_axis_angle(0, 1, 0, a, p.turn);
                    return p;
                };
                const auto falling = [&fly](double t) { return rv::Pose{{0, float(fly.above - fly.fall * t), 0}, {0, 0, 1, 0}}; };
                const auto put = [&](uint32_t entity, const rv::Pose& p) {
                    WorldTransformData tf{};
                    for (int i = 0; i < 3; ++i) tf.position[i] = to_fixed(300000 + double(p.at[i]));
                    std::memcpy(tf.orientation, p.turn, sizeof p.turn);
                    encode_render_transform(kw::g_env.entities[entity].render_tf.data(), layout, tf);
                };
                rv::Pose last{}, plain{};
                const int told = lag + lag, attached = told + 2;
                for (int f = 0; f <= attached + 30; ++f) {
                    now += 1.0 / 60;
                    if (f == told) check(view->ease(1, 77, id, 0.35f, fly.limit, 0) == KILN_OK, "asked once");
                    kw::client_attachment_slots::pre(nullptr);
                    const auto body = mount((f - lag - body_lag) / 60.0);
                    auto picture = falling((f - lag - child_lag) / 60.0);
                    put(77, body);
                    put(1, picture);
                    const auto normal = f < attached ? picture : rv::compose(body, there);
                    if (f >= attached) {
                        run_slice(KILN_WORLD_CLIENT, 2);
                        rv::Attachment drawn{};
                        std::memcpy(&drawn, kw::g_env.entities[1].seen_attachment.data(), sizeof drawn);
                        rv::Pose local{};
                        std::memcpy(local.at, drawn.local, sizeof local.at);
                        std::memcpy(local.turn, drawn.turn, sizeof local.turn);
                        picture = rv::compose(body, local);
                        put(1, picture);
                        if (f == attached) {
                            check(rv::same_place(last, picture), "no position or turn at the catch");
                            check(view_of(id).state == 2, "first picture begins the clock");
                        }
                        if (f == attached + 10)
                            check(near_f(view_of(id).progress, 10.f / 21, 1e-4f), "measured from the first picture");
                        if (f > attached + 21) check(rv::same_place(picture, normal), "back at the exact seat");
                    }
                    if (f) {
                        raw = std::max(raw, rv::apart(plain, normal));
                        worst = std::max(worst, rv::apart(last, picture));
                    }
                    last = picture;
                    plain = normal;
                }
                std::printf("catch %s maximum step (m) without %.6f with %.6f\n", who, raw, worst);
                check(raw > 1 && raw < fly.limit && worst < fly.most && worst < raw / 2, "catch takes out the large step");
                check(view_of(id).state == 3 && !rv::drawing(), "at the seat, no more reads");
            };
            simulate("rider", round, 9, -9, 4);
            simulate("observer", round, 9, 2, 4);
            simulate("host", round, 0, 0, 2);
            simulate("rider at 24 m/s", fast, 9, -9, 9);
            simulate("observer at 24 m/s", fast, 9, 2, 9);
            simulate("host at 24 m/s", fast, 0, 0, 2);
            const auto begin = [&](float limit) {
                check(view->ease(1, 77, ++id, 1, limit, 1) == KILN_OK, "ease out");
                kw::client_attachment_slots::pre(nullptr);
                frame(0);
            };
            frame(0);
            // frame() draws the child at new_tf in the fake original. Put the two near each other for Pre.
            const auto near = [&] {
                for (auto e : {1, 77}) encode_render_transform(kw::g_env.entities[e].render_tf.data(), layout, old_tf);
            };
            near();
            begin(0.1f);
            check(view_of(id).state == 4 && drawn_x(1) == 1, "too far sits at once");
            near();
            begin(8);
            frame(0.5);
            check(near_f(drawn_x(1), 0.75f, 1e-4f), "ease out has gone three quarters after half the time");
            view->ease(1, 77, id - 1, 0, 0, 0);
            check(view_of(id).state == 2, "an old end cannot cancel a new ride");
            view->ease(1, 77, id, 0, 0, 0);
            frame(0);
            check(!rv::drawing() && drawn_x(1) == 1, "interrupt leaves no trace");
            near();
            begin(8);
            kw::client_attachment_slots::pre(nullptr);
            kw::client_attachment_slots::pre(nullptr);
            check(view_of(id).state == 7 && !rv::drawing(), "lost attachment stops before reuse");
            kw::g_env.entities.erase(77);
            begin(8);
            check(view_of(id).state == 5 && drawn_x(1) == 1, "missing parent draws no way");
            check(view->ease(1, 77, ++id, NAN, 2, 0) == KILN_ERR_INVALID_ARGUMENT, "invalid message");
        }

        // 13c. A rider on slot 5 of mount 90, which turns, is one and a half times as big and moves that joint every frame.
        {
            constexpr KilnEntity mount = 90;
            const uint64_t mount_mask = uint64_t{1} << 5;
            WorldTransformData stands{{to_fixed(-7), to_fixed(3), to_fixed(1000)}, {0, 0, 0, 1}, {1.5f, 1.5f, 1.5f}};
            quat_from_axis_angle(0.3, 1.0, -0.2, 2.1, stands.orientation);
            auto joints = make_test_bones();
            ride(3, mount, 0.0f);
            kw::g_env.entities[3].follows = false;
            make_entity(mount, true, true, false, false, mount_mask, true);
            kw::g_env.slice_entities.pop_back();  // the mount itself is attached to nothing
            const auto moves = [&](double metres, double turn) {
                float q[4];
                quat_from_axis_angle(0, 0, 1, turn, q);
                Mat3 r{};
                const float one[3] = {1, 1, 1};
                quat_scale_to_mat3(q, one, &r);
                for (int c = 0; c < 3; ++c)
                    for (int row = 0; row < 3; ++row) joints[5].col[c][row] = static_cast<float>(r.col[c][row]);
                joints[5].col[3][0] = static_cast<float>(metres);
                joints[5].col[3][1] = 1.0f;
                joints[5].col[3][2] = 0.0f;
            };
            const auto draw = [&] {
                frame(0.01);  // writes every entity's slots at old_tf: the mount's come after
                auto& m = kw::g_env.entities[mount];
                encode_render_transform(m.render_tf.data(), layout, stands);
                fill_slots_like_605(m.anim_slots.data(), layout, stands, mount_mask, joints, 0x61);
                now += 0.01;
                run_slice(KILN_WORLD_CLIENT, static_cast<uint32_t>(kw::g_env.slice_entities.size()));
                rv::Attachment seen{};
                std::memcpy(&seen, kw::g_env.entities[3].seen_attachment.data(), sizeof seen);
                return seen;
            };
            const rv::Pose rest{{0, 1.5f, 0}, {0, 0, 0, 1}}, sits{{0, 2, 0.25f}, {0, 0, 0, 1}};
            moves(0, 0);
            check(!rv::drawing(), "nobody on a slot yet");
            check(view->seat(3, mount, 5, &rest, nullptr, 0) == KILN_ERR_INVALID_ARGUMENT &&
                      view->seat(3, mount, 5, &rest, &sits, 0) == KILN_OK && rv::drawing(), "a seat is taken");
            const std::vector<uint8_t> server = kw::g_env.entities[3].attachment;
            auto seen = draw();
            check(near_f(seen.local[0], 0, 1e-3f) && near_f(seen.local[1], 2, 1e-3f) && near_f(seen.local[2], 0.25f, 1e-3f) &&
                      seen.parent == mount, "the mount at rest: where the mod put them");
            check(kw::g_env.entities[3].attachment == server, "and the server's offset is back");
            moves(0.4, 0);
            seen = draw();
            check(near_f(seen.local[0], 0.6f, 1e-3f) && near_f(seen.local[1], 2, 1e-3f), "the joint goes 40 cm on a body of 1.5: 60 cm");
            moves(0, 3.14159265358979323846 / 2);
            seen = draw();
            check(near_f(seen.local[0], -0.5f, 1e-3f) && near_f(seen.local[1], 1.5f, 1e-3f) && near_f(seen.local[2], 0.25f, 1e-3f) &&
                      near_f(seen.turn[2], 0.70711f, 1e-3f) && near_f(seen.turn[3], 0.70711f, 1e-3f),
                  "the joint turns: the rider goes round it and turns with it");

            // A way on top: half of it, still turned with the joint.
            const rv::Pose ahead{{0, 2, 1.25f}, {0, 0, 0, 1}};
            check(view->glide(3, mount, &ahead, 0.04f) == KILN_OK, "a way on the slot");
            seen = draw();
            check(near_f(seen.local[2], 0.75f, 0.02f) && near_f(seen.local[0], -0.5f, 1e-3f), "half the way, and with the joint");
            draw();
            seen = draw();
            check(near_f(seen.local[2], 1.25f, 1e-3f) && near_f(seen.local[0], -0.5f, 1e-3f), "and stays at its end");

            // What isn't this frame's is left alone.
            kw::g_env.entities[mount].has_client_entity_anim = true;
            now += 0.3;
            seen = draw();
            check(seen.local[2] == 0 && seen.local[1] == 0, "another program writes these slots: as the server sends");
            kw::g_env.entities[mount].has_client_entity_anim = false;
            view->seat(3, mount, 5, &rest, &sits, 0);
            check(near_f(draw().local[1], 1.5f, 1e-3f), "and from the slot again");
            view->seat(3, mount, rv::Seats::kOver, &rest, &sits, 0);
            now += 1;
            check(draw().local[1] == 0, "the ride is over");
            kw::g_env.entities.erase(3);
            kw::g_env.entities.erase(mount);
            kw::g_env.slice_entities.pop_back();
            rv::tick();
        }

        // The world stops in the middle of a way: the next one knows nothing of it.
        view->glide(1, 77, &there, 9.0f);
        check(rv::drawing(), "on the way again");
        kw::client_attachment_slots::world_event(&stop_ev);
        check(!rv::drawing() && view->glide(1, 77, &there, 1.0f) == KILN_ERR_UNAVAILABLE, "a stopping world ends every way");
        kw::client_attachment_slots::shutdown();

        // A build whose program doesn't read the component: riders in steps, the weapons as always.
        kw::g_env.reset();
        kw::g_env.side = KILN_SIDE_CLIENT;
        kw::g_env.types = types_api;
        kw::g_env.client_world_addr = reinterpret_cast<uintptr_t>(fake_world_mem);
        kw::g_env.client_session = 16;
        kw::g_env.has_client_dir = true;
        kw::g_env.read_list = {"SomethingElse"};
        kw::client_attachment_slots::ready();
        kw::client_attachment_slots::pre(nullptr);
        check(kw::g_env.active_wrap != 0 && view->glide(1, 77, &there, 1.0f) == KILN_ERR_UNAVAILABLE,
              "without the read name only the riders' view is off");
        kw::client_attachment_slots::shutdown();
        aibuilds::Build other = b598f;
        other.find("keen::ecs::Offset")->fields[2].offset = 20;
        kw::g_env.reset();
        kw::g_env.side = KILN_SIDE_CLIENT;
        kw::g_env.types = aibuilds::serve(other);
        kw::g_env.client_world_addr = reinterpret_cast<uintptr_t>(fake_world_mem);
        kw::g_env.client_session = 17;
        kw::g_env.has_client_dir = true;
        kw::client_attachment_slots::ready();
        kw::client_attachment_slots::pre(nullptr);
        check(kw::g_env.active_wrap != 0 && view->glide(1, 77, &there, 1.0f) == KILN_ERR_UNAVAILABLE,
              "with another EntityAttachment too");
        kw::client_attachment_slots::shutdown();
        kw::g_env.types = types_api;
        aibuilds::serve(b598f);
    }

    // 14. Missing reflection for ClientEntityAnimation or DespawnLink fails soft in ready().
    for (const char* missing : {"keen::ecs::ClientEntityAnimation", "keen::ecs::DespawnLink"}) {
        aibuilds::Build copy = b598f;
        copy.nodes.erase(missing);
        kw::g_env.reset();
        kw::g_env.side = KILN_SIDE_CLIENT;
        kw::g_env.types = aibuilds::serve(copy);
        kw::g_env.client_world_addr = reinterpret_cast<uintptr_t>(fake_world_mem);
        kw::g_env.client_session = 15;
        kw::g_env.has_client_dir = true;
        kw::client_attachment_slots::ready();
        kw::client_attachment_slots::pre(nullptr);
        check(kw::g_env.active_wrap == 0, "missing exclusion component reflection fails soft");
    }
    types_api = aibuilds::serve(b598f);

    // An exclusion type can be present by name while its metadata cannot be read.
    {
        auto broken = *types_api;
        broken.type_info = [](const KilnType* type, KilnTypeInfo* out) -> KilnResult {
            if (aibuilds::node(type)->name == "keen::ecs::DespawnLink") return KILN_ERR_UNAVAILABLE;
            return aibuilds::info(type, out);
        };
        kw::g_env.reset();
        kw::g_env.types = &broken;
        kw::g_env.client_world_addr = reinterpret_cast<uintptr_t>(fake_world_mem);
        kw::g_env.client_session = 15;
        kw::g_env.has_client_dir = true;
        kw::client_attachment_slots::ready();
        check(!kw::client_attachment_slots::pre(nullptr) && kw::g_env.active_wrap == 0,
              "unreadable exclusion type metadata leaves the wrap off");
        kw::client_attachment_slots::shutdown();
    }

    // 15. Missing wrap handle from game_wrap_info disables cleanly on Pre.
    {
        kw::g_env.reset();
        kw::g_env.side = KILN_SIDE_CLIENT;
        kw::g_env.types = types_api;
        kw::g_env.client_world_addr = reinterpret_cast<uintptr_t>(fake_world_mem);
        kw::g_env.client_session = 16;
        kw::g_env.has_client_dir = true;
        kw::client_attachment_slots::ready();
        kw::client_attachment_slots::pre(nullptr);
        check(kw::g_env.active_wrap != 0, "missing-handle test installed wrap");
        const KilnWrapStageFn saved_fn = kw::g_env.wrap_fn;
        kw::g_env.active_wrap = 0;  // causes game_wrap_info to return KILN_ERR_NOT_FOUND
        kw::client_attachment_slots::pre(nullptr);
        kw::g_env.wrap_fn = saved_fn;
        make_entity(1, true, true, false, false, rider_mask, true);
        kw::g_env.iter_calls = 0;
        run_slice(KILN_WORLD_CLIENT, 1);
        check(kw::g_env.iter_calls == 0, "KILN_ERR_NOT_FOUND from game_wrap_info disarms slice callback");
        kw::client_attachment_slots::shutdown();
    }

    // 16. Unresolved world.getComponent in GameFunctionsCore fails soft in ready() without wrapping.
    {
        init_game_functions(false);
        kw::g_env.reset();
        kw::g_env.side = KILN_SIDE_CLIENT;
        kw::g_env.types = types_api;
        kw::g_env.client_world_addr = reinterpret_cast<uintptr_t>(fake_world_mem);
        kw::g_env.client_session = 17;
        kw::g_env.has_client_dir = true;
        kw::client_attachment_slots::ready();
        check(!kw::client_attachment_slots::pre(nullptr) && kw::g_env.active_wrap == 0,
              "unresolved world.getComponent fails soft without installing wrap");
        kw::client_attachment_slots::shutdown();
        init_game_functions(true);
    }

    // 17. KILN_GF_ERR_FAULTED on AnimationGraphSlotComponent lookup fails closed and unwraps on next Pre.
    {
        kw::g_env.reset();
        kw::g_env.side = KILN_SIDE_CLIENT;
        kw::g_env.types = types_api;
        kw::g_env.client_world_addr = reinterpret_cast<uintptr_t>(fake_world_mem);
        kw::g_env.client_session = 18;
        kw::g_env.has_client_dir = true;
        kw::client_attachment_slots::ready();
        check(kw::client_attachment_slots::pre(nullptr), "slot-lookup fault test installed wrap");
        make_entity(1, true, true, false, false, rider_mask, true);
        const std::vector<uint8_t> before_fault = kw::g_env.entities[1].anim_slots;
        kw::g_env.fault_component_hash = kw::component_hash("AnimationGraphSlotComponent");
        kw::g_env.orig_calls = 0;
        run_slice(KILN_WORLD_CLIENT, 1);
        check(kw::g_env.orig_calls == 1 && kw::g_env.entities[1].anim_slots == before_fault,
              "KILN_GF_ERR_FAULTED on AnimationGraphSlotComponent fails closed without mutating slots");
        const int unwraps_before = kw::g_env.unwrap_calls;
        check(!kw::client_attachment_slots::pre(nullptr) && kw::g_env.unwrap_calls == unwraps_before + 1 &&
                  kw::g_env.active_wrap == 0,
              "KILN_GF_ERR_FAULTED on AnimationGraphSlotComponent unwraps on next Pre");
        kw::client_attachment_slots::shutdown();
    }

    // 18. Prediction storage slice is ignored while still running original.
    {
        kw::g_env.reset();
        kw::g_env.side = KILN_SIDE_CLIENT;
        kw::g_env.types = types_api;
        kw::g_env.client_world_addr = reinterpret_cast<uintptr_t>(fake_world_mem);
        kw::g_env.client_session = 19;
        kw::g_env.has_client_dir = true;
        kw::client_attachment_slots::ready();
        check(kw::client_attachment_slots::pre(nullptr), "prediction-exclusion test installed wrap");
        make_entity(1, true, true, false, false, rider_mask, true);
        const std::vector<uint8_t> before_pred = kw::g_env.entities[1].anim_slots;
        kw::g_env.orig_calls = 0;
        kw::g_env.iter_calls = 0;
        run_slice(KILN_WORLD_PREDICTION, 1);
        check(kw::g_env.orig_calls == 1 && kw::g_env.iter_calls == 0 &&
                  kw::g_env.entities[1].anim_slots == before_pred,
              "KILN_WORLD_PREDICTION slice bypasses retargeting and still runs original");
        kw::client_attachment_slots::shutdown();
    }

    // 19. Multi-frame owner + remote observer alignment through turns, non-unit scale, late join, and dismount teardown.
    {
        kw::g_env.reset();
        kw::g_env.side = KILN_SIDE_CLIENT;
        kw::g_env.types = types_api;
        kw::g_env.client_world_addr = reinterpret_cast<uintptr_t>(fake_world_mem);
        kw::g_env.client_session = 20;
        kw::g_env.has_client_dir = true;
        kw::client_attachment_slots::ready();
        check(kw::client_attachment_slots::pre(nullptr), "multi-frame owner/observer test installed wrap on tick 1");

        auto animated = bones;
        auto stage_rider_frame = [&](KilnEntity id, const WorldTransformData& pre_tf,
                                     const WorldTransformData& post_tf) {
            auto& e = kw::g_env.entities[id];
            e.render_tf.assign(layout.render_transform_size, 0);
            e.next_render_tf.assign(layout.render_transform_size, 0);
            encode_render_transform(e.render_tf.data(), layout, pre_tf);
            encode_render_transform(e.next_render_tf.data(), layout, post_tf);
            e.has_anim_slots = true;
            e.has_anim_graph2 = true;
            e.has_client_entity_anim = false;
            e.has_despawn_link = false;
            e.anim_slots.resize(layout.anim_slot_size);
            fill_slots_like_605(e.anim_slots.data(), layout, pre_tf, rider_mask, animated, 0x67);
        };

        std::vector<uint8_t> exp_owner(layout.anim_slot_size);
        std::vector<uint8_t> exp_observer(layout.anim_slot_size);
        std::vector<uint8_t> exp_late(layout.anim_slot_size);

        for (int frame = 0; frame < 30; ++frame) {
            const double t = frame * (1.0 / 60.0);
            kw::g_env.slice_entities.clear();
            animated[8].col[3][1] = bones[8].col[3][1] + static_cast<float>(0.2 * std::sin(12 * t));
            animated[9].col[3][0] = bones[9].col[3][0] + static_cast<float>(0.3 * std::cos(9 * t));

            // Local owner (entity 201): mounted frames 0..24, stationary dismount frame 25, detached frames 26..29.
            WorldTransformData owner_pre{{to_fixed(10.0 + 6.0 * t), to_fixed(40.0 - 0.1 * (frame % 5)), to_fixed(-50.0 + 3.0 * std::sin(t))},
                                         {0, 0, 0, 1}, {1.0f, 1.0f, 1.0f}};
            quat_from_axis_angle(0.0, 1.0, 0.0, 0.8 * t, owner_pre.orientation);
            WorldTransformData owner_post = owner_pre;
            if (frame < 25) {
                owner_post.position[0] = to_fixed(10.0 + 6.0 * t + 0.35 * std::cos(2.0 * t));
                owner_post.position[1] = to_fixed(41.4 + 0.12 * std::sin(9.0 * t));
                owner_post.position[2] = to_fixed(-50.0 + 3.0 * std::sin(t) + 0.25 * std::sin(2.0 * t));
                quat_from_axis_angle(0.06 * std::sin(3.0 * t), 1.0, 0.04, 1.15 * t + 0.2, owner_post.orientation);
                owner_post.scale[0] = frame < 12 ? 1.05f : 1.4f;
                owner_post.scale[1] = 1.0f;
                owner_post.scale[2] = 0.98f;
            }
            if (frame <= 25) {
                stage_rider_frame(201, owner_pre, owner_post);
                kw::g_env.slice_entities.push_back(201);
            }

            // Remote observer target (entity 202): mounted all 30 frames with different heading/scale.
            WorldTransformData obs_pre{{to_fixed(25.0 - 4.0 * t), to_fixed(39.8), to_fixed(-42.0 + 2.0 * std::cos(t))},
                                       {0, 0, 0, 1}, {0.95f, 1.05f, 1.0f}};
            quat_from_axis_angle(0.0, 1.0, 0.0, -0.5 * t, obs_pre.orientation);
            WorldTransformData obs_post{{to_fixed(25.5 - 4.0 * t), to_fixed(41.1 + 0.1 * std::cos(7.0 * t)), to_fixed(-41.6 + 2.0 * std::cos(t))},
                                        {0, 0, 0, 1}, {1.12f, 0.92f, 1.08f}};
            quat_from_axis_angle(-0.05, 1.0, 0.07, -1.3 * t + 0.5, obs_post.orientation);
            stage_rider_frame(202, obs_pre, obs_post);
            kw::g_env.slice_entities.push_back(202);

            // Late-joining remote rider (entity 203): enters the client slice mid-ride on frame 15.
            WorldTransformData late_pre{{to_fixed(-12.0 + 3.0 * t), to_fixed(40.0), to_fixed(18.0)},
                                        {0, 0, 0, 1}, {1.0f, 1.0f, 1.0f}};
            WorldTransformData late_post{{to_fixed(-11.4 + 3.0 * t), to_fixed(41.5), to_fixed(18.6)},
                                         {0, 0, 0, 1}, {1.0f, 1.1f, 0.95f}};
            quat_from_axis_angle(0.1, 1.0, -0.08, 0.6 * t + 1.0, late_post.orientation);
            if (frame >= 15) {
                stage_rider_frame(203, late_pre, late_post);
                kw::g_env.slice_entities.push_back(203);
            }

            const std::vector<uint8_t> detached_owner_before =
                frame >= 26 ? kw::g_env.entities[201].anim_slots : std::vector<uint8_t>{};

            run_slice(KILN_WORLD_CLIENT, static_cast<uint32_t>(kw::g_env.slice_entities.size()));

            if (frame <= 25) {
                fill_slots_like_605(exp_owner.data(), layout, owner_post, rider_mask, animated, 0x67);
                compare_slots_against_reference(kw::g_env.entities[201].anim_slots.data(), exp_owner.data(),
                                                layout, rider_mask, 2e-5f, "owner current-frame alignment");
            } else {
                check(kw::g_env.entities[201].anim_slots == detached_owner_before,
                      "dismounted owner leaves slice untouched");
            }
            fill_slots_like_605(exp_observer.data(), layout, obs_post, rider_mask, animated, 0x67);
            compare_slots_against_reference(kw::g_env.entities[202].anim_slots.data(), exp_observer.data(),
                                            layout, rider_mask, 2e-5f, "observer current-frame alignment");
            if (frame >= 15) {
                fill_slots_like_605(exp_late.data(), layout, late_post, rider_mask, animated, 0x67);
                compare_slots_against_reference(kw::g_env.entities[203].anim_slots.data(), exp_late.data(),
                                                layout, rider_mask, 2e-5f, "late-joining rider immediate alignment");
            }
        }
        kw::client_attachment_slots::shutdown();
    }

    get_comp_fake.reset();
    gf::bind(nullptr);
    gf_core.reset();
}

}  // namespace

int main(int argc, char** argv) {
    if (argc != 2) {
        std::fprintf(stderr, "usage: %s <path-to-sigdb/types>\n", argv[0]);
        return 2;
    }
    test_quat_and_mat3_basics();
    test_retarget_equivalence_and_bitmasks();
    test_noop_and_malformed_inputs();
    test_reflection_builds(argv[1]);
    test_runtime_wrap_lifecycle(argv[1]);

    std::printf("client_attachment_slots_test: %d checks, %d failures\n", g_checks, g_failures);
    return g_failures ? 1 : 0;
}

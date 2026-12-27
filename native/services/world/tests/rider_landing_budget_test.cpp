// SPDX-License-Identifier: MIT
// End-to-end host test of Kiln's own rider-recovery safety queries (rider_landing.cpp) over the real
// kiln.queries service (queries.cpp + placement_voxels.cpp), the real typed entity-origin scanner
// (placement_origins.cpp), and the real Gate core (gate_core.cpp) with strict frame-read budgets.
//
// Proves owner decision A2:
//  1. Kiln's own rider-recovery safety queries (ground, check, revalidate, slab_support, verify) succeed under
//     the strict Gate frame budget (both default 20,000 reads on a 22,498-entity world and lowered strict
//     limits) without charging or warning kiln.world.
//  2. Public mod owners (and even kiln.world's own owner passed directly to public kiln.queries *_by entries)
//     stay strictly charged and are refused with FrameBudget when over budget.
//  3. Every other safety bound stays intact for rider recovery: occupied origin box, 65,536 entity cap,
//     3 ms scan deadline, one-per-step placement scan quota, and mid-program refusal.
#include "../../core/src/gate_internal.h"
#include "../../core/src/services/gate_core.h"
#include "../../core/src/services/rider_realm.h"
#include "../placement_origins_api.h"
#include "../rider_fall_internal.h"
#include "../rider_landing.h"
#include "../rider_landing_checks.h"
#include "../rider_recovery_teleport.h"
#include "../transform_layout.h"
#include "../world_internal.h"
#include "../wraps.h"
#include "../../queries/internal.h"
#include "../../queries/placement_colliders.h"
#include "../../queries/ray.h"
#include "../../queries/seh.h"
#include "nlohmann/json.hpp"
#include "placement_origins_fixture.h"
#include "game_functions/queries.g.h"
#include "services/game_functions_core.h"
#include "services/kiln_build.h"
#include "services/kiln_engine.h"
#include "services/kiln_queries.h"
#include "services/kiln_types.h"
#include "services/kiln_window_clock.h"

#include <array>
#include <atomic>
#include <cassert>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <deque>
#include <map>
#include <memory>
#include <string>
#include <string_view>
#include <thread>
#include <vector>

#ifndef KILN_WORLD_ORIGIN_BUDGET_MS
#error "compile with -DKILN_WORLD_ORIGIN_BUDGET_MS=250 (rider_landing_budget_test.sh)"
#endif

extern "C" KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info);

namespace {

constexpr auto kPastDeadline = std::chrono::milliseconds(KILN_WORLD_ORIGIN_BUDGET_MS + 50);
constexpr KilnOwner kWorldOwner = 10;
constexpr KilnOwner kQueriesOwner = 11;
constexpr KilnOwner kModOwner = 42;
constexpr uint64_t kWorldSession = 7;
constexpr uint32_t kRiderEntity = 1;
constexpr uint32_t kRiderGen = 3;
constexpr uint64_t kPlayerSession = 101;
constexpr uint64_t kProtectionHandle = 99;

// Component hashes matching rider_landing.cpp
constexpr uint32_t kMovementCollider = 0x0499889eu;
constexpr uint32_t kMovementConfig = 0x82255e68u;
constexpr uint32_t kActor = 0x009e8b34u;

int g_failures = 0;
#define CHECK(expr, msg)                                                                              \
    do {                                                                                              \
        if (!(expr)) {                                                                                \
            std::fprintf(stderr, "FAIL %s:%d: %s (%s)\n", __FILE__, __LINE__, msg, #expr);            \
            ++g_failures;                                                                             \
        }                                                                                             \
    } while (0)

// ---- Shared fake engine/world state ----
uintptr_t g_world_ptr = 0;
uint64_t g_step = 1;
uint32_t g_phase = KILN_WINDOW_PRE;
bool g_in_program = false;
std::chrono::milliseconds g_stall_before{};
std::chrono::milliseconds g_stall_after{};

KilnVec3 g_rider_pos{10.0, 5.0, 10.0};
float g_ground_hit_y = 4.93f;
bool g_los_wall = false;
bool g_collider_occupied = false;

const KilnWorldPlacementOriginApi* g_origin_scan = nullptr;
const KilnQueriesApi* g_queries_api = nullptr;
KilnWorldEventFn g_queries_world_cb = nullptr;
void* g_queries_world_user = nullptr;

// Guarded teleport capture (for testing revalidate)
RiderRecoveryTeleportRequest g_submitted_req{};
bool g_have_submitted = false;
uint64_t g_next_ticket = 1;

// Active real Gate instance
std::unique_ptr<kiln::gate::Gate> g_gate;
std::vector<std::string> g_gate_logs;

// ---- Fake reflection types for rider_landing.cpp resolve_body() ----
struct FakeField {
    const char* name;
    uint64_t offset;
    const char* type_name;
};
struct FakeEnum {
    const char* name;
    int64_t value;
};
struct FakeType {
    const char* name;
    uint8_t kind;
    uint32_t size;
    std::vector<FakeField> fields;
    std::vector<FakeEnum> enums;
};
std::deque<FakeType> g_types_store;
std::map<std::string_view, const FakeType*> g_types_by_name;

void add_type(FakeType t) {
    g_types_store.push_back(std::move(t));
    const FakeType& ref = g_types_store.back();
    g_types_by_name[ref.name] = &ref;
}

void init_fake_types() {
    g_types_store.clear();
    g_types_by_name.clear();
    add_type({"u8", KILN_TYPE_U8, 1, {}, {}});
    add_type({"u32", KILN_TYPE_U32, 4, {}, {}});
    add_type({"f32", KILN_TYPE_F32, 4, {}, {}});
    add_type({"vec3f", KILN_TYPE_STATIC_ARRAY, 12, {}, {}});
    add_type({"keen::ecs::MovementColliderConfig", KILN_TYPE_STRUCT, 32,
              {{"width", 0, "f32"}, {"height", 4, "f32"}}, {}});
    add_type({"keen::WorldTransform", KILN_TYPE_STRUCT, 56, {{"scale", 40, "vec3f"}}, {}});
    add_type({"keen::ecs::CurrentTransform", KILN_TYPE_STRUCT, 56,
              {{"transform", 0, "keen::WorldTransform"}}, {}});
    add_type({"keen::ecs::MovementCollisionResults", KILN_TYPE_STRUCT, 64,
              {{"hasGroundCollision", 0, "u8"},
               {"isGroundWalkable", 1, "u8"},
               {"hasSpheroidCollision", 2, "u8"},
               {"hasEmergencyGroundCollision", 3, "u8"},
               {"groundDistance", 4, "f32"},
               {"hasPlayerSpheroidCollision", 8, "u8"},
               {"preventFallDamage", 9, "u8"},
               {"attachmentEntityId", 12, "u32"}},
              {}});
    add_type({"keen::ecs::OptionalMovementCollisionResults", KILN_TYPE_STRUCT, 68,
              {{"m_value", 0, "keen::ecs::MovementCollisionResults"}, {"m_isSet", 64, "u8"}}, {}});
    add_type({"keen::ecs::MovementCollider", KILN_TYPE_STRUCT, 84,
              {{"isWorldColliderReady", 4, "u8"},
               {"isEnabled", 5, "u8"},
               {"results", 8, "keen::ecs::OptionalMovementCollisionResults"},
               {"stuckTimer", 76, "f32"}},
              {}});
    add_type({"keen::actor::StateFlag", KILN_TYPE_ENUM, 8, {}, {{"Grounded", 0}, {"Dead", 7}}});
}

KilnTypesApi make_types_api() {
    KilnTypesApi t{};
    t.header = {sizeof t, KILN_TYPES_VERSION};
    t.type_by_name = [](KilnStr name) -> const KilnType* {
        const auto it = g_types_by_name.find(std::string_view(name.ptr, name.len));
        return it == g_types_by_name.end() ? nullptr : reinterpret_cast<const KilnType*>(it->second);
    };
    t.type_info = [](const KilnType* ty, KilnTypeInfo* out) -> KilnResult {
        if (!ty || !out) return KILN_ERR_INVALID_ARGUMENT;
        const auto& n = *reinterpret_cast<const FakeType*>(ty);
        const uint32_t sz = out->size;
        *out = {};
        out->size = sz;
        out->name = KilnStr{n.name, std::strlen(n.name)};
        out->qualified_name = out->name;
        out->type_size = n.size;
        out->kind = n.kind;
        out->field_count = static_cast<uint32_t>(n.kind == KILN_TYPE_ENUM ? n.enums.size() : n.fields.size());
        return KILN_OK;
    };
    t.type_field = [](const KilnType* ty, uint32_t index, KilnTypeField* out) -> KilnResult {
        const auto& n = *reinterpret_cast<const FakeType*>(ty);
        if (index >= n.fields.size()) return KILN_ERR_NOT_FOUND;
        const auto& f = n.fields[index];
        out->name = KilnStr{f.name, std::strlen(f.name)};
        out->offset = f.offset;
        const auto it = g_types_by_name.find(f.type_name);
        out->type = it == g_types_by_name.end() ? nullptr : reinterpret_cast<const KilnType*>(it->second);
        return KILN_OK;
    };
    t.type_enum = [](const KilnType* ty, uint32_t index, KilnStr* name, int64_t* value) -> KilnResult {
        const auto& n = *reinterpret_cast<const FakeType*>(ty);
        if (index >= n.enums.size()) return KILN_ERR_NOT_FOUND;
        *name = KilnStr{n.enums[index].name, std::strlen(n.enums[index].name)};
        *value = n.enums[index].value;
        return KILN_OK;
    };
    return t;
}
KilnTypesApi g_types_api;

// ---- Fake rider components ----
std::array<uint8_t, 32> g_rider_config{};
std::array<uint8_t, 56> g_rider_transform{};
std::array<uint8_t, 84> g_rider_movement{};
std::array<uint8_t, 16> g_rider_actor{};

void init_rider_components() {
    g_rider_config.fill(0);
    const float w = 0.55f, h = 1.82f;
    std::memcpy(g_rider_config.data() + 0, &w, sizeof w);
    std::memcpy(g_rider_config.data() + 4, &h, sizeof h);

    g_rider_transform.fill(0);
    const float scale[3]{1.f, 1.f, 1.f};
    std::memcpy(g_rider_transform.data() + 40, scale, sizeof scale);

    g_rider_movement.fill(0);
    g_rider_movement[4] = 1;       // isWorldColliderReady
    g_rider_movement[5] = 1;       // isEnabled
    g_rider_movement[8 + 64] = 1;  // results.m_isSet
    g_rider_movement[8 + 0] = 1;   // hasGroundCollision
    g_rider_movement[8 + 1] = 1;   // isGroundWalkable
    g_rider_movement[8 + 2] = 0;   // hasSpheroidCollision
    g_rider_movement[8 + 3] = 0;   // hasEmergencyGroundCollision
    const float dist = 0.0f;
    std::memcpy(g_rider_movement.data() + 8 + 4, &dist, sizeof dist);

    g_rider_actor.fill(0);
    const uint64_t flags = 1ull << 0;  // Grounded, not Dead
    std::memcpy(g_rider_actor.data(), &flags, sizeof flags);
}

// ---- Fake voxel grid memory for queries.cpp ----
constexpr uintptr_t kGridAddr = 0x100000;
constexpr uintptr_t kRealmsAddr = 0x200000;
constexpr uintptr_t kRayGridAddr = 0x400000;
constexpr uintptr_t kMinLenAddr = 0x500000;
constexpr uintptr_t kVoxelRayFn = 0x600000;
std::map<uintptr_t, std::vector<uint8_t>> g_qmem;

template <class T>
void qpoke(uintptr_t base, size_t off, T v) {
    std::memcpy(g_qmem[base].data() + off, &v, sizeof v);
}

void init_voxel_grid() {
    g_qmem.clear();
    g_qmem[kGridAddr].assign(0x2000, 0);
    g_qmem[kRealmsAddr].assign(0x3870 * 2, 0);
    g_qmem[kRayGridAddr].assign(0x100, 0);
    g_qmem[kMinLenAddr].resize(4);
    qpoke<uintptr_t>(kGridAddr, 0x1bf8, kRealmsAddr);
    qpoke<uint64_t>(kGridAddr, 0x1c00, 1);
    qpoke<uintptr_t>(kRealmsAddr, 0, kRayGridAddr);
    qpoke<float>(kRayGridAddr, 0x70, 0.0f);
    qpoke<float>(kRayGridAddr, 0x74, 0.0f);
    qpoke<float>(kRayGridAddr, 0x78, 0.0f);
    qpoke<uint32_t>(kRayGridAddr, 0x10, 4);   // 2^4 = 16 m per cell block
    qpoke<uint32_t>(kRayGridAddr, 0x14, 8);   // X,Z: [0, 128)
    qpoke<uint32_t>(kRayGridAddr, 0x18, 4);   // Y:   [0, 64)
    qpoke<uint32_t>(kMinLenAddr, 0, kq::kRayMinLengthBits);
}

// ---- Service tables ----
const KilnWindowClockApiV1 g_window_clock{
    {sizeof(KilnWindowClockApiV1), KILN_WINDOW_CLOCK_VERSION},
    [](KilnWindowStateV1* out) -> KilnResult {
        out->world_epoch = kWorldSession;
        out->step = g_step;
        out->phase = g_phase;
        out->world_thread = 1;
        return KILN_OK;
    },
};

const KilnEngineApi g_engine_api = [] {
    KilnEngineApi e{};
    e.header = {sizeof e, KILN_ENGINE_VERSION};
    e.identity = [](KilnEngineIdentity* out) -> KilnResult {
        out->status = KILN_ENGINE_EXACT;
        std::strcpy(out->profile_id, "enshrouded-server-27054986");
        return KILN_OK;
    };
    return e;
}();

const KilnRiderRealmApi g_realm_api{
    {sizeof(KilnRiderRealmApi), KILN_RIDER_REALM_VERSION},
    [](const KilnAttachmentKey*, uint32_t* realm) -> bool {
        *realm = 0;
        return true;
    },
    [](const KilnAttachmentKey*, uint32_t realm, uint64_t) -> bool { return realm == 0; },
};

const KilnRiderFallApi g_fall_api = [] {
    KilnRiderFallApi f{};
    f.header = {sizeof f, KILN_RIDER_FALL_VERSION};
    f.valid = [](KilnHandle h) -> bool { return h == kProtectionHandle; };
    return f;
}();

const RiderRecoveryTeleportApi g_teleport_api{
    {sizeof(RiderRecoveryTeleportApi), kRiderRecoveryTeleportVersion},
    []() -> bool { return true; },
    [](const RiderRecoveryTeleportRequest* req, uint64_t* ticket) -> KilnResult {
        g_submitted_req = *req;
        g_have_submitted = true;
        *ticket = g_next_ticket++;
        return KILN_OK;
    },
    [](const KilnAttachmentKey*, const KilnAttachmentKey*, int64_t*) -> KilnResult { return KILN_ERR_UNAVAILABLE; },
};

const KilnBuildApi g_build_api = [] {
    KilnBuildApi b{};
    b.header = {sizeof b, KILN_BUILD_VERSION};
    b.status = [](KilnBuildStatus* out) -> KilnResult {
        out->read = out->world = 1;
        return KILN_OK;
    };
    b.grid = [](KilnBuildGrid* out) -> KilnResult {
        out->level = 6;
        out->cell_size = 0.5;
        out->block = 8;
        out->origin = {0.0, 0.0, 0.0};
        out->cells_min[0] = out->cells_min[1] = out->cells_min[2] = 0;
        out->cells_max[0] = out->cells_max[1] = out->cells_max[2] = 64;
        out->tile_cells[0] = out->tile_cells[1] = 32;
        out->tiles[0] = out->tiles[1] = 2;
        return KILN_OK;
    };
    b.read = [](const int32_t*, const uint32_t*, KilnVoxel* out, size_t count) -> KilnResult {
        std::fill_n(out, count, KILN_VOXEL_AIR);
        return KILN_OK;
    };
    b.terrain_budget_reserve = [](uint32_t, uint32_t) -> KilnResult { return KILN_OK; };
    b.terrain_budget_charge = [](double) {};
    return b;
}();

KilnWorldBoundedFindApi g_world_api = [] {
    KilnWorldBoundedFindApi w{};
    w.base.header = {sizeof w, KILN_WORLD_VERSION};
    w.base.component_hash = [](KilnStr name) -> uint32_t {
        return std::string_view(name.ptr, name.len) == "CurrentTransform" ? kw::kCurrentTransformHash : 0;
    };
    w.base.position = [](KilnEntity, KilnVec3* out) -> KilnResult {
        *out = g_rider_pos;
        return KILN_OK;
    };
    w.base.in_program = []() -> uint32_t { return g_in_program ? 1u : 0u; };
    w.find_bounded = [](uint32_t, KilnEntity*, uint32_t, uint32_t, uint32_t* found) -> KilnResult {
        *found = 0;
        return KILN_OK;
    };
    return w;
}();

const KilnGateInternalApi g_gate_internal_api = [] {
    KilnGateInternalApi g{};
    g.header = {sizeof g, KILN_GATE_INTERNAL_VERSION};
    g.kind_desc_size = sizeof(KilnGateKindDesc);
    g.bind_write_size = sizeof(KilnGateBindWrite);
    g.frame_charge = [](KilnOwner owner, uint32_t world_kind, uint32_t reads) -> KilnResult {
        return g_gate ? g_gate->frame_charge(owner, world_kind, reads) : KILN_OK;
    };
    return g;
}();

// The game's VoxelRay (queries.voxelRay, reached through kiln.gate.functions since 0.2.0-dev.32.38): a flat ground at
// g_ground_hit_y and, when g_los_wall, a wall across every horizontal ray.
void fake_voxel_ray(void* out, const float* from, const float* to) {
    auto* h = static_cast<uint8_t*>(out);
    std::memset(h, 0, kq::kHitBytes);
    const float dx = to[0] - from[0], dz = to[2] - from[2];
    const bool horiz = dx * dx + dz * dz > 1e-4f;
    const bool crosses_ground = (from[1] >= g_ground_hit_y && to[1] <= g_ground_hit_y) ||
                                (to[1] >= g_ground_hit_y && from[1] <= g_ground_hit_y);
    const bool hit = horiz ? (g_los_wall || crosses_ground) : crosses_ground;
    if (hit) {
        const float pos[3]{horiz ? (from[0] + to[0]) * 0.5f : from[0],
                           horiz ? (from[1] + to[1]) * 0.5f : g_ground_hit_y,
                           horiz ? (from[2] + to[2]) * 0.5f : from[2]};
        std::memcpy(h, pos, sizeof pos);
        const uint32_t mat = 1;
        const uint16_t vox = 0x01ff;
        std::memcpy(h + 0x0c, &mat, 4);
        std::memcpy(h + 0x10, &vox, 2);
    }
    h[0x12] = 1;           // available
    h[0x13] = hit ? 1 : 0; // hit
    h[0x14] = 0;           // not outside
}

std::unique_ptr<kiln::gate::GameFunctionsCore> g_gf;
std::vector<kiln::gate::functions::ScopedFake> g_gf_fakes;
void init_game_functions() {
    namespace gfn = kiln::gate::functions;
    kiln::gate::GameFunctionsEnv env{};
    env.side = KILN_SIDE_SERVER;
    env.resolve_symbol = [](void*, std::string_view name, uintptr_t* out) -> bool {
        if (name != gfn::queries::voxelRay::kSymbol) return false;
        *out = kVoxelRayFn;
        return true;
    };
    env.install_entry_hook = [](void*, uint32_t, uintptr_t, uint32_t, uint32_t, bool, KilnTypedFn, void*, KilnHandle* out) -> KilnResult {
        *out = 1;
        return KILN_OK;
    };
    g_gf = std::make_unique<kiln::gate::GameFunctionsCore>(env);
    g_gf_fakes.push_back(gfn::queries::voxelRay::set_fake(
        g_gf->table(), [](void* out, void* grid, const void* from, const void* to, const void*) -> gfn::CallResult<void*> {
            assert(reinterpret_cast<uintptr_t>(grid) == kGridAddr);
            fake_voxel_ray(out, static_cast<const float*>(from), static_cast<const float*>(to));
            return {KILN_OK, out};
        }));
}

KilnApi make_host_api() {
    KilnApi api{};
    api.size = sizeof api;
    api.abi_version = KILN_ABI_VERSION;
    api.log = [](KilnOwner, int32_t, KilnStr) {};
    api.on_tick_thread = []() -> bool { return true; };
    api.server_world = []() -> uintptr_t { return g_world_ptr; };
    api.tick_info = [](KilnTickInfo* out) -> KilnResult {
        out->world_kind = KILN_WORLD_SERVER;
        out->step = g_step;
        out->clock = static_cast<uint32_t>(g_step * 2);
        return KILN_OK;
    };
    api.session = [](KilnSessionInfo* out) -> KilnResult {
        out->lifecycle = 1;
        out->state = KILN_SESSION_DEDICATED;
        out->generation = 1;
        out->sessions[KILN_WORLD_SERVER] = kWorldSession;
        out->steps[KILN_WORLD_SERVER] = g_step;
        out->worlds[KILN_WORLD_SERVER] = g_world_ptr;
        return KILN_OK;
    };
    api.feature = [](KilnStr name) -> bool {
        const std::string_view n(name.ptr, name.len);
        return n == "world.lifecycle" || n == "world.entities" || n == "world.find" || n == "queries.voxel_ray" ||
               n == "build.read" || n == "qualified/queries.collider_registration";
    };
    api.symbol = [](KilnStr name, uintptr_t* out) -> KilnResult {
        const std::string_view n(name.ptr, name.len);
        if (n == "queries/RayMinLength") return *out = kMinLenAddr, KILN_OK;
        return KILN_ERR_NOT_FOUND;
    };
    api.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        const std::string_view n(name.ptr, name.len);
        if (n == "world/entity.chunk") return *out = 32, KILN_OK;
        if (n == "world/entity.index") return *out = 48, KILN_OK;
        if (n == "world/layout.strides") return *out = 128, KILN_OK;
        if (n == "world/layout.offsets") return *out = 64, KILN_OK;
        if (n == "queries/grid.realms") return *out = 0x1bf8, KILN_OK;
        if (n == "queries/grid.realm_count") return *out = 0x1c00, KILN_OK;
        if (n == "queries/realm.stride") return *out = 0x3870, KILN_OK;
        if (n == "queries/ray_grid.origin") return *out = 0x70, KILN_OK;
        if (n == "queries/ray_grid.shift") return *out = 0x10, KILN_OK;
        if (n == "queries/ray_grid.horizontal_count") return *out = 0x14, KILN_OK;
        if (n == "queries/ray_grid.vertical_count") return *out = 0x18, KILN_OK;
        if (n == "queries/ray.min_length_bits") return *out = kq::kRayMinLengthBits, KILN_OK;
        return KILN_ERR_NOT_FOUND;
    };
    api.singleton = [](uintptr_t, KilnStr name) -> uintptr_t {
        return std::string_view(name.ptr, name.len) == "ecs::VoxelGrid" ? kGridAddr : 0;
    };
    api.path = [](int32_t, char*, size_t, size_t*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    api.subscribe_world = [](KilnOwner, KilnWorldEventFn fn, void* user, KilnHandle* out) -> KilnResult {
        g_queries_world_cb = fn;
        g_queries_world_user = user;
        if (out) *out = 1;
        return KILN_OK;
    };
    api.register_service = [](KilnOwner, KilnStr name, const void* table) -> KilnResult {
        const std::string_view n(name.ptr, name.len);
        if (n == kWorldOriginScan) g_origin_scan = static_cast<const KilnWorldPlacementOriginApi*>(table);
        if (n == KILN_QUERIES_SERVICE) g_queries_api = static_cast<const KilnQueriesApi*>(table);
        return KILN_OK;
    };
    api.service = [](KilnStr name, uint32_t) -> const void* {
        const std::string_view n(name.ptr, name.len);
        if (n == kWorldOriginScan) return g_origin_scan;
        if (n == KILN_QUERIES_SERVICE) return g_queries_api;
        if (n == KILN_WORLD_SERVICE) return &g_world_api.base;
        if (n == KILN_BUILD_SERVICE) return &g_build_api;
        if (n == KILN_ENGINE_SERVICE) return &g_engine_api;
        if (n == KILN_WINDOW_CLOCK_SERVICE) return &g_window_clock;
        if (n == KILN_TYPES_SERVICE) return &g_types_api;
        if (n == KILN_RIDER_REALM_SERVICE) return &g_realm_api;
        if (n == KILN_RIDER_FALL_SERVICE) return &g_fall_api;
        if (n == kRiderRecoveryTeleportService) return &g_teleport_api;
        if (n == KILN_GATE_INTERNAL_SERVICE) return &g_gate_internal_api;
        if (n == KILN_GATE_FUNCTIONS_SERVICE) return g_gf ? static_cast<const void*>(g_gf->table()) : nullptr;
        return nullptr;
    };
    return api;
}
KilnApi g_host_api;

void init_gate(uint32_t frame_reads, bool frame_hard) {
    g_gate_logs.clear();
    kiln::gate::Env env{};
    env.owner_id = [](void*, KilnOwner owner) -> std::string {
        if (owner == kWorldOwner) return "service:kiln-world";
        if (owner == kQueriesOwner) return "service:kiln-queries";
        if (owner == kModOwner) return "mod:testmod";
        return "";
    };
    env.owner_create = [](void*, std::string_view) -> KilnOwner { return 0; };
    env.owner_revoke = [](void*, KilnOwner) {};
    env.on_world_thread = [](void*, uint32_t) -> bool { return true; };
    env.side = [](void*) -> uint32_t { return KILN_SIDE_SERVER; };
    env.has_world = [](void*, uint32_t wk) -> bool { return wk == KILN_WORLD_SERVER; };
    env.now_us = [](void*) -> uint64_t { return g_step * 20000; };
    env.log = [](void*, int, const char* text) { g_gate_logs.emplace_back(text ? text : ""); };
    env.guard = [](void*, void (*fn)(void*), void* ctx) -> bool {
        fn(ctx);
        return true;
    };
    kiln::gate::Config cfg{};
    cfg.frame_reads = frame_reads;
    cfg.frame_hard = frame_hard;
    g_gate = std::make_unique<kiln::gate::Gate>(env, cfg);
    g_gate->world_started(KILN_WORLD_SERVER, kWorldSession);
    g_gate->turn(KILN_WORLD_SERVER, g_step);
}

void next_step() {
    ++g_step;
    if (g_gate) g_gate->turn(KILN_WORLD_SERVER, g_step);
}

}  // namespace

// ---- kw:: leaves required by rider_landing.cpp and placement_origins.cpp ----
namespace kw {
namespace rider_fall {
bool current(KilnHandle h, const KilnAttachmentKey& rider, uint64_t step) {
    return h == kProtectionHandle && rider.entity == kRiderEntity && step == g_step;
}
}  // namespace rider_fall
const KilnApi* g_api = nullptr;
KilnOwner g_owner = kWorldOwner;
Layout L{};
Features F{};
std::atomic<uintptr_t> g_world{0};

void logf(int, const char*, ...) {}
bool ecs_prod_available() { return true; }
bool find_layout_matches(uintptr_t, uint32_t, uint32_t) { return false; }  // the batch of transforms is not used here
uint32_t KILN_CALL in_program() { return g_in_program ? 1u : 0u; }
uint64_t KILN_CALL game_world_session(uint32_t) { return kWorldSession; }
int64_t m_to_fixed(double m) { return static_cast<int64_t>(std::llround(m * 4294967296.0)); }

bool seh_copy(void* out, const void* src, size_t size) {
    std::memcpy(out, src, size);
    return true;
}

bool seh_call(void (*fn)(void*), void* context, unsigned long*) {
    if (g_stall_before.count()) std::this_thread::sleep_for(g_stall_before);
    fn(context);
    if (g_stall_after.count()) std::this_thread::sleep_for(g_stall_after);
    return true;
}

KilnResult KILN_CALL t_ecs_registration(uint32_t kind, uint32_t comp, KilnEcsRegistrationDetail* out) {
    assert(kind == KILN_WORLD_SERVER && comp == kCurrentTransformHash);
    out->status = KILN_ECS_OK;
    out->component = comp;
    out->index = 7;
    out->runtime_size = 56;
    out->layout_stamp = 0x5eed;
    return KILN_OK;
}

KilnResult core_entity_open(uint64_t world, KilnEntity entity, KilnObjectRef* out) {
    if (world != kWorldSession || entity != kRiderEntity) return KILN_ERR_NOT_FOUND;
    *out = {};
    out->size = sizeof *out;
    out->entity = entity;
    out->generation = kRiderGen;
    out->world_kind = KILN_WORLD_SERVER;
    out->session = world;
    return KILN_OK;
}

namespace airborne {
bool in_air(KilnEntity, uint32_t) { return false; }  // no creature flies here
}  // namespace airborne

bool core_entity_live(const KilnObjectRef& ref) {
    return ref.entity == kRiderEntity && ref.generation == kRiderGen && ref.session == kWorldSession;
}

const void* component(KilnEntity entity, uint32_t hash, uint32_t* out_size) {
    if (entity != kRiderEntity) return nullptr;
    if (hash == kCurrentTransformHash) return *out_size = static_cast<uint32_t>(g_rider_transform.size()), g_rider_transform.data();
    if (hash == kMovementCollider) return *out_size = static_cast<uint32_t>(g_rider_movement.size()), g_rider_movement.data();
    if (hash == kActor) return *out_size = static_cast<uint32_t>(g_rider_actor.size()), g_rider_actor.data();
    return nullptr;
}

const void* template_component(KilnEntity entity, uint32_t hash, uint32_t* out_size) {
    if (entity == kRiderEntity && hash == kMovementConfig)
        return *out_size = static_cast<uint32_t>(g_rider_config.size()), g_rider_config.data();
    return nullptr;
}

KilnResult position(KilnEntity entity, KilnVec3* out) {
    if (entity != kRiderEntity) return KILN_ERR_NOT_FOUND;
    *out = g_rider_pos;
    return KILN_OK;
}

KilnResult find(uint32_t, KilnEntity*, uint32_t, uint32_t* found, uint32_t) {
    *found = 0;
    return KILN_OK;
}
}  // namespace kw

// ---- kq:: game-leaf stubs required by queries.cpp ----
namespace kq {
bool seh_copy(uintptr_t address, void* out, size_t n) {
    for (const auto& [base, buf] : g_qmem) {
        if (address >= base && address - base + n <= buf.size()) {
            std::memcpy(out, buf.data() + (address - base), n);
            return true;
        }
    }
    return false;
}

void resolve_collider_volume() {}
bool check_collider_residency(const Clock&, uint32_t, const KilnVec3&, const KilnVec3&) { return true; }
VolumeResult check_collider_volume(const KilnQueryEntityRequest&, const KilnEntity*, uint32_t) {
    return {true, g_collider_occupied, g_collider_occupied ? "ColliderInBody" : nullptr};
}
ColliderCollectResult query_collider_volume(const KilnQueryEntityRequest&) {
    return {false, true, false, "ColliderQueryUnavailable", {}};
}

void path_resolve() {}
void path_ready() {}
void path_world_closed(uint32_t) {}
KilnResult KILN_CALL t_path_submit(KilnOwner, const KilnQueryPathRequest*, KilnQueryPathAdmission*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL t_path_cancel(KilnOwner, uint64_t) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL t_path_poll(KilnOwner, KilnQueryPathUpdate*, KilnQueryPathPoint*, uint32_t, uint32_t*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL t_path_retire(KilnOwner) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL t_path_submit_ex(KilnOwner, const KilnQueryPathRequestEx*, KilnQueryPathAdmissionEx*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL t_path_poll_ex(KilnOwner, KilnQueryPathUpdate*, KilnQueryPathPlan*, KilnQueryPathStep*, uint32_t, uint32_t*) { return KILN_ERR_UNAVAILABLE; }

void water_resolve() {}
void water_ready() {}
void water_world_closed() {}
KilnResult KILN_CALL t_water(KilnOwner, const KilnQueryWaterRequest*, KilnQueryWaterResult*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL t_water_add(KilnOwner, const KilnQueryWaterWriteRequest*, KilnQueryWaterWriteResult*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL t_water_remove(KilnOwner, const KilnQueryWaterWriteRequest*, KilnQueryWaterWriteResult*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL t_water_clear_box(KilnOwner, const KilnQueryWaterBoxRequest*, KilnQueryWaterWriteResult*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL t_water_lakes(KilnOwner, KilnQueryWaterLake*, uint32_t, KilnQueryWaterLakesResult*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL t_water_lake_set(KilnOwner, const KilnQueryWaterLakeSetRequest*, KilnQueryWaterLakeSetResult*) { return KILN_ERR_UNAVAILABLE; }

void ground_resolve() {}
void ground_ready() {}
void ground_world_closed() {}
KilnResult KILN_CALL t_playable_bounds(KilnQueryPlayableBounds*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL t_shroud_sample(KilnOwner, const KilnQueryShroudRequest*, KilnQueryShroudResult*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL t_shroud_patches(uint32_t, uint32_t, const uint32_t*, const uint8_t*, uint32_t, uint8_t*) { return KILN_ERR_UNAVAILABLE; }
void shroud_closed(uint32_t, uint32_t) {}

void doors_ready() {}
void doors_closed() {}
void doors_shutdown() {}
KilnResult KILN_CALL t_door_bind(KilnOwner, KilnStr) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL t_door_state(KilnEntity, KilnQueryDoor*) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL t_door_set(KilnOwner, KilnEntity, uint32_t, uint32_t) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL t_door_lock(KilnOwner, KilnEntity, uint32_t) { return KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL t_door_release_owner(KilnOwner) { return KILN_ERR_UNAVAILABLE; }
}  // namespace kq

static kw::landing::Candidate nearby_candidate(const KilnAttachmentKey& rider, const KilnVec3& feet) {
    kw::landing::Candidate c{};
    c.rider = rider;
    c.route = kw::recover::Destination::Nearby;
    c.feet[0] = kw::m_to_fixed(feet.x);
    c.feet[1] = kw::m_to_fixed(feet.y);
    c.feet[2] = kw::m_to_fixed(feet.z);
    c.base[0] = kw::m_to_fixed(g_rider_pos.x);
    c.base[1] = kw::m_to_fixed(g_rider_pos.y);
    c.base[2] = kw::m_to_fixed(g_rider_pos.z);
    return c;
}

static std::string str_of(KilnStr s) { return s.ptr ? std::string(s.ptr, s.len) : std::string(); }

int main() {
    init_fake_types();
    g_types_api = make_types_api();
    init_rider_components();
    init_voxel_grid();

    // Wire a real 22,498-entity world (above the 20,000 strict Gate frame-read budget, below the 65,536 scanner cap).
    origin_fixture::BigWorld world(22498);
    g_world_ptr = world.world();
    kw::g_world.store(g_world_ptr);
    kw::L.world_storage = 0;
    kw::L.storage_entities = 0;
    kw::L.map = {8, 0, 16, 24, 32};
    kw::L.entity_id = 16;
    kw::L.entity_layout = 24;
    kw::L.actor_state = 0;
    kw::F.dead = true;

    init_game_functions();
    g_host_api = make_host_api();
    kw::g_api = &g_host_api;
    kw::placement_origins_register();
    assert(g_origin_scan && g_origin_scan->origin_overlap);

    // Boot the real kiln.queries plugin.
    KilnPluginInfo info{};
    assert(kiln_plugin_main(&g_host_api, kQueriesOwner, &info) == KILN_OK);
    assert(g_queries_api && info.on_ready && g_queries_world_cb);
    info.on_ready(nullptr);
    KilnWorldEvent started{sizeof(KilnWorldEvent), KILN_WORLD_STARTED, KILN_WORLD_SERVER, kWorldSession, g_world_ptr};
    g_queries_world_cb(&started, g_queries_world_user);

    const KilnAttachmentKey rider{kRiderEntity, kRiderGen, kWorldSession, kPlayerSession};
    const KilnVec3 target_feet{11.6, 5.0, 10.0};

    // ---- Scenario 1: Default strict Gate frame budget (20,000 reads/owner/step, hard = true) on a 22,498-entity world ----
    init_gate(20000, true);
    next_step();
    {
        double hit_y = 0;
        const char* why = "";
        const auto v = kw::landing::ground(rider, {11.6, 5.5, 10.0}, 4.0, &hit_y, &why);
        CHECK(v == kw::landing::Verdict::Clear && std::abs(hit_y - 4.93) < 1e-4,
              "strict 20k Gate: rider recovery ground ray succeeds");
    }
    {
        auto cand = nearby_candidate(rider, target_feet);
        const char* why = "";
        const auto v = kw::landing::check(cand, &why);
        CHECK(v == kw::landing::Verdict::Clear,
              ("strict 20k Gate on 22,498 entities: rider landing check succeeds (got why=" + std::string(why ? why : "") + ")").c_str());

        // Submit guarded move and run its final Pre revalidation on the next step under the same strict 20k Gate.
        if (v == kw::landing::Verdict::Clear) {
            uint64_t ticket = 0;
            auto dummy_cb = [](const KilnTeleportResult*, void*) {};
            CHECK(kw::landing::move(cand, kProtectionHandle, dummy_cb, nullptr, &ticket) == KILN_OK && g_have_submitted,
                  "strict 20k Gate: rider landing move submits");
            next_step();
            const bool reval_ok = g_submitted_req.revalidate(&g_submitted_req, g_step);
            CHECK(reval_ok, ("strict 20k Gate on 22,498 entities: final Pre revalidation succeeds (refusal=" +
                             std::string(kw::landing::last_refusal()) + ")")
                                .c_str());
            CHECK(g_submitted_req.current(&g_submitted_req, g_step), "guarded stock worker accepts the same step");
            KilnTeleportResult done{};
            done.size = sizeof done;
            done.entity = kRiderEntity;
            done.request = ticket;
            done.status = KILN_TELEPORT_MOVED;
            done.position = target_feet;
            done.target = target_feet;
            g_submitted_req.result(&done, g_submitted_req.user);
        }
    }
    // Post-move native verification (verify / LateStanding) under strict 20k Gate on 22,498 entities.
    next_step();
    {
        g_rider_pos = target_feet;
        auto cand = nearby_candidate(rider, target_feet);
        const char* why = "";
        kw::landing::Probe probe{};
        const auto v = kw::landing::verify(rider, &cand, &why, &probe);
        CHECK(v == kw::landing::Verdict::Clear && probe.origin_checked == 1 && probe.volume_checked == 1,
              ("strict 20k Gate on 22,498 entities: post-move verify succeeds (got why=" + std::string(why ? why : "") + ")").c_str());
        g_rider_pos = {10.0, 5.0, 10.0};
    }
    // Verify kiln.world had zero reads charged and zero frame-budget warnings in the Gate server section.
    {
        char buf[16384]{};
        size_t len = 0;
        CHECK(g_gate->report_json(buf, sizeof buf, &len) == KILN_OK, "gate report_json");
        const auto doc = nlohmann::json::parse(std::string_view(buf, len));
        const auto& server = doc.at("gate").at("server");
        CHECK(server.at("frameReads").get<uint64_t>() == 0 && server.at("frameOver").get<uint64_t>() == 0,
              ("strict 20k Gate: server frameReads==0 and frameOver==0 (got frameReads=" +
               std::to_string(server.at("frameReads").get<uint64_t>()) + ", frameOver=" +
               std::to_string(server.at("frameOver").get<uint64_t>()) + ")")
                  .c_str());
        CHECK(g_gate_logs.empty(), "strict 20k Gate: no Gate budget warning logged for rider recovery");
    }

    // ---- Scenario 2: Public mod owner (and kiln.world's own owner called directly) stay strictly charged ----
    next_step();
    {
        KilnQueryEntityRequest box{sizeof box, KILN_QUERY_SHAPE_BOX, {11.6, 5.9, 10.0}, {0.35, 0.9, 0.35}, 0, 0, 0};
        KilnQueryEntityResult out{};
        out.size = sizeof out;
        CHECK(g_queries_api->placement_origins_by(kModOwner, &box, nullptr, 0, &out) == KILN_OK && !out.ok &&
                  str_of(out.reason) == "FrameBudget",
              "strict 20k Gate on 22,498 entities: public mod placement_origins_by is refused FrameBudget");

        // Even kiln.world's own owner is NOT globally exempted in Gate::frame_charge.
        next_step();
        out = {};
        out.size = sizeof out;
        CHECK(g_queries_api->placement_origins_by(kWorldOwner, &box, nullptr, 0, &out) == KILN_OK && !out.ok &&
                  str_of(out.reason) == "FrameBudget",
              "strict 20k Gate on 22,498 entities: kiln.world owner directly on public placement_origins_by is refused FrameBudget");
    }

    // ---- Scenario 3: Lowered strict Gate frame budget (2 reads/owner/step, hard = true) ----
    // Exercises ALL THREE rider-recovery safety query paths (rays, origin scan, volume) against a strict budget
    // that refuses after 2 reads, while verifying public mod owners are still refused on all three.
    init_gate(2, true);
    next_step();
    {
        // 5 ground rays in one step (> strict budget of 2) must all succeed for rider recovery.
        for (int i = 0; i < 5; ++i) {
            double hit_y = 0;
            const char* why = "";
            const auto v = kw::landing::ground(rider, {11.6, 5.5, 10.0}, 4.0, &hit_y, &why);
            CHECK(v == kw::landing::Verdict::Clear,
                  ("strict 2-read Gate: rider recovery ray #" + std::to_string(i + 1) + " succeeds (why=" +
                   std::string(why ? why : "") + ")")
                      .c_str());
        }
        // Full candidate check (5 support rays + 1 LOS ray + 22,498-entity origin scan + placement volume) succeeds.
        auto cand = nearby_candidate(rider, target_feet);
        const char* why = "";
        CHECK(kw::landing::check(cand, &why) == kw::landing::Verdict::Clear,
              ("strict 2-read Gate: rider landing check succeeds (why=" + std::string(why ? why : "") + ")").c_str());

        // Horizontal voxel wall blocks Nearby check() and line_of_sight() with PathBlocked under the same strict Gate.
        next_step();
        g_los_wall = true;
        CHECK(kw::landing::line_of_sight(rider, g_rider_pos, target_feet, &why) == kw::landing::Verdict::Blocked &&
                  std::string_view(why) == "PathBlocked",
              "strict 2-read Gate: wall blocks line_of_sight with PathBlocked");
        auto wall_cand = nearby_candidate(rider, target_feet);
        CHECK(kw::landing::check(wall_cand, &why) == kw::landing::Verdict::Blocked &&
                  std::string_view(why) == "PathBlocked",
              "strict 2-read Gate: wall blocks Nearby check with PathBlocked");
        g_los_wall = false;

        // Prop-support slab volume query succeeds on next step under strict 2-read Gate, even after 2 rays in the same
        // step (which exhaust a 2-read budget for any charged owner).
        next_step();
        for (int i = 0; i < 2; ++i) {
            double hit_y = 0;
            const char* rwhy = "";
            CHECK(kw::landing::ground(rider, {11.6, 5.5, 10.0}, 4.0, &hit_y, &rwhy) == kw::landing::Verdict::Clear,
                  "strict 2-read Gate: pre-slab ground ray succeeds");
        }
        g_collider_occupied = true;
        cand.realm = 0;
        CHECK(kw::landing::slab_support(cand, &why) == kw::landing::Verdict::Clear && cand.prop_support,
              ("strict 2-read Gate: rider slab_support succeeds after 2 rays (why=" + std::string(why ? why : "") + ")").c_str());
        g_collider_occupied = false;

        // Post-move verify succeeds on next step under strict 2-read Gate.
        next_step();
        g_rider_pos = target_feet;
        kw::landing::Probe probe{};
        CHECK(kw::landing::verify(rider, &cand, &why, &probe) == kw::landing::Verdict::Clear,
              ("strict 2-read Gate: rider verify succeeds (why=" + std::string(why ? why : "") + ")").c_str());
        g_rider_pos = {10.0, 5.0, 10.0};
    }
    // Public mod owner on the exact same strict 2-read Gate is refused FrameBudget on rays, volume, and origins.
    next_step();
    {
        KilnQueryRayRequest ray{sizeof ray, 0, {11.6, 5.5, 10.0}, {11.6, 1.5, 10.0}};
        KilnQueryRayResult rout{};
        rout.size = sizeof rout;
        CHECK(g_queries_api->ray_voxels_by(kModOwner, &ray, &rout) == KILN_OK && rout.ok,
              "strict 2-read Gate: mod ray #1 admitted");
        rout = {sizeof rout};
        CHECK(g_queries_api->ray_voxels_by(kModOwner, &ray, &rout) == KILN_OK && rout.ok,
              "strict 2-read Gate: mod ray #2 admitted");
        rout = {sizeof rout};
        CHECK(g_queries_api->ray_voxels_by(kModOwner, &ray, &rout) == KILN_OK && !rout.ok &&
                  str_of(rout.reason) == "FrameBudget",
              "strict 2-read Gate: mod ray #3 refused FrameBudget");

        KilnQueryEntityRequest box{sizeof box, KILN_QUERY_SHAPE_BOX, {11.6, 5.9, 10.0}, {0.35, 0.9, 0.35}, 0, 0, 0};
        KilnQueryEntityResult vout{sizeof vout};
        CHECK(g_queries_api->placement_volume_by(kModOwner, 0, &box, nullptr, 0, 3, &vout) == KILN_OK && !vout.ok &&
                  str_of(vout.reason) == "FrameBudget",
              "strict 2-read Gate: mod placement_volume_by refused FrameBudget when budget spent");

        // Fresh step: mod placement_volume_by succeeds once (1 read), ray succeeds once (2nd read), next ray refuses,
        // and placement_origins_by (22,498 reads) refuses FrameBudget.
        next_step();
        vout = {sizeof vout};
        CHECK(g_queries_api->placement_volume_by(kModOwner, 0, &box, nullptr, 0, 3, &vout) == KILN_OK && vout.ok,
              "strict 2-read Gate: mod placement_volume_by admitted on fresh step (read 1)");
        rout = {sizeof rout};
        CHECK(g_queries_api->ray_voxels_by(kModOwner, &ray, &rout) == KILN_OK && rout.ok,
              "strict 2-read Gate: mod ray admitted on fresh step (read 2)");
        rout = {sizeof rout};
        CHECK(g_queries_api->ray_voxels_by(kModOwner, &ray, &rout) == KILN_OK && !rout.ok &&
                  str_of(rout.reason) == "FrameBudget",
              "strict 2-read Gate: mod ray refused FrameBudget after volume + ray spent 2 reads");
        KilnQueryEntityResult oout{sizeof oout};
        CHECK(g_queries_api->placement_origins_by(kModOwner, &box, nullptr, 0, &oout) == KILN_OK && !oout.ok &&
                  str_of(oout.reason) == "FrameBudget",
              "strict 2-read Gate: mod placement_origins_by refused FrameBudget");
    }

    // ---- Scenario 4: Every other safety bound stays intact for rider recovery ----
    init_gate(20000, true);
    // 4a. Occupied entity origin inside the candidate box blocks (never clear).
    next_step();
    {
        world.position(7, 11.6, 5.5, 10.0);
        auto cand = nearby_candidate(rider, target_feet);
        const char* why = "";
        CHECK(kw::landing::check(cand, &why) == kw::landing::Verdict::Blocked &&
                  std::string_view(why) == "EntityOriginInBody",
              "safety bound: occupied origin in 22,498-entity world blocks rider recovery");
        world.position(7, 0, -500, 0);
    }
    // 4b. Second origin scan in the same step is still refused by the 1/step placement quota.
    {
        auto cand = nearby_candidate(rider, target_feet);
        const char* why = "";
        CHECK(kw::landing::check(cand, &why) == kw::landing::Verdict::Pending &&
                  std::string_view(why) == "OriginBudget",
              "safety bound: 1/step origin scan quota still holds for rider recovery");
    }
    // 4c. World above the 65,536 entity cap still refuses with OriginScanLimit (never clear).
    next_step();
    {
        world.set_count(kw::placement::kMaxRecords + 1);
        auto cand = nearby_candidate(rider, target_feet);
        const char* why = "";
        CHECK(kw::landing::check(cand, &why) == kw::landing::Verdict::Pending &&
                  std::string_view(why) == "OriginScanLimit",
              "safety bound: >65,536 entities still refuses with OriginScanLimit");
        world.set_count(22498);
    }
    // 4d. Scan deadline exceeded still defers with OriginBudget (never partial-success-as-clear).
    next_step();
    {
        g_stall_after = kPastDeadline;
        auto cand = nearby_candidate(rider, target_feet);
        const char* why = "";
        CHECK(kw::landing::check(cand, &why) == kw::landing::Verdict::Pending &&
                  std::string_view(why) == "OriginBudget",
              "safety bound: scan deadline still defers with OriginBudget");
        g_stall_after = {};
    }
    // 4e. Mid-program call is still refused WrongPhase.
    next_step();
    {
        g_in_program = true;
        auto cand = nearby_candidate(rider, target_feet);
        const char* why = "";
        CHECK(kw::landing::check(cand, &why) == kw::landing::Verdict::Unresolved &&
                  std::string_view(why) == "WrongPhase",
              "safety bound: in_program still refuses with WrongPhase");
        g_in_program = false;
    }

    kw::landing::stop();
    if (g_failures) {
        std::fprintf(stderr, "FAIL rider_landing_budget_test: %d failure(s)\n", g_failures);
        return 1;
    }
    std::puts("PASS rider landing strict Gate frame-budget exemption, mod enforcement, and safety bounds");
    return 0;
}

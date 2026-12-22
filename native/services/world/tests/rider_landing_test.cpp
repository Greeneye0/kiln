// SPDX-License-Identifier: MIT
#include "../../../core/src/services/rider_realm.h"
#include "../rider_landing.h"
#include "../rider_fall_internal.h"
#include "../rider_landing_checks.h"
#include "../rider_recovery_teleport.h"
#include "../world_internal.h"
#include "../wraps.h"
#include "services/kiln_queries.h"
#include "services/kiln_types.h"

#include <algorithm>
#include <array>
#include <cassert>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <limits>
#include <map>
#include <set>
#include <string_view>
#include <utility>
#include <vector>

using namespace kw::landing;

namespace {

// ---- minimal fake server runtime for testing rider_landing.cpp directly ----
struct FakeField {
    const char* name;
    uint64_t offset;
    uint32_t size;
};
struct FakeType {
    const char* name;
    uint8_t kind;
    uint32_t size;
    const FakeField* fields;
    uint32_t field_count;
};
struct FakeEnum {
    const char* name;
    int64_t value;
};

constexpr FakeType kF32{"f32", KILN_TYPE_F32, 4, nullptr, 0};
constexpr FakeType kU8{"u8", KILN_TYPE_U8, 1, nullptr, 0};
constexpr FakeType kU32{"u32", KILN_TYPE_U32, 4, nullptr, 0};
constexpr FakeType kVec3f{"vec3f", KILN_TYPE_STRUCT, 12, nullptr, 0};
constexpr FakeType kWorldXform{"keen::WorldTransform", KILN_TYPE_STRUCT, 56, nullptr, 0};
constexpr FakeType kResVal{"keen::ecs::MovementCollisionResults", KILN_TYPE_STRUCT, 64, nullptr, 0};
constexpr FakeType kOptRes{"keen::ecs::OptionalMovementCollisionResults", KILN_TYPE_STRUCT, 68, nullptr, 0};

constexpr FakeField kCfgFields[] = {{"width", 0, 4}, {"height", 4, 4}};
constexpr FakeField kXformFields[] = {{"transform", 0, 56}};
constexpr FakeField kWorldXformFields[] = {{"scale", 0, 12}};
constexpr FakeField kOptFields[] = {{"m_value", 0, 64}, {"m_isSet", 64, 1}};
constexpr FakeField kResFields[] = {
    {"hasGroundCollision", 0, 1},      {"isGroundWalkable", 1, 1},
    {"hasSpheroidCollision", 2, 1},    {"hasEmergencyGroundCollision", 3, 1},
    {"groundDistance", 4, 4},          {"hasPlayerSpheroidCollision", 8, 1},
    {"preventFallDamage", 9, 1},       {"attachmentEntityId", 12, 4},
};
constexpr FakeField kMoveFields[] = {
    {"isWorldColliderReady", 0, 1}, {"isEnabled", 1, 1}, {"results", 4, 68}, {"stuckTimer", 72, 4},
};
constexpr FakeEnum kStateEnums[] = {{"Grounded", 0}, {"Dead", 7}, {"FloatingOnWater", 43}};

constexpr FakeField kHangsFields[] = {{"attachedToEntityId", 0, 4}};
constexpr FakeType kTypes[] = {
    {"keen::ecs::EntityAttachment", KILN_TYPE_STRUCT, 44, kHangsFields, 1},
    {"keen::ecs::MovementColliderConfig", KILN_TYPE_STRUCT, 32, kCfgFields, 2},
    {"keen::ecs::CurrentTransform", KILN_TYPE_STRUCT, 56, kXformFields, 1},
    {"keen::WorldTransform", KILN_TYPE_STRUCT, 56, kWorldXformFields, 1},
    {"keen::ecs::MovementCollider", KILN_TYPE_STRUCT, 84, kMoveFields, 4},
    {"keen::ecs::OptionalMovementCollisionResults", KILN_TYPE_STRUCT, 68, kOptFields, 2},
    {"keen::ecs::MovementCollisionResults", KILN_TYPE_STRUCT, 64, kResFields, 8},
    {"keen::actor::StateFlag", KILN_TYPE_BITMASK64, 8, nullptr, 3},
};

const KilnType* type_for_size(uint32_t sz) {
    if (sz == 1) return reinterpret_cast<const KilnType*>(&kU8);
    if (sz == 4) return reinterpret_cast<const KilnType*>(&kF32);
    if (sz == 12) return reinterpret_cast<const KilnType*>(&kVec3f);
    if (sz == 56) return reinterpret_cast<const KilnType*>(&kWorldXform);
    if (sz == 64) return reinterpret_cast<const KilnType*>(&kResVal);
    if (sz == 68) return reinterpret_cast<const KilnType*>(&kOptRes);
    return reinterpret_cast<const KilnType*>(&kU32);
}

const KilnType* KILN_CALL fake_type_by_name(KilnStr name) {
    const std::string_view sv(name.ptr, name.len);
    for (const auto& t : kTypes)
        if (sv == t.name) return reinterpret_cast<const KilnType*>(&t);
    return nullptr;
}
KilnResult KILN_CALL fake_type_info(const KilnType* ty, KilnTypeInfo* out) {
    const auto* t = reinterpret_cast<const FakeType*>(ty);
    out->kind = t->kind;
    out->type_size = t->size;
    out->field_count = t->field_count;
    return KILN_OK;
}
KilnResult KILN_CALL fake_type_field(const KilnType* ty, uint32_t idx, KilnTypeField* out) {
    const auto* t = reinterpret_cast<const FakeType*>(ty);
    if (idx >= t->field_count) return KILN_ERR_NOT_FOUND;
    const auto& f = t->fields[idx];
    out->name = {f.name, std::strlen(f.name)};
    out->offset = static_cast<uint32_t>(f.offset);
    out->type = type_for_size(f.size);
    return KILN_OK;
}
KilnResult KILN_CALL fake_type_enum(const KilnType*, uint32_t idx, KilnStr* name, int64_t* value) {
    if (idx >= std::size(kStateEnums)) return KILN_ERR_NOT_FOUND;
    *name = {kStateEnums[idx].name, std::strlen(kStateEnums[idx].name)};
    *value = kStateEnums[idx].value;
    return KILN_OK;
}

KilnTypesApi make_types_api() {
    KilnTypesApi a{};
    a.header = {sizeof(KilnTypesApi), KILN_TYPES_VERSION};
    a.type_by_name = &fake_type_by_name;
    a.type_info = &fake_type_info;
    a.type_field = &fake_type_field;
    a.type_enum = &fake_type_enum;
    return a;
}
const KilnTypesApi fake_types = make_types_api();

bool KILN_CALL fake_realm_resolve(const KilnAttachmentKey*, uint32_t* realm) {
    *realm = 0;
    return true;
}
bool KILN_CALL fake_realm_current(const KilnAttachmentKey*, uint32_t, uint64_t) { return true; }
const KilnRiderRealmApi fake_realm{{sizeof(KilnRiderRealmApi), KILN_RIDER_REALM_VERSION}, &fake_realm_resolve,
                                   &fake_realm_current};

KilnEntity fake_pad_entities[4]{};
KilnEntity unenrolled_pad = 0;
uint32_t fake_pad_count = 0;
KilnVec3 fake_pad_pos[4]{};
bool fake_pad_valid[4]{};
int64_t fake_pad_targets[4][3]{};

KilnResult KILN_CALL fake_pad_target(const KilnAttachmentKey*, const KilnAttachmentKey* pad, int64_t out[3]) {
    for (uint32_t i = 0; i < fake_pad_count; ++i) {
        if (pad && pad->entity == fake_pad_entities[i]) {
            if (!fake_pad_valid[i]) return KILN_ERR_UNAVAILABLE;
            std::copy(std::begin(fake_pad_targets[i]), std::end(fake_pad_targets[i]), out);
            return KILN_OK;
        }
    }
    return KILN_ERR_UNAVAILABLE;
}
bool KILN_CALL fake_stock_ready() { return true; }
RiderRecoveryTeleportRequest submitted{};
uint64_t fake_step = 2085;
bool fake_protected = true;
KilnResult KILN_CALL fake_stock_submit(const RiderRecoveryTeleportRequest* request, uint64_t* ticket) {
    submitted = *request;
    *ticket = 123;
    return KILN_OK;
}
const KilnRiderFallApi fake_fall = [] {
    KilnRiderFallApi api{};
    api.header = {sizeof(api), KILN_RIDER_FALL_VERSION};
    api.valid = [](KilnHandle token) { return token == 9; };
    return api;
}();
const RiderRecoveryTeleportApi fake_stock{{sizeof(RiderRecoveryTeleportApi), kRiderRecoveryTeleportVersion},
                                          &fake_stock_ready, &fake_stock_submit, &fake_pad_target};

// Fake runtime state for rider_landing.cpp tests.
KilnVec3 fake_rider_pos{3037.362, 902.494, 1569.300};
float fake_rider_width = 0.55f;
float fake_rider_height = 1.95f;
uint32_t fake_volume_calls = 0;
double fake_last_vol_low_y = 0.0;
double fake_last_vol_high_y = 0.0;
double fake_uncertain_below_y = 903.0;  // cell [902.5, 903.0) is partly filled surface; >= 903.0 is air
bool fake_solid_torso = false;
bool fake_collider_hit = true;
bool fake_ground_hit = false;
double fake_ground_y = 902.6;
double fake_ground_gx = 0.0;
double fake_ground_gz = 0.0;
double fake_ground_ref_x = 0.0;
double fake_ground_ref_z = 0.0;
bool fake_los_wall = false;
const char* fake_los_fail_reason = nullptr;
uint32_t fake_los_rays = 0;
KilnVec3 fake_last_los_from{};
KilnVec3 fake_last_los_to{};

KilnResult KILN_CALL fake_ray_voxels_by(KilnOwner, const KilnQueryRayRequest* req, KilnQueryRayResult* out) {
    if (!req) {
        out->ok = 0;
        out->reason = {"Invalid", 7};
        return KILN_OK;
    }
    const double hdist2 = (req->to.x - req->from.x) * (req->to.x - req->from.x) +
                          (req->to.z - req->from.z) * (req->to.z - req->from.z);
    if (hdist2 > 1e-6) {
        // Horizontal / sloped LOS ray.
        ++fake_los_rays;
        fake_last_los_from = req->from;
        fake_last_los_to = req->to;
        if (fake_los_fail_reason) {
            out->ok = 0;
            out->hit = 0;
            out->reason = {fake_los_fail_reason, std::strlen(fake_los_fail_reason)};
            return KILN_OK;
        }
        out->ok = 1;
        out->hit = fake_los_wall ? 1u : 0u;
        if (fake_los_wall) {
            out->position = {(req->from.x + req->to.x) * 0.5, (req->from.y + req->to.y) * 0.5,
                             (req->from.z + req->to.z) * 0.5};
        }
        out->reason = {"", 0};
        return KILN_OK;
    }
    const double gy = fake_ground_y + fake_ground_gx * (req->from.x - fake_ground_ref_x) +
                      fake_ground_gz * (req->from.z - fake_ground_ref_z);
    if (fake_ground_hit) {
        if (gy > req->from.y) {
            out->ok = 1;
            out->hit = 1;
            out->position = req->from;
            out->reason = {"", 0};
            return KILN_OK;
        }
        if (gy >= req->to.y) {
            out->ok = 1;
            out->hit = 1;
            out->position = {req->from.x, gy, req->from.z};
            out->reason = {"", 0};
            return KILN_OK;
        }
    }
    out->ok = 1;
    out->hit = 0;
    out->reason = {"", 0};
    return KILN_OK;
}
std::vector<KilnEntity> fake_origin_excluded, fake_volume_excluded;  // what the last query was asked to skip
uint32_t fake_origin_calls = 0;
KilnEntity fake_origin_body = 0;  // an entity whose origin is in every origin box
bool fake_exclusions_refused = false;  // a build without a qualified entity lifetime
const char* fake_volume_refusal = nullptr;  // kiln.queries answers no volume at all, for this reason
KilnResult KILN_CALL fake_placement_origins_by(KilnOwner, const KilnQueryEntityRequest*, const KilnEntity* excluded,
                                               uint32_t count, KilnQueryEntityResult* out) {
    ++fake_origin_calls;
    fake_origin_excluded.assign(excluded, excluded + count);
    if (count && fake_exclusions_refused) {
        out->ok = 0;
        out->reason = {"EntityLifetimeUnverified", 24};
        return KILN_OK;
    }
    out->ok = 1;
    out->total = fake_origin_body && std::find(excluded, excluded + count, fake_origin_body) == excluded + count;
    out->reason = {"", 0};
    return KILN_OK;
}
KilnResult KILN_CALL fake_placement_volume_by(KilnOwner, uint32_t, const KilnQueryEntityRequest* box,
                                              const KilnEntity* excluded, uint32_t count, uint32_t checks,
                                              KilnQueryEntityResult* out) {
    ++fake_volume_calls;
    fake_volume_excluded.assign(excluded, excluded + count);
    if (fake_volume_refusal) {
        out->ok = 0;
        out->total = out->written = 0;
        out->reason = {fake_volume_refusal, std::strlen(fake_volume_refusal)};
        return KILN_OK;
    }
    fake_last_vol_low_y = box->center.y - box->half_extents.y;
    fake_last_vol_high_y = box->center.y + box->half_extents.y;
    out->total = 0;
    out->written = 0;
    if ((checks & 2u) && fake_collider_hit) {
        out->ok = 1;
        out->total = 1;
        out->reason = {"ColliderInBody", 14};
        return KILN_OK;
    }
    if (checks & 1u) {
        if (fake_solid_torso && fake_last_vol_high_y > fake_rider_pos.y + 0.6) {
            out->ok = 1;
            out->total = 1;
            out->reason = {"VoxelVolumeOccupied", 19};
            return KILN_OK;
        }
        double uncertain_below = fake_uncertain_below_y;
        if (fake_ground_hit && (fake_ground_gx != 0.0 || fake_ground_gz != 0.0)) {
            const double x_lo = std::floor((box->center.x - box->half_extents.x) * 2.0) * 0.5;
            const double x_hi = std::ceil((box->center.x + box->half_extents.x) * 2.0) * 0.5;
            const double z_lo = std::floor((box->center.z - box->half_extents.z) * 2.0) * 0.5;
            const double z_hi = std::ceil((box->center.z + box->half_extents.z) * 2.0) * 0.5;
            double max_gy = -1e9;
            for (double cx : {x_lo, x_hi})
                for (double cz : {z_lo, z_hi})
                    max_gy = std::max(max_gy, fake_ground_y + fake_ground_gx * (cx - fake_ground_ref_x) +
                                                  fake_ground_gz * (cz - fake_ground_ref_z));
            uncertain_below = std::max(uncertain_below, std::ceil(max_gy * 2.0) * 0.5);
        }
        if (fake_last_vol_low_y < uncertain_below) {
            out->ok = 0;
            out->written = 0;
            out->reason = {"VoxelVolumeUncertain", 20};
            return KILN_OK;
        }
        out->written |= 1u;
    }
    if (checks & 2u) out->written |= 2u;
    out->ok = 1;
    out->reason = {"", 0};
    return KILN_OK;
}

KilnQueriesApi make_queries_api() {
    KilnQueriesApi q{};
    q.header = {sizeof(KilnQueriesApi), KILN_QUERIES_VERSION};
    q.ray_voxels_by = &fake_ray_voxels_by;
    q.placement_origins_by = &fake_placement_origins_by;
    q.placement_volume_by = &fake_placement_volume_by;
    return q;
}
const KilnQueriesApi fake_queries = make_queries_api();

bool KILN_CALL fake_on_tick() { return true; }
KilnResult KILN_CALL fake_tick_info(KilnTickInfo* out) {
    out->world_kind = KILN_WORLD_SERVER;
    out->step = fake_step;
    out->clock = 4170;
    return KILN_OK;
}
const void* KILN_CALL fake_service(KilnStr name, uint32_t) {
    const std::string_view id(name.ptr, name.len);
    if (id == KILN_TYPES_SERVICE) return &fake_types;
    if (id == KILN_RIDER_FALL_SERVICE) return &fake_fall;
    if (id == KILN_RIDER_REALM_SERVICE) return &fake_realm;
    if (id == KILN_QUERIES_SERVICE) return &fake_queries;
    if (id == kRiderRecoveryTeleportService) return &fake_stock;
    return nullptr;
}
KilnApi make_api() {
    KilnApi a{};
    a.size = sizeof a;
    a.on_tick_thread = &fake_on_tick;
    a.tick_info = &fake_tick_info;
    a.service = &fake_service;
    return a;
}
const KilnApi fake_api = make_api();

std::array<uint8_t, 32> fake_cfg{};
std::array<uint8_t, 56> fake_xform{};
std::array<uint8_t, 84> fake_move{};
uint64_t fake_actor_state = 1u;  // Grounded

void setup_rider_components() {
    fake_cfg = {};
    std::memcpy(fake_cfg.data() + 0, &fake_rider_width, sizeof(float));
    std::memcpy(fake_cfg.data() + 4, &fake_rider_height, sizeof(float));
    fake_xform = {};
    const float one[3]{1.f, 1.f, 1.f};
    std::memcpy(fake_xform.data() + 0, one, sizeof one);
    fake_move = {};
    fake_move[0] = 1;           // isWorldColliderReady
    fake_move[1] = 1;           // isEnabled
    fake_move[4 + 64] = 1;      // results.m_isSet
    fake_move[4 + 0] = 1;       // hasGroundCollision
    fake_move[4 + 1] = 1;       // isGroundWalkable
    const float dist = 0.0f;
    std::memcpy(fake_move.data() + 4 + 4, &dist, sizeof(float));
    fake_actor_state = 1u;      // Grounded, not Dead
}

int64_t m_fixed(double m) { return static_cast<int64_t>(std::llround(m * 4294967296.0)); }

}  // namespace

namespace kw {
namespace rider_fall {
bool current(KilnHandle h, const KilnAttachmentKey&, uint64_t step) {
    return fake_protected && h == 9 && step == fake_step;
}
}  // namespace rider_fall
const KilnApi* g_api = &fake_api;
KilnOwner g_owner = 7;
Layout L{};
Features F{};
void logf(int, const char*, ...) {}
bool seh_copy(void* out, const void* source, size_t size) {
    std::memcpy(out, source, size);
    return true;
}
uint32_t KILN_CALL in_program() { return 0; }
uint64_t KILN_CALL game_world_session(uint32_t) { return 11; }
KilnEntity fake_gone = 0;  // a body that no longer exists
std::map<KilnEntity, std::array<uint32_t, 11>> fake_hangs;  // EntityAttachment: what hangs on what
KilnResult core_entity_open(uint64_t, KilnEntity entity, KilnObjectRef* out) {
    if (fake_gone && entity == fake_gone) return KILN_ERR_NOT_FOUND;
    out->generation = entity == unenrolled_pad ? 0 : 3;
    return KILN_OK;
}
namespace airborne {
std::set<std::pair<KilnEntity, uint32_t>> flying;  // (body, incarnation) the flight controller last said is in the air
bool in_air(KilnEntity body, uint32_t incarnation) { return flying.contains({body, incarnation}); }
}  // namespace airborne
bool core_entity_live(const KilnObjectRef&) { return true; }
const void* template_component(KilnEntity, uint32_t kind, uint32_t* out_size) {
    if (kind == 0x82255e68u) {
        if (out_size) *out_size = static_cast<uint32_t>(fake_cfg.size());
        return fake_cfg.data();
    }
    return nullptr;
}
const void* component(KilnEntity entity, uint32_t kind, uint32_t* out_size) {
    if (kind == 0x73d5ab7du) {
        const auto at = fake_hangs.find(entity);
        if (at == fake_hangs.end()) return nullptr;
        if (out_size) *out_size = sizeof at->second;
        return &at->second;
    }
    if (kind == 0x027ac564u) {
        if (out_size) *out_size = static_cast<uint32_t>(fake_xform.size());
        return fake_xform.data();
    }
    if (kind == 0x0499889eu) {
        if (out_size) *out_size = static_cast<uint32_t>(fake_move.size());
        return fake_move.data();
    }
    if (kind == 0x009e8b34u) {
        if (out_size) *out_size = sizeof(fake_actor_state);
        return &fake_actor_state;
    }
    return nullptr;
}
std::map<KilnEntity, KilnVec3> fake_at;  // bodies that aren't where the rider is
KilnResult position(KilnEntity entity, KilnVec3* out) {
    if (const auto at = fake_at.find(entity); at != fake_at.end()) return *out = at->second, KILN_OK;
    for (uint32_t i = 0; i < fake_pad_count; ++i) {
        if (entity == fake_pad_entities[i]) {
            *out = fake_pad_pos[i];
            return KILN_OK;
        }
    }
    *out = fake_rider_pos;
    return KILN_OK;
}
KilnResult find(uint32_t, KilnEntity* out, uint32_t cap, uint32_t* out_count, uint32_t) {
    const uint32_t n = std::min(fake_pad_count, cap);
    for (uint32_t i = 0; i < n; ++i) out[i] = fake_pad_entities[i];
    if (out_count) *out_count = fake_pad_count;
    return KILN_OK;
}
}  // namespace kw

static void control3_landing_regressions() {
    kw::F.dead = true;
    kw::L.actor_state = 0;
    setup_rider_components();
    const KilnAttachmentKey rider{16, 3, 11, 12};

    // Regression 1 (control3 Move 2): Escape directly above the rider's current column.
    // Rider stands at y=902.494 with height=1.95 (self top = 904.494). Escape candidate 15 at feet=904.571
    // clears overlaps(body, self), yet its 0.18 m support slab [904.391, 904.566] reaches down into the rider's own
    // head. slab_support() must refuse it as SelfOverlap instead of querying the unexcluded collider volume and
    // mistaking the rider's own head for prop support.
    {
        fake_rider_pos = {3037.362, 902.494, 1569.300};
        fake_collider_hit = true;
        fake_volume_calls = 0;
        Candidate c{};
        c.rider = rider;
        c.route = kw::recover::Destination::Escape;
        c.feet[0] = m_fixed(3037.362);
        c.feet[1] = m_fixed(904.571);
        c.feet[2] = m_fixed(1569.300);
        const char* why = "";
        const auto v = slab_support(c, &why);
        assert(v == Verdict::Unresolved && std::string_view(why) == "SelfOverlap");
        assert(!c.prop_support && fake_volume_calls == 0);

        // Once the slab clears the rider's head (or is laterally offset 1.6 m away), genuine prop support works.
        c.feet[1] = m_fixed(904.696);  // slab bottom 904.516 > self top 904.494
        assert(slab_support(c, &why) == Verdict::Clear && c.prop_support && fake_volume_calls == 1);

        c.prop_support = false;
        c.feet[0] = m_fixed(3037.362 + 1.6);
        c.feet[1] = m_fixed(904.571);
        assert(slab_support(c, &why) == Verdict::Clear && c.prop_support && fake_volume_calls == 2);
    }

    // Regression 2 (control3 Move 1): Native verification on ground straddling a 0.5 m voxel-cell boundary.
    // Terrain surface sits at y=902.501 (partly filling cell 1805 [902.5, 903.0)); the settled capsule rests at
    // here.y=902.494 (6 mm below 902.500). verify() must start its voxel check above here.y + kSupportHeightSpread
    // (cell 1806, >= 903.002) instead of cell 1805, while still blocking when a solid voxel sits at torso height.
    {
        fake_rider_pos = {3037.362, 902.494, 1569.300};
        fake_collider_hit = false;
        fake_uncertain_below_y = 903.0;
        fake_solid_torso = false;
        Candidate target{};
        target.rider = rider;
        target.route = kw::recover::Destination::Nearby;
        target.feet[0] = m_fixed(3037.362);
        target.feet[1] = m_fixed(902.571);
        target.feet[2] = m_fixed(1569.300);
        const char* why = "";
        Probe p{};
        const auto v = verify(rider, &target, &why, &p);
        assert(v == Verdict::Clear && p.volume_checked && fake_last_vol_low_y > 903.0);

        // A solid voxel at torso height still blocks native verification.
        fake_solid_torso = true;
        assert(verify(rider, &target, &why, &p) == Verdict::Blocked && std::string_view(why) == "VoxelInBody");
        fake_solid_torso = false;

        // Settled voxel box clears walkable sloped surface cells snapped outward by 0.5 m across the footprint
        // while keeping the upper torso and head checked (at least kVoxelMinimum tall).
        RiderLandingProofRequest b{}, c{};
        assert(envelope({0, 902.25, 0}, 0.55, 1.82, &b) && settled_voxel_box(b, 902.25, &c));
        assert(std::abs((c.center.y - c.half_extents.y) - (voxel_floor(902.25 + settled_surface_margin(b)))) < 1e-9);
        assert((c.center.y + c.half_extents.y) - (c.center.y - c.half_extents.y) >= kVoxelMinimum);
        assert(envelope({0, 902.40, 0}, 0.55, 1.82, &b) && settled_voxel_box(b, 902.40, &c));
        assert(c.center.y - c.half_extents.y > 903.0);
        assert(envelope({0, 905.0, 0}, 1.00, 1.95, &b) && settled_voxel_box(b, 905.0, &c));
        assert(c.center.y - c.half_extents.y > 906.0);
        assert((c.center.y + c.half_extents.y) - (c.center.y - c.half_extents.y) >= kVoxelMinimum);

        // Sweep across an entire 0.5 m elevation cycle for wide, standard, and short valid envelopes:
        // settled_voxel_box() must never fail due to missing kVoxelFloorGap headroom, and must always keep
        // at least kVoxelMinimum covering the upper torso/head (rejecting buried riders).
        for (const auto& dim : std::array<std::array<double, 2>, 5>{{
                 {0.55, 0.80}, {0.55, 1.00}, {0.55, 1.82}, {1.00, 1.95}, {1.50, 1.95},
             }}) {
            for (int step = 0; step <= 1000; ++step) {
                const double y = 905.0 + 0.0005 * step;
                assert(envelope({0, y, 0}, dim[0], dim[1], &b));
                assert(settled_voxel_box(b, y, &c));
                const double low = c.center.y - c.half_extents.y;
                const double high = c.center.y + c.half_extents.y;
                assert(high - low >= kVoxelMinimum - 1e-12);
                assert(high > y + dim[1] && low < high);
            }
        }
    }

    // Regression 3 (27235125 M1 dismount + review F1/F2/F4): a large mount (SnowSabertooth_Tamed) has a conservative
    // collider reach of ~3.0 m (Wolf ~2.0 m), so +/-1.6 m nearby candidates all hit ColliderInBody. Nearby searches
    // concentric rings up to 4.0 m; route_matches enforces a Euclidean horizontal radius kNearbyReach (4.25 m), not an
    // L-infinity box; and Nearby requires a clear horizontal voxel LOS ray from (at.x, at.y + 0.5, at.z) to
    // (feet.x, feet.y + 1.0, feet.z) so riders cannot teleport through solid walls.
    {
        bool has_outer = false;
        for (const auto& d : nearby_offsets)
            if (std::hypot(d[0], d[1]) >= 3.5) has_outer = true;
        assert(has_outer);

        fake_rider_pos = {3030.0, 904.6, 1553.0};
        fake_collider_hit = false;
        fake_ground_hit = true;
        fake_ground_y = 902.6;
        fake_uncertain_below_y = 903.0;
        fake_solid_torso = false;
        fake_los_wall = false;
        fake_los_fail_reason = nullptr;
        fake_los_rays = 0;

        auto nearby_at = [&](double dx, double dz) {
            Candidate c{};
            c.rider = rider;
            c.route = kw::recover::Destination::Nearby;
            c.feet[0] = m_fixed(3030.0 + dx);
            c.feet[1] = m_fixed(902.67);
            c.feet[2] = m_fixed(1553.0 + dz);
            return c;
        };

        const char* why = "";
        // Outer ring 4.0 m and exact Euclidean boundary 4.25 m on +X, +Z, -Z are accepted; 4.26 m is rejected.
        Candidate outer = nearby_at(4.0, 0.0);
        assert(check(outer, &why) == Verdict::Clear);
        assert(fake_los_rays == 1);
        assert(std::abs(fake_last_los_from.x - 3030.0) < 1e-6 &&
               std::abs(fake_last_los_from.y - (904.6 + 0.5)) < 1e-6 &&
               std::abs(fake_last_los_from.z - 1553.0) < 1e-6);
        assert(std::abs(fake_last_los_to.x - 3034.0) < 1e-6 &&
               std::abs(fake_last_los_to.y - (902.67 + 1.0)) < 1e-6 &&
               std::abs(fake_last_los_to.z - 1553.0) < 1e-6);

        Candidate exact_x = nearby_at(4.25, 0.0);
        assert(check(exact_x, &why) == Verdict::Clear);
        Candidate over_x = nearby_at(4.26, 0.0);
        assert(check(over_x, &why) == Verdict::Blocked && std::string_view(why) == "RouteChanged");

        Candidate exact_z_pos = nearby_at(0.0, 4.25);
        assert(check(exact_z_pos, &why) == Verdict::Clear);
        Candidate exact_z_neg = nearby_at(0.0, -4.25);
        assert(check(exact_z_neg, &why) == Verdict::Clear);
        Candidate over_z = nearby_at(0.0, 4.26);
        assert(check(over_z, &why) == Verdict::Blocked && std::string_view(why) == "RouteChanged");

        // F2: Euclidean horizontal radius rejects diagonal (3.1, 3.1) (hypot = 4.384 > 4.25) that L-infinity accepted.
        Candidate diag_over = nearby_at(3.1, 3.1);
        assert(check(diag_over, &why) == Verdict::Blocked && std::string_view(why) == "RouteChanged");
        Candidate diag_ok = nearby_at(3.0, 3.0);  // hypot = 4.2426 <= 4.25
        assert(check(diag_ok, &why) == Verdict::Clear);

        // F1: solid voxel wall between rider and Nearby destination refuses with PathBlocked.
        fake_los_wall = true;
        Candidate behind_wall = nearby_at(4.0, 0.0);
        assert(check(behind_wall, &why) == Verdict::Blocked && std::string_view(why) == "PathBlocked");
        fake_los_wall = false;

        // F1: LOS ray budget refusal returns Pending (RayBudget); other error returns Unresolved.
        fake_los_fail_reason = "BudgetExceeded";
        Candidate los_budget = nearby_at(4.0, 0.0);
        assert(check(los_budget, &why) == Verdict::Pending && std::string_view(why) == "RayBudget");
        fake_los_fail_reason = "FrameBudget";
        assert(check(los_budget, &why) == Verdict::Pending && std::string_view(why) == "RayBudget");
        fake_los_fail_reason = "OutOfGrid";
        assert(check(los_budget, &why) == Verdict::Unresolved && std::string_view(why) == "RayUnresolved");
        fake_los_fail_reason = nullptr;

        // F1: direct line_of_sight() helper counts horizontal and sloped rays separately from vertical ones.
        fake_los_rays = 0;
        assert(line_of_sight(rider, fake_rider_pos, {3030.0, 902.67, 1553.0}, &why) == Verdict::Clear);
        assert(fake_los_rays == 0);  // vertical ray is handled by the fixture's ground model
        assert(line_of_sight(rider, fake_rider_pos, {3034.0, 902.67, 1553.0}, &why) == Verdict::Clear);
        assert(fake_los_rays == 1);
        fake_los_wall = true;
        assert(line_of_sight(rider, fake_rider_pos, {3034.0, 902.67, 1553.0}, &why) == Verdict::Blocked &&
               std::string_view(why) == "PathBlocked");
        fake_los_wall = false;
        fake_los_fail_reason = "FrameBudget";
        assert(line_of_sight(rider, fake_rider_pos, {3034.0, 902.67, 1553.0}, &why) == Verdict::Pending &&
               std::string_view(why) == "RayBudget");
        fake_los_fail_reason = nullptr;

        fake_ground_hit = false;
    }

    // Regression 4 (dev33-session-a War Horse hillside dismount): 1_Player (width=1.00, height=1.95) on War Horse
    // (SaddleOffset.y=1.56) over a normal ~19.2 deg Springlands hillside (dy/dx=+0.27, dy/dz=-0.22).
    // Candidate 1 ({0,0}) rejects SelfOverlap; off-column ring candidates must pass check() (not NoSupport or
    // VoxelVolumeUnverified), post-move verify() must clear snapped uphill surface voxel cells, and steep >= 45 deg
    // slopes (both cardinal and diagonal) must still reject NoSupport.
    {
        fake_rider_width = 1.00f;
        fake_rider_height = 1.95f;
        setup_rider_components();

        const double ref_x = 3628.155, ref_y = 828.887, ref_z = 1554.521;
        fake_rider_pos = {ref_x, ref_y + 1.56, ref_z};
        fake_collider_hit = false;
        fake_ground_hit = true;
        fake_ground_y = ref_y;
        fake_ground_gx = 0.27;
        fake_ground_gz = -0.22;
        fake_ground_ref_x = ref_x;
        fake_ground_ref_z = ref_z;
        fake_uncertain_below_y = 0.0;
        fake_solid_torso = false;
        fake_los_wall = false;
        fake_los_fail_reason = nullptr;

        auto slope_candidate = [&](double dx, double dz) {
            const double cx = ref_x + dx, cz = ref_z + dz;
            const double gy = ref_y + fake_ground_gx * dx + fake_ground_gz * dz;
            Candidate c{};
            c.rider = rider;
            c.route = kw::recover::Destination::Nearby;
            c.feet[0] = m_fixed(cx);
            c.feet[1] = m_fixed(gy + kGroundGap);
            c.feet[2] = m_fixed(cz);
            return c;
        };

        const char* why = "";
        Candidate own_col = slope_candidate(0.0, 0.0);
        assert(check(own_col, &why) == Verdict::Unresolved && std::string_view(why) == "SelfOverlap");

        for (const auto& d : std::array<std::array<double, 2>, 4>{{{2.8, 0.0}, {-2.8, 0.0}, {0.0, 2.8}, {0.0, -2.8}}}) {
            Candidate ring = slope_candidate(d[0], d[1]);
            const auto v = check(ring, &why);
            assert(v == Verdict::Clear);
        }

        // Standing/settling on that exact hillside (live position from enshrouded_server.log) clears verify().
        fake_rider_pos = {3627.832, 828.625, 1555.224};
        Probe p{};
        assert(verify(rider, nullptr, &why, &p) == Verdict::Clear && p.volume_checked);
        // Verify the settled voxel box truly covers upper torso/head (>= kVoxelMinimum tall inside the body top).
        assert(fake_last_vol_high_y - fake_last_vol_low_y >= kVoxelMinimum - 1e-9);
        assert(fake_last_vol_low_y < fake_rider_pos.y + fake_rider_height);
        // Solid voxel at upper torso/head (buried rider / wall) still blocks verify().
        fake_solid_torso = true;
        assert(verify(rider, nullptr, &why, &p) == Verdict::Blocked && std::string_view(why) == "VoxelInBody");
        fake_solid_torso = false;

        // Steep unwalkable slopes (>= 45 deg, cardinal and diagonal) are still rejected with NoSupport.
        fake_rider_pos = {ref_x, ref_y + 1.56, ref_z};
        fake_ground_gx = 1.00;
        fake_ground_gz = 0.0;
        Candidate steep_cardinal = slope_candidate(0.0, 2.8);
        assert(check(steep_cardinal, &why) == Verdict::Blocked && std::string_view(why) == "NoSupport");

        fake_ground_gx = 0.72;
        fake_ground_gz = 0.72;  // hypot = 1.018 (> 45 deg)
        Candidate steep_diag = slope_candidate(2.8, -2.8);
        assert(check(steep_diag, &why) == Verdict::Blocked && std::string_view(why) == "NoSupport");

        // Reset fake state.
        fake_ground_hit = false;
        fake_ground_gx = 0.0;
        fake_ground_gz = 0.0;
        fake_rider_width = 0.55f;
        fake_rider_height = 1.95f;
        setup_rider_components();
    }

    // A prop can disappear after submission. Only current support may authorize the stock worker.
    {
        fake_rider_pos = {100, 50, 100};
        fake_collider_hit = fake_ground_hit = fake_solid_torso = false;
        fake_uncertain_below_y = 0;
        Candidate c{};
        c.rider = rider;
        c.route = kw::recover::Destination::Escape;
        c.base[0] = c.feet[0] = m_fixed(103);
        c.base[1] = m_fixed(49);
        c.feet[1] = m_fixed(50);
        c.base[2] = c.feet[2] = m_fixed(100);
        const char* why = "";
        assert(check(c, &why) == Verdict::Clear && !c.voxel_support);
        ++fake_step;
        fake_collider_hit = true;
        assert(slab_support(c, &why) == Verdict::Clear && c.prop_support);
        uint64_t ticket = 0;
        const auto done = [](const KilnTeleportResult*, void*) {};
        assert(move(c, 9, done, nullptr, &ticket) == KILN_OK && ticket);
        fake_collider_hit = false;
        ++fake_step;
        assert(!submitted.revalidate(&submitted, fake_step));
        assert(!submitted.current(&submitted, fake_step));
        stop();
        assert(slab_support(c, &why) != Verdict::Clear && !c.prop_support);

        // A new wall or a drifting rider invalidates the old escape column. A failed check erases its proof.
        fake_ground_hit = true;
        fake_ground_y = 49.93;
        assert(check(c, &why) == Verdict::Clear && c.voxel_support);
        fake_los_wall = true;
        assert(check(c, &why) == Verdict::Blocked && std::string_view(why) == "PathBlocked");
        assert(!c.step && move(c, 9, done, nullptr, &ticket) == KILN_ERR_UNAVAILABLE && !ticket);
        fake_los_wall = false;
        fake_rider_pos.x = 90;
        assert(check(c, &why) == Verdict::Blocked && std::string_view(why) == "RouteChanged");
        fake_rider_pos = {100, 50, 100};
        assert(check(c, &why) == Verdict::Clear && move(c, 9, done, nullptr, &ticket) == KILN_OK);
        ++fake_step;
        fake_los_wall = true;
        assert(!submitted.revalidate(&submitted, fake_step) && !submitted.current(&submitted, fake_step));
        assert(std::string_view(last_refusal()) == "PathBlocked");
        stop();
        fake_los_wall = false;
        // Teleport Pre runs before fall Pre. A later failed reset or release revokes this very step's move.
        assert(check(c, &why) == Verdict::Clear && move(c, 9, done, nullptr, &ticket) == KILN_OK);
        ++fake_step;
        assert(submitted.revalidate(&submitted, fake_step));
        assert(submitted.current(&submitted, fake_step));
        fake_protected = false;
        assert(!submitted.current(&submitted, fake_step));
        fake_protected = true;
        assert(!submitted.revalidate(&submitted, fake_step + 1));
        assert(!submitted.current(&submitted, fake_step));
        stop();

        // A same-column segment still needs a path through the intervening floor.
        fake_ground_y = 49;
        assert(line_of_sight(rider, fake_rider_pos, {100, 47, 100}, &why) == Verdict::Blocked);
        fake_ground_hit = false;
        // A supplement to the ordinary spheroid bit can report another player overlapping the capsule.
        fake_move[4 + 8] = 1;
        assert(verify(rider, nullptr, &why) == Verdict::Blocked);
        setup_rider_components();
    }

    // Regression 5 (safety bounds): non-finite rider position, non-finite ground_distance, and unusable closer spawn pad.
    {
        const double nan = std::numeric_limits<double>::quiet_NaN();
        RiderLandingProofRequest bad_env{};
        assert(!envelope({nan, 905.0, 0.0}, 0.55, 1.82, &bad_env));
        assert(!envelope({0.0, nan, 0.0}, 0.55, 1.82, &bad_env));
        assert(!envelope({0.0, 905.0, nan}, 0.55, 1.82, &bad_env));

        const char* why = "";
        assert(line_of_sight(rider, {nan, 905.0, 0.0}, {1.0, 905.0, 0.0}, &why) == Verdict::Unresolved);

        // Non-finite ground_distance must never bypass the penetration check in verify().
        fake_rider_pos = {3037.362, 902.494, 1569.300};
        fake_collider_hit = false;
        fake_uncertain_below_y = 903.0;
        fake_solid_torso = false;
        setup_rider_components();
        const float nan_f = std::numeric_limits<float>::quiet_NaN();
        std::memcpy(fake_move.data() + 4 + 4, &nan_f, sizeof(float));
        Probe p{};
        assert(verify(rider, nullptr, &why, &p) == Verdict::Blocked);
        setup_rider_components();

        // Non-finite rider position must fail closed in verify(), even with a target candidate.
        Candidate target{};
        target.rider = rider;
        target.route = kw::recover::Destination::Nearby;
        target.feet[0] = m_fixed(3037.362);
        target.feet[1] = m_fixed(902.571);
        target.feet[2] = m_fixed(1569.300);
        fake_rider_pos = {nan, 902.494, 1569.300};
        assert(verify(rider, &target, &why, &p) != Verdict::Clear);
        fake_rider_pos = {3037.362, 902.494, 1569.300};

        // pad_near() skips an unusable closer spawn pad and selects the nearest valid pad.
        fake_pad_count = 2;
        fake_pad_entities[0] = 500;
        fake_pad_pos[0] = {3038.0, 902.5, 1569.3};  // closer, invalid pad_target
        fake_pad_valid[0] = false;
        fake_pad_entities[1] = 501;
        fake_pad_pos[1] = {3087.0, 902.5, 1569.3};  // 50 m away, valid pad_target
        fake_pad_valid[1] = true;
        fake_pad_targets[1][0] = m_fixed(3087.0);
        fake_pad_targets[1][1] = m_fixed(902.6);
        fake_pad_targets[1][2] = m_fixed(1569.3);
        Candidate pad{};
        assert(!pad_near(rider, &pad, &why)); // a forced exit must never send the rider to a distant spawn
        fake_pad_pos[1].x = 3040.0;
        assert(!pad_near(rider, &pad, &why)); // check the stock offset too
        fake_pad_targets[1][0] = m_fixed(3040.0);
        assert(pad_near(rider, &pad, &why) && pad.pad.entity == 501 && pad.feet[0] == fake_pad_targets[1][0]);
        fake_los_wall = true;
        assert(check(pad, &why) == Verdict::Blocked && std::string_view(why) == "PathBlocked");
        fake_los_wall = false;
        fake_rider_pos.x -= 10;
        assert(check(pad, &why) == Verdict::Blocked && std::string_view(why) == "RouteChanged");
        fake_rider_pos.x += 10;
        unenrolled_pad = 501;
        assert(!pad_near(rider, &pad, &why)); // a readable pad without an incarnation cannot prove identity
        unenrolled_pad = 0;
        fake_pad_targets[1][0] = m_fixed(5038.0);
        assert(!pad_near(rider, &pad, &why)); // pad anchor in range, actual target out of range
        fake_pad_count = 0;
    }

    std::puts("PASS landing regressions: self-head slab, 0.5 m surface boundary, mount rings, Euclidean reach, Nearby voxel LOS, and sloped hillside");
}

static bool near(double a, double b) { return std::abs(a - b) < 1e-9; }

// The creature a rider got off (0.2.0-dev.33.28): its body never counts, ground on it is none while it flies, and one look at the
// rider's own body box says whether it is inside something.
static void left_creature_and_body_look() {
    kw::F.dead = true;
    kw::L.actor_state = 0;
    setup_rider_components();
    const KilnAttachmentKey rider{16, 3, 11, 12};
    const KilnAttachmentKey creature{900, 3, 11, 0};
    KilnAttachmentKey later = creature;
    later.generation = 2;  // not the generation the ID has now: another creature's body counts like any other
    fake_rider_pos = {3037.362, 902.494, 1569.300};
    fake_collider_hit = false;
    fake_ground_hit = false;
    fake_solid_torso = false;
    fake_uncertain_below_y = 903.0;
    const char* why = "";
    Probe p{};
    const std::vector<KilnEntity> only_creature{900}, none{}, both{16, 900}, only_rider{16};

    assert(verify(rider, nullptr, &why, &p) == Verdict::Clear);
    fake_origin_body = 900;
    assert(verify(rider, nullptr, &why, &p) == Verdict::Blocked && std::string_view(why) == "EntityOriginInBody");
    assert(verify(rider, nullptr, &why, &p, {creature, false}) == Verdict::Clear && fake_origin_excluded == only_creature);
    fake_origin_body = 901;
    assert(verify(rider, nullptr, &why, &p, {creature, false}) == Verdict::Blocked);
    fake_origin_body = 900;
    assert(verify(rider, nullptr, &why, &p, {later, false}) == Verdict::Blocked && fake_origin_excluded == none);
    // A build that refuses exclusions is asked without them: the body counts again, as before.
    fake_exclusions_refused = true;
    fake_origin_calls = 0;
    assert(verify(rider, nullptr, &why, &p, {creature, false}) == Verdict::Blocked && fake_origin_calls == 2);
    fake_origin_body = 0;
    assert(verify(rider, nullptr, &why, &p, {creature, false}) == Verdict::Clear);
    fake_exclusions_refused = false;

    // Ground contact on a creature: ground on a standing one, none on one in the air, whether the rider left it or fell
    // onto it.
    const auto on = [&](uint32_t entity) { std::memcpy(fake_move.data() + 4 + 12, &entity, sizeof entity); };
    const auto ground = [&](const Left& left) {
        const auto v = verify(rider, nullptr, &why, &p, left);
        assert(v == Verdict::Clear || (v == Verdict::Pending && std::string_view(why) == "OnAFlyingCreature"));
        assert(grounded(rider, left) == (v == Verdict::Clear));
        return v == Verdict::Clear;
    };
    on(900);
    assert(ground({creature, false}) && ground({}));
    assert(ground({creature, true}));  // it was in the air as the rider got off, and has landed since
    kw::airborne::flying = {{900, 3}};
    assert(!ground({creature, true}) && !ground({creature, false}) && !ground({}));
    kw::airborne::flying = {{900, 2}};
    assert(ground({creature, true}));  // an earlier body with this ID was the one in the air
    kw::airborne::flying = {{901, 3}};
    assert(ground({creature, true}));
    on(901);
    assert(!ground({creature, true}) && !ground({}));  // another flyer, below the one they left
    // The body is gone, its contact is still in the results: what it was when the rider got off decides.
    kw::airborne::flying.clear();
    kw::fake_gone = 900;
    on(900);
    assert(!ground({creature, true}) && ground({creature, false}));
    on(901);
    assert(ground({creature, true}));
    // A prop that hangs on a creature is what the creature is, over one more prop too.
    kw::fake_hangs[910] = {911};
    kw::fake_hangs[911] = {900};
    on(910);
    assert(!ground({creature, true}) && ground({creature, false}));  // still gone, the props are left
    kw::fake_gone = 0;
    assert(ground({creature, true}));
    kw::airborne::flying = {{900, 3}};
    assert(!ground({creature, true}) && !ground({}));
    kw::fake_hangs[911] = {910};  // a ring ends
    assert(ground({}));
    kw::fake_hangs.clear();
    kw::airborne::flying.clear();
    on(0);

    // The game's Grounded flag without ground contact ends no fall; without movement results the flag stands.
    setup_rider_components();
    assert(grounded(rider));
    fake_move[4 + 0] = 0;  // no ground collision
    assert(!grounded(rider) && grounded_flag(rider));  // the flag alone: an end as in 0.2.0-dev.33.27
    fake_move[4 + 64] = 0;  // no results at all
    assert(grounded(rider));
    fake_actor_state = 0;
    assert(!grounded(rider));
    fake_actor_state = uint64_t{1} << 43;  // floating on water
    assert(grounded(rider) && !grounded_flag(rider));
    fake_actor_state |= uint64_t{1} << 7 | uint64_t{1};  // dead
    assert(!grounded(rider) && !grounded_flag(rider));
    setup_rider_components();

    // The look: neither the rider's own colliders nor the creature's count; only a positive contact is "stuck".
    using kw::recover::Body;
    fake_uncertain_below_y = 0.0;
    assert(clear_body(rider, {creature, true}, nullptr, 0, &why) == Body::Clear && fake_volume_excluded == both);
    assert(fake_last_vol_low_y > fake_rider_pos.y);  // from just above the feet
    assert(clear_body(rider, {later, true}, nullptr, 0, &why) == Body::Clear && fake_volume_excluded == only_rider);
    fake_collider_hit = true;
    assert(clear_body(rider, {creature, true}, nullptr, 0, &why) == Body::Stuck);
    fake_collider_hit = false;
    fake_solid_torso = true;
    assert(clear_body(rider, {creature, true}, nullptr, 0, &why) == Body::Stuck);
    fake_solid_torso = false;
    fake_uncertain_below_y = 1000.0;
    assert(clear_body(rider, {creature, true}, nullptr, 0, &why) == Body::Unknown);
    fake_uncertain_below_y = 0.0;
    // The step's one query is gone, or ran out of its time: no answer, and not the rider's fault.
    for (const char* spent : {"BudgetExceeded", "FrameBudget", "VoxelVolumeBudget"}) {
        fake_volume_refusal = spent;
        assert(clear_body(rider, {creature, true}, nullptr, 0, &why) == Body::Busy);
    }
    fake_volume_refusal = "EntityLifetimeUnverified";
    assert(clear_body(rider, {creature, true}, nullptr, 0, &why) == Body::Unknown);
    fake_volume_refusal = nullptr;
    // Riders who left the same creature don't count either: those who are still there, and as many as the query takes.
    std::vector<KilnAttachmentKey> others;
    for (uint32_t i = 0; i < 9; ++i) others.push_back({17 + i, 3, 11, 100 + i});
    others[1].generation = 2;  // left the game; its ID is somebody else's now
    assert(clear_body(rider, {creature, true}, others.data(), 3, &why) == Body::Clear);
    assert(fake_volume_excluded == (std::vector<KilnEntity>{16, 900, 17, 19}));
    assert(clear_body(rider, {creature, true}, others.data(), 9, &why) == Body::Clear);
    assert(fake_volume_excluded == (std::vector<KilnEntity>{16, 900, 17, 19, 20, 21, 22, 23, 24}));

    // Let go under a creature that is upside down just above the ground, 1.5 m deep in it: the ways out start at the
    // creature's feet, also in the final check before the move. From the rider's own feet there is none.
    fake_rider_pos = {100, 48.5, 100};
    kw::fake_at[900] = {100.5, 50.5, 100};
    fake_ground_hit = true;
    fake_ground_y = 50;
    fake_uncertain_below_y = 0;
    KilnVec3 start{};
    assert(free_start(rider, {creature, true}, &start) && start.x == 100.5 && start.y == 50.5 && start.z == 100);
    Candidate out{};
    out.rider = rider;
    out.feet[0] = m_fixed(103), out.feet[1] = m_fixed(50.07), out.feet[2] = m_fixed(100);
    assert(check(out, &why) == Verdict::Blocked && std::string_view(why) == "RouteChanged");
    out.has_start = true;
    out.start = start;
    assert(check(out, &why) == Verdict::Clear && out.voxel_support);
    assert(near(fake_last_los_from.x, 100.5) && near(fake_last_los_from.y, 51) && near(fake_last_los_from.z, 100));
    uint64_t ticket = 0;
    assert(move(out, 9, [](const KilnTeleportResult*, void*) {}, nullptr, &ticket) == KILN_OK && ticket);
    ++fake_step;
    assert(submitted.revalidate(&submitted, fake_step) && submitted.current(&submitted, fake_step));
    stop();
    // No such start: the rider sits above it, it is far away by now, gone, or its ID is another creature's.
    kw::fake_at[900].y = 48.5;
    assert(!free_start(rider, {creature, true}, &start));
    kw::fake_at[900] = {100, 58.6, 100};
    assert(!free_start(rider, {creature, true}, &start));
    kw::fake_at[900].y = 50.5;
    assert(!free_start(rider, {later, true}, &start) && !free_start(rider, {}, &start));
    kw::fake_gone = 900;
    assert(!free_start(rider, {creature, true}, &start));
    kw::fake_gone = 0;
    kw::fake_at.clear();
    fake_rider_pos = {3037.362, 902.494, 1569.300};
    fake_ground_hit = false;
    fake_ground_y = 902.6;
    fake_uncertain_below_y = 903.0;
    fake_origin_body = 0;
    std::puts("PASS the creature a rider left, ground contact on it, and the look at the rider's own body box");
}

int main() {
    const KilnVec3 feet{3704.2, 905.07, 1171};
    RiderLandingProofRequest proof{};
    assert(envelope(feet, 0.55, 1.82, &proof));
    assert(proof.center.y - proof.half_extents.y == feet.y);
    assert(!envelope(feet, 0.0, 1.82, &proof));
    assert(!envelope(feet, 0.55, 5.0, &proof));
    const auto standing = [&](const KilnVec3&, double, double* y) { *y = feet.y - 0.07; return true; };
    assert(support(feet, 0.4, standing));
    unsigned row = 0;
    assert(!support(feet, 0.4, [&](const KilnVec3& p, double bottom, double* y) {
        return ++row != 5 && standing(p, bottom, y);
    }));
    assert(!support(feet, 0.4, [&](const KilnVec3&, double, double* y) { *y = feet.y; return true; }));
    // A gentle walkable slope (~15.8 deg) passes support(); a steep cliff drop (> kMaxSupportSlope) is rejected.
    row = 0;
    assert(support(feet, 0.4, [&](const KilnVec3&, double, double* y) {
        *y = feet.y - (++row == 4 ? 0.23 : 0.07);
        return true;
    }));
    row = 0;
    assert(!support(feet, 0.4, [&](const KilnVec3&, double, double* y) {
        *y = feet.y - (++row == 4 ? 0.55 : 0.07);
        return true;
    }));
    double top = 0;
    assert(support(feet, 0.4, standing, &top) && top == feet.y - 0.07);

    // Non-planar steep hazards where opposite corners cancel in an averaged (gx, gz): steep ridges, pits/valleys,
    // 0.5 m building steps/drops/pillars, saddles, and corner overhangs must all be rejected by support().
    {
        const double cy = feet.y - kGroundGap;
        const auto from_corners = [&](double h0, double h1, double h2, double h3) {
            return [cy, h0, h1, h2, h3, idx = 0u](const KilnVec3&, double, double* y) mutable {
                const double ys[5]{cy, h0, h1, h2, h3};
                *y = ys[idx++];
                return true;
            };
        };
        // 1_Player footprint radius = 0.55 m: 0.50 m building drop/step/pit/pillar is 0.909 (> kMaxSupportSlope).
        assert(!support(feet, 0.55, from_corners(cy - 0.50, cy - 0.50, cy - 0.50, cy - 0.50)));  // steep ridge / pillar
        assert(!support(feet, 0.55, from_corners(cy + 0.50, cy + 0.50, cy + 0.50, cy + 0.50)));  // steep pit / overhang
        assert(!support(feet, 0.55, from_corners(cy, cy, cy - 0.50, cy - 0.50)));                // 2-corner cliff lip
        assert(!support(feet, 0.55, from_corners(cy, cy, cy + 0.50, cy + 0.50)));                // 2-corner wall/overhang
        assert(!support(feet, 0.55, from_corners(cy + 0.45, cy - 0.45, cy - 0.45, cy + 0.45)));  // steep saddle twist

        // Natural walkable hill crease (flat on -X, 30 deg uphill on +X) passes and extrapolates the true uphill slope.
        const double rise30 = 0.55 * 0.577;
        double crease_top = 0.0;
        assert(support(feet, 0.55, from_corners(cy, cy, cy + rise30, cy + rise30), &crease_top));
        assert(crease_top >= cy + rise30 + kVoxelCell * 0.577 - 1e-6);

        // Exact 35 deg diagonal slope passes at the kMaxSupportSlope boundary without 1-ULP corner-delta refusal.
        const double diag = kMaxSupportSlope / std::sqrt(2.0);
        const auto diag_plane = [&](const KilnVec3& from, double, double* y) {
            *y = cy + diag * (from.x - feet.x) + diag * (from.z - feet.z);
            return true;
        };
        double diag_top = 0.0;
        assert(support(feet, 0.55, diag_plane, &diag_top));
        assert(near(diag_top, cy + 0.55 * (2.0 * diag) + kVoxelCell * (2.0 * diag)));

        // Zero, tiny positive, negative, and non-finite radii are handled safely without blowing up *top.
        double zero_top = 0.0;
        assert(support(feet, 0.0, standing, &zero_top) && near(zero_top, cy));
        assert(!support(feet, 0.0, from_corners(cy, cy, cy, cy - 0.15)));
        assert(!support(feet, -0.1, from_corners(cy, cy, cy - 0.10, cy - 0.10)));
        assert(!support(feet, std::numeric_limits<double>::quiet_NaN(), standing));
        double tiny_top = 0.0;
        assert(support(feet, 0.01, from_corners(cy - 0.005, cy - 0.005, cy - 0.005, cy - 0.005), &tiny_top));
        assert(tiny_top - cy <= kVoxelCell * std::hypot(kMaxSupportSlope, kMaxSupportSlope) + 1e-6);
        assert(!support(feet, 0.01, from_corners(cy - 0.10, cy - 0.10, cy - 0.10, cy - 0.10)));
    }

    // The voxel volume starts on the first whole 0.5 m cell above the surface: the surface cell itself is always
    // partly filled, which the volume query can only report as uncertain.
    assert(voxel_floor(905.0) == 905.0 + kVoxelFloorGap);
    assert(voxel_floor(905.01) == 905.5 + kVoxelFloorGap);
    assert(voxel_floor(904.99) == 905.0 + kVoxelFloorGap);
    RiderLandingProofRequest voxels{}, mid{};
    // A surface on a cell boundary leaves the whole body above it.
    assert(voxel_box(proof, feet.y - 0.07, &voxels) && voxels.center.y == proof.center.y &&
           voxels.half_extents.y == proof.half_extents.y);
    // A surface inside a cell: the voxel box starts on the cell above.
    assert(envelope({feet.x, 905.27, feet.z}, 0.55, 1.82, &mid));
    assert(voxel_box(mid, 905.2, &voxels));
    assert(near(voxels.center.y + voxels.half_extents.y, mid.center.y + mid.half_extents.y));
    assert(near(voxels.center.y - voxels.half_extents.y, 905.5 + kVoxelFloorGap));
    assert(voxels.half_extents.x == mid.half_extents.x && voxels.half_extents.z == mid.half_extents.z);
    // In the air the whole body is checked.
    assert(voxel_box(proof, feet.y - 3.0, &voxels) && voxels.center.y == proof.center.y &&
           voxels.half_extents.y == proof.half_extents.y);
    // A floor too close to the top leaves no meaningful volume.
    assert(!voxel_box(proof, proof.center.y + proof.half_extents.y - 0.1, &voxels));

    // The integrated origin check cannot exclude the rider: a candidate that overlaps its current body is unproven.
    RiderLandingProofRequest here{}, aside{};
    assert(envelope({feet.x + 1.6, feet.y, feet.z}, 0.55, 1.82, &aside));
    assert(envelope({feet.x, feet.y + 1.2, feet.z}, 0.55, 1.82, &here));
    assert(overlaps(proof, here) && overlaps(here, proof));
    assert(!overlaps(proof, aside));
    RiderLandingProofRequest above{};
    assert(envelope({feet.x, feet.y + 1.9, feet.z}, 0.55, 1.82, &above) && !overlaps(proof, above));

    // After a move the rider's own origin sits at its feet: the origin box starts just above them.
    RiderLandingProofRequest upper{};
    assert(upper_box(proof, kOwnOriginGap, &upper));
    assert(near(upper.center.y - upper.half_extents.y, feet.y + kOwnOriginGap));
    assert(near(upper.center.y + upper.half_extents.y, proof.center.y + proof.half_extents.y));
    // Before a move the origin box reaches below the candidate's feet: a prop standing on the same ground has its
    // origin at the surface, under the feet. The rider's own origins (at its feet) must stay outside it.
    RiderLandingProofRequest reach{};
    assert(reach_box(proof, kGroundDepth, &reach));
    assert(near(reach.center.y - reach.half_extents.y, feet.y - kGroundDepth));
    assert(near(reach.center.y + reach.half_extents.y, proof.center.y + proof.half_extents.y));
    assert(near(reach.half_extents.x, proof.half_extents.x) && near(reach.half_extents.z, proof.half_extents.z));
    assert(!reach_box(proof, 0.0, &reach) && !reach_box(proof, -0.1, &reach));
    RiderLandingProofRequest own{};
    // An escape 2 m above the rider: its origins are well below the reach.
    own_origins({feet.x, feet.y - 2.0, feet.z}, proof.half_extents.x, &own);
    assert(near(own.center.y - own.half_extents.y, feet.y - 2.0 - kOwnOriginGap));
    assert(near(own.center.y + own.half_extents.y, feet.y - 2.0 + kOwnOriginGap));
    assert(!overlaps(reach, own));
    // 0.2 m above the rider, or the rider standing inside the candidate's height: unproven.
    own_origins({feet.x, feet.y - 0.2, feet.z}, proof.half_extents.x, &own);
    assert(overlaps(reach, own));
    own_origins({feet.x, feet.y + 1.5, feet.z}, proof.half_extents.x, &own);
    assert(overlaps(reach, own));
    own_origins({feet.x + 1.6, feet.y - 0.1, feet.z}, proof.half_extents.x, &own);
    assert(!overlaps(reach, own));
    // Escape heights: a fine grid. The support slab under the feet is deeper than one grid step, so a blocker top
    // anywhere in the range is in the slab of a grid height at most one step (plus the slab's top gap) above it.
    const auto heights = escape_heights();
    assert(heights.size() == 19 && near(heights.front(), 0.25) && near(heights.back(), 2.5));
    for (size_t i = 1; i < heights.size(); ++i) assert(near(heights[i] - heights[i - 1], kEscapeStep));
    assert(kSlabDepth - kSlabTop > kEscapeStep);
    for (double top = 0.30; top < 2.3; top += 0.01) {
        bool found = false;
        for (const double h : heights) {
            RiderLandingProofRequest slab{};
            support_slab({0, h, 0}, 0.5, &slab);
            assert(near(slab.half_extents.x, 0.5) && near(slab.half_extents.z, 0.5));
            if (slab.center.y - slab.half_extents.y <= top && top <= slab.center.y + slab.half_extents.y) {
                assert(h > top && h - top <= kEscapeStep + kSlabTop + 1e-9);
                found = true;
                break;
            }
        }
        assert(found);
    }
    // A candidate standing on a prop (an escape onto a table, a stock pad on its platform): the collider check starts
    // just above the feet, so the supporting top itself is not a contact; the slab under the feet proves support and
    // the native verification (ground above the feet) covers the gap.
    RiderLandingProofRequest prop{};
    assert(prop_floor_box(proof, &prop));
    assert(near(prop.center.y - prop.half_extents.y, feet.y + kPropFloorGap));
    assert(near(prop.center.y + prop.half_extents.y, proof.center.y + proof.half_extents.y));
    assert(kPropFloorGap < kGroundGap && kPropFloorGap > kSlabTop);
    // A final revalidation refused for lack of budget (a per-step query quota or the scan's time budget) did not find
    // the destination blocked: the same destination may be retried, a bounded number of times.
    for (const char* why : {"OriginBudget", "VolumeBudget", "RayBudget", "OriginScanLimit"}) assert(transient_refusal(why));
    // The origin scan refuses above its world entity limit while streaming briefly loads more of the world (22k right
    // after a bot teleport on the lab, 13k once it settles): that says nothing about the destination, so it waits.
    for (const char* reason : {"BudgetExceeded", "FrameBudget"}) {
        const auto r = origin_refusal(reason);
        assert(r.wait && std::string_view(r.why) == "OriginBudget");
    }
    {
        const auto r = origin_refusal("OriginScanLimit");
        assert(r.wait && std::string_view(r.why) == "OriginScanLimit");
    }
    {
        const auto r = origin_refusal("WorldNotReady");
        assert(!r.wait && std::string_view(r.why) == "OriginWorldNotReady");
    }
    for (const char* reason : {"OriginUnreadable", "", "Anything"}) {
        const auto r = origin_refusal(reason);
        assert(!r.wait && std::string_view(r.why) == "OriginUnresolved");
    }
    for (const char* why : {"EntityOriginInBody", "ColliderInBody", "VoxelInBody", "SelfOverlap", "RealmUnavailable",
                            "RouteChanged", "NoSupport", "", static_cast<const char*>(nullptr)})
        assert(!transient_refusal(why));
    assert(kSameDestinationRetries == 3);
    // A guarded move carries a complete check of its own step or the step before; never an older one or none.
    assert(check_fresh(10, 10) && check_fresh(11, 10));
    assert(!check_fresh(12, 10) && !check_fresh(9, 10) && !check_fresh(10, 0));
    control3_landing_regressions();
    left_creature_and_body_look();
    std::puts("PASS recovery footprint, missing corners, same-surface contact and slope");
    std::puts("PASS voxel floor above the surface cell, self overlap, own-origin box and ground-reaching origin box");
}

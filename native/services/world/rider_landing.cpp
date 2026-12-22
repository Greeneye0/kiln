// SPDX-License-Identifier: MIT
// gate: binder frame (body and standing reads on the exact qualified server, protected by the stock move permit)
#include "../../core/src/services/rider_realm.h"
#include "kiln_game_enum.hpp"
#include "rider_airborne.h"
#include "rider_fall_internal.h"
#include "rider_landing.h"
#include "rider_landing_checks.h"
#include "rider_recovery_teleport.h"
#include "services/kiln_queries.h"
#include "world_internal.h"
#include "wraps.h"

#include <algorithm>
#include <array>
#include <cmath>

namespace kw::landing {
namespace {

constexpr uint32_t kServer = KILN_WORLD_SERVER;
constexpr uint32_t kCurrentTransform = 0x027ac564u;
constexpr uint32_t kMovementCollider = 0x0499889eu;
constexpr uint32_t kMovementConfig = 0x82255e68u;
constexpr uint32_t kActor = 0x009e8b34u;
constexpr uint32_t kPlayerSpawnPoint = 0x08060e71u;
constexpr uint32_t kAttachment = 0x73d5ab7du;  // EntityAttachment
constexpr size_t kAttachmentSize = 44;
constexpr uint64_t kNoField = UINT64_MAX;
constexpr int kMostLinks = 8;  // Kiln's own bound: a prop on a prop on a creature, and never round a ring
constexpr uint32_t kVoxels = 1, kColliders = 2;
constexpr uint32_t kPadSlots = 4 * 1024 * 1024;
// find() refuses unless its output could hold every live entity (the world map's count), not only the matches: a
// world holds about 13k entities (dedicated lab, 27054986), so the buffer is sized well above that.
constexpr uint32_t kPadMax = 128 * 1024;
// How far a rider hangs under the creature they got off, at most: past it, the creature is somewhere else by now.
constexpr double kHangs = 10.0;
// Settled standing tolerances around a target, metres. A body raised further was pushed out of something.
constexpr double kHorizontal = 0.2, kBelow = 0.25, kLift = 0.15;
// The stock resolver reports ground slightly above the feet while it is resolving a penetration.
constexpr float kPenetration = -0.05f;
// Kiln's own rider-recovery safety queries pass owner 0 to kiln.queries so they are exempt from the Gate's per-owner
// frame-read budget (including strict mode on worlds above 20,000 entities). Mod-initiated calls pass the calling
// mod's owner and stay charged; every other bound (65,536 entity cap, 3 ms scan deadline, 1/step placement quotas,
// shared ray budget, phase/world-safe checks) still applies.
constexpr KilnOwner kSafetyQueryOwner = 0;

template<class T>
const T* service(std::string_view name, uint32_t version) {
    const auto* table = static_cast<const T*>(g_api->service(kstr(name), version));
    return table && table->header.size >= sizeof(T) ? table : nullptr;
}

struct Frame {
    const KilnRiderRealmApi* realm = service<KilnRiderRealmApi>(KILN_RIDER_REALM_SERVICE, KILN_RIDER_REALM_VERSION);
    const KilnQueriesApi* query = service<KilnQueriesApi>(KILN_QUERIES_SERVICE, KILN_QUERIES_VERSION);
    const RiderRecoveryTeleportApi* stock =
        service<RiderRecoveryTeleportApi>(kRiderRecoveryTeleportService, kRiderRecoveryTeleportVersion);

    bool ready() const {
        return realm && realm->resolve && realm->current && query && query->ray_voxels_by &&
               query->placement_origins_by && query->placement_volume_by && stock && stock->pad_target &&
               stock->ready && stock->submit;
    }
};

struct Flight {
    Candidate candidate{};
    const KilnRiderRealmApi* realm = nullptr;
    const KilnRiderFallApi* fall = nullptr;
    KilnTeleportFn result = nullptr;
    void* user = nullptr;
    uint64_t protection = 0;
    uint64_t ticket = 0;
    std::atomic<uint64_t> proof_step{0};  // the Pre that revalidated the move; the worker compares it lock-free
    const char* refusal = "";             // why the last final revalidation refused (a static string)
    bool abandoned = false;               // the recovery ended or stopped placing: never move this flight
};

// The stock permit publishes the copy from Pre. The world drains jobs before the next Pre or STOPPING.
Flight flight;
SeamFn lab_seam = nullptr;
void* lab_seam_user = nullptr;
uint32_t lab_starve = 0;

void seam(Seam event, const Candidate& c) {
    if (lab_seam) lab_seam(event, c, lab_seam_user);
}

bool now(KilnTickInfo* tick) {
    tick->size = sizeof *tick;
    return g_api->on_tick_thread() && !in_program() && g_api->tick_info(tick) == KILN_OK &&
           tick->world_kind == kServer && tick->step;
}

struct MovementLayout {
    uint64_t width, height, scale, ready, enabled, contact, walkable, result_set, spheroid, emergency, distance;
    uint64_t player_spheroid, prevent_fall, attachment, stuck_timer;
    uint64_t grounded, dead;
    uint64_t water, climbing, hook;  // other ways a fall is over; 0 where the game has no such flag
    uint64_t hangs_on = kNoField;    // in EntityAttachment: what an entity hangs on
    bool ok = false;
};

MovementLayout resolve_body() {
    using namespace kiln::game_enum;
    const auto* t = types(g_api);
    MovementLayout l{};
    const auto own = [&](std::string_view type, std::string_view name, uint64_t max, uint32_t bytes, uint64_t* at) {
        uint32_t found = 0;
        return field(t, type, name, at, &found) && found == bytes && *at + bytes <= max;
    };
    constexpr std::string_view cfg = "keen::ecs::MovementColliderConfig";
    constexpr std::string_view move = "keen::ecs::MovementCollider";
    constexpr std::string_view optional = "keen::ecs::OptionalMovementCollisionResults";
    constexpr std::string_view results = "keen::ecs::MovementCollisionResults";
    constexpr std::string_view state = "keen::actor::StateFlag";
    uint64_t collider_results = 0, value = 0, base_transform = 0;
    // kiln-game-value: kiln.types CurrentTransform, EntityAttachment, MovementCollider, MovementColliderConfig and nested fields
    l.ok = type_size(t, cfg) == 32 && type_size(t, move) == 84 &&
        type_size(t, "keen::ecs::CurrentTransform") == 56 &&
        own(cfg, "width", 32, sizeof(float), &l.width) && own(cfg, "height", 32, sizeof(float), &l.height) &&
        own("keen::ecs::CurrentTransform", "transform", 56, 56, &base_transform) &&
        own("keen::WorldTransform", "scale", 56, 3 * sizeof(float), &l.scale) &&
        own(move, "isWorldColliderReady", 84, 1, &l.ready) && own(move, "isEnabled", 84, 1, &l.enabled) &&
        own(move, "results", 84, 68, &collider_results) && own(optional, "m_value", 68, 64, &value) &&
        own(optional, "m_isSet", 68, 1, &l.result_set) && own(results, "hasGroundCollision", 64, 1, &l.contact) &&
        own(results, "isGroundWalkable", 64, 1, &l.walkable) &&
        own(results, "hasSpheroidCollision", 64, 1, &l.spheroid) &&
        own(results, "hasEmergencyGroundCollision", 64, 1, &l.emergency) &&
        own(results, "groundDistance", 64, sizeof(float), &l.distance) &&
        own(results, "hasPlayerSpheroidCollision", 64, 1, &l.player_spheroid) &&
        own(results, "preventFallDamage", 64, 1, &l.prevent_fall) &&
        own(results, "attachmentEntityId", 64, sizeof(uint32_t), &l.attachment) &&
        own(move, "stuckTimer", 84, sizeof(float), &l.stuck_timer);
    l.result_set += collider_results;
    for (auto* at : {&l.contact, &l.walkable, &l.spheroid, &l.emergency, &l.distance, &l.player_spheroid,
                     &l.prevent_fall, &l.attachment})
        *at += collider_results + value;
    l.grounded = bit(t, state, "Grounded", 64);
    l.dead = bit(t, state, "Dead", 64);
    l.water = bit(t, state, "FloatingOnWater", 64) | bit(t, state, "UnderWater", 64);
    l.climbing = bit(t, state, "Climbing", 64);
    l.hook = bit(t, state, "AttachedToHook", 64);
    l.ok = l.ok && l.grounded && l.dead;
    constexpr std::string_view attachment = "keen::ecs::EntityAttachment";
    uint64_t parent = 0;
    if (type_size(t, attachment) == kAttachmentSize && own(attachment, "attachedToEntityId", kAttachmentSize, 4, &parent))
        l.hangs_on = parent;
    return l;
}

const MovementLayout& movement_layout() {
    static const MovementLayout layout = resolve_body();
    return layout;
}

KilnVec3 position_of(const int64_t (&p)[3]) {
    return {fixed_to_m(p[0]), fixed_to_m(p[1]), fixed_to_m(p[2])};
}

template<class T>
bool copy_component(KilnEntity entity, uint32_t kind, T& out, bool from_template = false) {
    uint32_t size = 0;
    const void* p = from_template ? template_component(entity, kind, &size) : component(entity, kind, &size);
    return p && size == sizeof out && seh_copy(&out, p, sizeof out);
}

bool body_for(const KilnAttachmentKey& key, double* width, double* height) {
    const auto& l = movement_layout();
    KilnObjectRef ref{};
    if (!l.ok || !key.player_session || !key.world || core_entity_open(key.world, key.entity, &ref) != KILN_OK ||
        ref.generation != key.generation || game_world_session(kServer) != key.world) return false;
    std::array<uint8_t, 32> config{};
    std::array<uint8_t, 56> transform{};
    std::array<uint8_t, 84> movement{};
    if (!copy_component(key.entity, kMovementConfig, config, true) ||
        !copy_component(key.entity, kCurrentTransform, transform) ||
        !copy_component(key.entity, kMovementCollider, movement) || !movement[l.enabled]) return false;
    std::array<float, 3> scale{};
    std::memcpy(scale.data(), transform.data() + l.scale, sizeof scale);
    if (!std::isfinite(scale[0]) || scale[0] <= 0 || scale[0] != scale[1] || scale[0] != scale[2]) return false;
    // The template's full envelope is the minimum conservative size.
    float w = 0, h = 0;
    std::memcpy(&w, config.data() + l.width, sizeof w);
    std::memcpy(&h, config.data() + l.height, sizeof h);
    *width = w * std::max(1.f, scale[0]);
    *height = h * std::max(1.f, scale[0]);
    return core_entity_live(ref);
}

// A dead or unreadable actor is never moved.
bool dead(KilnEntity entity) {
    uint32_t size = 0;
    uint64_t state = 0;
    const auto* actor = static_cast<const uint8_t*>(component(entity, kActor, &size));
    return !F.dead || L.actor_state < 0 || !actor || static_cast<uint32_t>(L.actor_state) + 8 > size ||
           !seh_copy(&state, actor + L.actor_state, sizeof state) || (state & movement_layout().dead);
}

Verdict ray(const Frame& frame, uint32_t realm, const KilnVec3& from, double bottom, double* hit, const char** why) {
    KilnQueryRayRequest request{sizeof request, realm, from, {from.x, bottom, from.z}};
    KilnQueryRayResult result{};
    result.size = sizeof result;
    if (frame.query->ray_voxels_by(kSafetyQueryOwner, &request, &result) != KILN_OK) return *why = "RayRefused", Verdict::Unresolved;
    if (!result.ok) {
        const std::string_view reason(result.reason.ptr ? result.reason.ptr : "", result.reason.len);
        *why = reason == "BudgetExceeded" || reason == "FrameBudget" ? "RayBudget" : "RayUnresolved";
        return reason == "BudgetExceeded" || reason == "FrameBudget" ? Verdict::Pending : Verdict::Unresolved;
    }
    if (!result.hit || !(result.position.y <= from.y && result.position.y >= bottom)) return *why = "NoGround", Verdict::Blocked;
    *hit = result.position.y;
    return Verdict::Clear;
}

// One voxel line-of-sight ray from inside the rider's current body to the centre of a local destination body.
// Prevents multi-metre Nearby rings from teleporting riders through solid terrain or building walls while staying
// transparent to dynamic creature/mount colliders (ray_voxels_by queries terrain and building voxels only).
Verdict los_clear(const Frame& frame, uint32_t realm, const KilnVec3& at, const KilnVec3& feet, const char** why) {
    if (!std::isfinite(at.x) || !std::isfinite(at.y) || !std::isfinite(at.z) ||
        !std::isfinite(feet.x) || !std::isfinite(feet.y) || !std::isfinite(feet.z))
        return *why = "InvalidPosition", Verdict::Unresolved;
    const double dx = feet.x - at.x, dy = (feet.y + 1.0) - (at.y + 0.5), dz = feet.z - at.z;
    if (dx * dx + dy * dy + dz * dz <= 0.01 * 0.01) return Verdict::Clear;
    KilnQueryRayRequest request{sizeof request, realm, {at.x, at.y + 0.5, at.z}, {feet.x, feet.y + 1.0, feet.z}};
    KilnQueryRayResult result{};
    result.size = sizeof result;
    if (frame.query->ray_voxels_by(kSafetyQueryOwner, &request, &result) != KILN_OK)
        return *why = "RayRefused", Verdict::Unresolved;
    if (!result.ok) {
        const std::string_view reason(result.reason.ptr ? result.reason.ptr : "", result.reason.len);
        *why = reason == "BudgetExceeded" || reason == "FrameBudget" ? "RayBudget" : "RayUnresolved";
        return reason == "BudgetExceeded" || reason == "FrameBudget" ? Verdict::Pending : Verdict::Unresolved;
    }
    if (result.hit) return *why = "PathBlocked", Verdict::Blocked;
    return Verdict::Clear;
}

// The creature's ID still names the body the rider got off. A later body with the same ID counts like any other.
bool still_there(const KilnAttachmentKey& creature) {
    KilnObjectRef ref{};
    return creature.entity && creature.generation &&
           core_entity_open(creature.world, creature.entity, &ref) == KILN_OK && ref.generation == creature.generation;
}

// What an entity hangs on in the engine, 0 for nothing.
KilnEntity carrier(KilnEntity entity) {
    const auto& l = movement_layout();
    std::array<uint8_t, kAttachmentSize> link{};
    uint32_t parent = 0;
    if (l.hangs_on != kNoField && copy_component(entity, kAttachment, link))
        std::memcpy(&parent, link.data() + l.hangs_on, sizeof parent);
    return parent;
}

// Ground contact on `support` is none: it is a creature in the air, the one the rider left or another they fell onto, or
// something that hangs on it. Its back moves away under them, and what they have above it is still a fall.
bool in_the_air(const KilnAttachmentKey& rider, KilnEntity support, const Left& left) {
    for (int depth = 0; support && depth < kMostLinks; ++depth, support = carrier(support)) {
        KilnObjectRef ref{};
        const bool known = core_entity_open(rider.world, support, &ref) == KILN_OK && ref.generation;
        if (known ? airborne::in_air(support, ref.generation) : left.in_air && support == left.creature.entity) return true;
    }
    return false;
}

// Any entity origin in the box, through the integrated kiln.queries origin check (one scan per server step for
// everyone). Callers keep the rider's own origin out of the box. `skip` (the creature the rider got off) is not counted;
// a build without a qualified entity lifetime refuses that, and then it counts.
Verdict origins(const Frame& frame, const RiderLandingProofRequest& box, const char** why, KilnEntity skip = 0) {
    KilnQueryEntityRequest request{sizeof request, KILN_QUERY_SHAPE_BOX, box.center, box.half_extents};
    KilnQueryEntityResult result{};
    result.size = sizeof result;
    auto rc = frame.query->placement_origins_by(kSafetyQueryOwner, &request, skip ? &skip : nullptr, skip ? 1 : 0, &result);
    std::string_view reason(result.reason.ptr ? result.reason.ptr : "", result.reason.len);
    if (skip && reason == "EntityLifetimeUnverified") {
        result = {};
        result.size = sizeof result;
        rc = frame.query->placement_origins_by(kSafetyQueryOwner, &request, nullptr, 0, &result);
        reason = {result.reason.ptr ? result.reason.ptr : "", result.reason.len};
    }
    if (rc != KILN_OK || !result.ok) {
        const auto refusal = origin_refusal(reason);
        *why = refusal.why;
        return refusal.wait ? Verdict::Pending : Verdict::Unresolved;
    }
    if (result.total) return *why = "EntityOriginInBody", Verdict::Blocked;
    return Verdict::Clear;
}

// One placement volume query; `excluded` colliders don't count. A positive contact always blocks. A negative collider answer is
// accepted only with verified residency; shape registration is not yet qualified on this build, so a resident
// negative is accepted as "no known contact", never as proof: the post-move native verification is the authority.
Verdict volume(const Frame& frame, uint32_t realm, const KilnVec3& center, const KilnVec3& half, uint32_t checks,
               bool* contact, const char** why, const KilnEntity* excluded = nullptr, uint32_t count = 0) {
    KilnQueryEntityRequest box{sizeof box, KILN_QUERY_SHAPE_BOX, center, half};
    KilnQueryEntityResult result{};
    result.size = sizeof result;
    *contact = false;
    const auto rc = frame.query->placement_volume_by(kSafetyQueryOwner, realm, &box, excluded, count, checks, &result);
    const std::string_view reason(result.reason.ptr ? result.reason.ptr : "", result.reason.len);
    if (reason == "BudgetExceeded" || reason == "FrameBudget" || reason == "WorldChanged") return *why = "VolumeBudget", Verdict::Pending;
    if (rc != KILN_OK) return *why = "VolumeRefused", Verdict::Unresolved;
    if (result.ok && result.total) {
        *contact = true;
        *why = reason == "ColliderInBody" ? "ColliderInBody" : "VoxelInBody";
        return Verdict::Blocked;
    }
    if (reason == "VoxelVolumeBudget") return *why = "VolumeBudget", Verdict::Pending;
    if ((checks & kVoxels) && !(result.written & kVoxels)) return *why = "VoxelVolumeUnverified", Verdict::Unresolved;
    if (checks & kColliders) {
        if (result.ok && (result.written & kColliders)) return Verdict::Clear;
        if (reason == "ColliderRegistrationUnverified") return Verdict::Clear;
        return *why = reason == "ColliderResidencyUnverified" ? "ColliderResidencyUnverified" : "ColliderUnverified",
               Verdict::Unresolved;
    }
    return result.ok ? Verdict::Clear : (*why = "VolumeUnresolved", Verdict::Unresolved);
}

bool within_reach(const KilnVec3& at, const KilnVec3& base) {
    const double dx = base.x - at.x, dz = base.z - at.z;
    return dx * dx + dz * dz <= kNearbyReach * kNearbyReach &&
           base.y >= at.y - 3.70 && base.y <= at.y + 0.75;
}

bool route_matches(const Frame& frame, const Candidate& c, const KilnVec3& at) {
    const auto target = position_of(c.feet);
    switch (c.route) {
    case recover::Destination::Nearby:
        return !c.pad.entity && within_reach(at, target);
    case recover::Destination::Escape: {
        const auto base = position_of(c.base);
        return within_reach(at, base) && target.x == base.x && target.z == base.z &&
               target.y - base.y >= kEscapeLow - 1e-6 &&
               target.y - base.y <= kEscapeHigh + 1e-6 && !c.pad.entity;
    }
    case recover::Destination::EngineDestination: {
        int64_t current[3]{};
        return c.pad.entity && c.pad.generation && within_reach(at, target) &&
               frame.stock->pad_target(&c.rider, &c.pad, current) == KILN_OK &&
               std::equal(std::begin(current), std::end(current), c.feet);
    }
    }
    return false;
}

// The route, the rider's own body, support rays, entity origins, then one volume query for collider contact and
// residency and the voxel cells above the surface cell.
Verdict full_check(const Frame& frame, Candidate& c, uint64_t step, bool final_check, const char** why) {
    double width = 0, height = 0;
    uint32_t realm = 0;
    KilnVec3 at{};
    if (!frame.ready()) return *why = "ServicesUnavailable", Verdict::Unresolved;
    if (!frame.realm->resolve(&c.rider, &realm) || realm != 0) return *why = "RealmUnavailable", Verdict::Unresolved;
    if (!body_for(c.rider, &width, &height) || position(c.rider.entity, &at) != KILN_OK)
        return *why = "BodyUnavailable", Verdict::Unresolved;
    if (dead(c.rider.entity)) return *why = "Dead", Verdict::Unresolved;
    const KilnVec3 start = c.has_start ? c.start : at;
    if (!route_matches(frame, c, start)) return *why = "RouteChanged", Verdict::Blocked;
    const auto feet = position_of(c.feet);
    RiderLandingProofRequest body{}, self{};
    if (!envelope(feet, width, height, &body) || !envelope(at, width, height, &self))
        return *why = "BodyEnvelope", Verdict::Unresolved;
    // Recovery passes no exclusions. The candidate must not overlap the rider's own body (its collider)
    // and the origin box, which reaches below the feet to catch props standing on the same ground, must not hold
    // the rider's own origins.
    RiderLandingProofRequest reach{}, own{};
    own_origins(at, self.half_extents.x, &own);
    if (overlaps(body, self) || !reach_box(body, kGroundDepth, &reach) || overlaps(reach, own))
        return *why = "SelfOverlap", Verdict::Unresolved;
    const char* ray_why = nullptr;
    Verdict rays = Verdict::Clear;
    const auto down = [&](const KilnVec3& from, double bottom, double* hit) {
        rays = ray(frame, realm, from, bottom, hit, &ray_why);
        return rays == Verdict::Clear;
    };
    double surface = feet.y - 1000.0;
    const bool supported = landing::support(feet, body.half_extents.x, down, &surface);
    if (rays == Verdict::Pending || rays == Verdict::Unresolved) return *why = ray_why, rays;
    c.voxel_support = supported;
    if (!supported) {
        surface = feet.y - 1000.0;
        // A slab from an earlier step cannot prove the prop still exists. The single volume query
        // is needed for body clearance. Until both can be checked together, require fresh voxel
        // support on the consuming Pre, including after an initially prop-supported submission.
        if (final_check || c.route == recover::Destination::Nearby) return *why = "NoSupport", Verdict::Blocked;
    }
    // A stock pad is a local exit too. Recheck the path even when its offset is still current.
    if (const auto v = los_clear(frame, realm, start, feet, why); v != Verdict::Clear) return v;
    if (const auto v = origins(frame, reach, why); v != Verdict::Clear) return v;
    RiderLandingProofRequest volume_box{};
    if (!(supported ? voxel_box(body, surface, &volume_box) : prop_floor_box(body, &volume_box)))
        return *why = "BodyEnvelope", Verdict::Unresolved;
    bool contact = false;
    if (const auto v = volume(frame, realm, volume_box.center, volume_box.half_extents, kVoxels | kColliders, &contact, why);
        v != Verdict::Clear) return v;
    c.step = step;
    c.realm = realm;
    return Verdict::Clear;
}

bool exact_request(const RiderRecoveryTeleportRequest& q, const Candidate& c) {
    return q.realm == c.realm && q.rider.world == c.rider.world && q.rider.entity == c.rider.entity &&
           q.rider.generation == c.rider.generation && q.rider.player_session == c.rider.player_session &&
           std::equal(std::begin(q.target), std::end(q.target), c.feet);
}

// Server Pre of the consuming step: the final revalidation of the destination against the exact body, realm and
// protection. The stock program consumes the move later in this same step.
bool KILN_CALL revalidate(const RiderRecoveryTeleportRequest* request, uint64_t step) {
    const Frame frame;
    flight.proof_step.store(0, std::memory_order_release);
    KilnTickInfo tick{};
    if (!request || !step || !now(&tick) || tick.step != step || !flight.ticket ||
        !exact_request(*request, flight.candidate) || frame.realm != flight.realm) {
        flight.refusal = "GuardMismatch";
        return false;
    }
    const auto* fall = service<KilnRiderFallApi>(KILN_RIDER_FALL_SERVICE, KILN_RIDER_FALL_VERSION);
    if (!fall || fall != flight.fall || !fall->valid || !fall->valid(flight.protection)) {
        flight.refusal = "ProtectionLost";
        return false;
    }
    if (flight.abandoned) {
        flight.refusal = "Abandoned";
        KW_I("rider landing: final revalidation refused the destination (the recovery stopped placing this rider)");
        return false;
    }
    const char* why = nullptr;
    auto checked = flight.candidate;
    if (lab_starve) {
        --lab_starve;
        flight.refusal = "OriginBudget";
        KW_I("rider landing: final revalidation refused the destination (OriginBudget, lab starve)");
        return false;
    }
    if (full_check(frame, checked, step, true, &why) != Verdict::Clear || checked.realm != flight.candidate.realm) {
        flight.refusal = why ? why : "";
        KW_I("rider landing: final revalidation refused the destination (%s)", why ? why : "?");
        return false;
    }
    checked.prop_support = false;
    flight.candidate = checked;
    flight.proof_step.store(step, std::memory_order_release);
    seam(Seam::Revalidated, flight.candidate);
    return true;
}

// Teleport Pre runs before fall Pre. Require the reset for this exact rider and step at the stock write.
bool KILN_CALL current(const RiderRecoveryTeleportRequest* request, uint64_t step) {
    const auto& c = flight.candidate;
    return request && step && flight.proof_step.load(std::memory_order_acquire) == step && exact_request(*request, c) &&
           flight.realm->current(&c.rider, c.realm, step) && rider_fall::current(flight.protection, c.rider, step);
}

void KILN_CALL receipt(const KilnTeleportResult* result, void*) {
    if (result->request != flight.ticket || !flight.result) return;
    const auto callback = flight.result;
    void* user = flight.user;
    if (result->status == KILN_TELEPORT_MOVED) seam(Seam::Moved, flight.candidate);
    flight.ticket = 0;
    flight.result = nullptr;
    flight.user = nullptr;
    flight.abandoned = false;
    flight.proof_step.store(0, std::memory_order_release);
    callback(result, user);
}

}  // namespace

void set_lab_seam(SeamFn fn, void* user) {
    lab_seam = fn;
    lab_seam_user = user;
}

void set_lab_starve(uint32_t count) { lab_starve = count; }

bool rider_position(const KilnAttachmentKey& rider, KilnVec3* at) {
    KilnObjectRef ref{};
    return game_world_session(kServer) == rider.world && core_entity_open(rider.world, rider.entity, &ref) == KILN_OK &&
           ref.generation == rider.generation && position(rider.entity, at) == KILN_OK &&
           std::isfinite(at->x) && std::isfinite(at->y) && std::isfinite(at->z) && core_entity_live(ref);
}

Verdict ground(const KilnAttachmentKey& rider, const KilnVec3& from, double down, double* hit_y, const char** why) {
    KilnTickInfo tick{};
    if (!now(&tick)) return *why = "WrongPhase", Verdict::Unresolved;
    const Frame frame;
    uint32_t realm = 0;
    if (!frame.ready() || !frame.realm->resolve(&rider, &realm) || realm != 0) return *why = "RealmUnavailable", Verdict::Unresolved;
    return ray(frame, realm, from, from.y - down, hit_y, why);
}

Verdict line_of_sight(const KilnAttachmentKey& rider, const KilnVec3& at, const KilnVec3& feet, const char** why) {
    KilnTickInfo tick{};
    if (!now(&tick)) return *why = "WrongPhase", Verdict::Unresolved;
    const Frame frame;
    uint32_t realm = 0;
    if (!frame.ready() || !frame.realm->resolve(&rider, &realm) || realm != 0) return *why = "RealmUnavailable", Verdict::Unresolved;
    return los_clear(frame, realm, at, feet, why);
}

Verdict check(Candidate& c, const char** why) {
    c.step = 0;
    c.voxel_support = c.prop_support = false;
    KilnTickInfo tick{};
    if (!now(&tick)) return *why = "WrongPhase", Verdict::Unresolved;
    return full_check(Frame{}, c, tick.step, false, why);
}

Verdict slab_support(Candidate& c, const char** why) {
    c.prop_support = false;
    KilnTickInfo tick{};
    if (!now(&tick)) return *why = "WrongPhase", Verdict::Unresolved;
    const Frame frame;
    double width = 0, height = 0;
    KilnVec3 at{};
    uint32_t realm = 0;
    if (!frame.ready() || !frame.realm->resolve(&c.rider, &realm) || realm || realm != c.realm)
        return *why = "RealmUnavailable", Verdict::Unresolved;
    if (!body_for(c.rider, &width, &height) || position(c.rider.entity, &at) != KILN_OK || dead(c.rider.entity))
        return *why = "BodyUnavailable", Verdict::Unresolved;
    const auto feet = position_of(c.feet);
    RiderLandingProofRequest self{}, slab{};
    if (!envelope(at, width, height, &self)) return *why = "BodyEnvelope", Verdict::Unresolved;
    if (!prop_support_slab(feet, width, self, &slab)) return *why = "SelfOverlap", Verdict::Unresolved;
    bool contact = false;
    const auto v = volume(frame, c.realm, slab.center, slab.half_extents, kVoxels | kColliders, &contact, why);
    if (v == Verdict::Pending) return v;
    if (contact) {
        c.prop_support = true;
        return Verdict::Clear;
    }
    return *why = "NoPropSupport", Verdict::Blocked;
}

bool pad_near(const KilnAttachmentKey& rider, Candidate* out, const char** why) {
    KilnTickInfo tick{};
    if (!now(&tick)) return *why = "WrongPhase", false;
    const Frame frame;
    KilnVec3 at{};
    if (!frame.ready() || !rider_position(rider, &at)) return *why = "RiderUnavailable", false;
    static KilnEntity pads[kPadMax];
    uint32_t found = 0;
    const auto rc = find(kPlayerSpawnPoint, pads, kPadMax, &found, kPadSlots);
    if (rc == KILN_ERR_BUFFER_TOO_SMALL) return *why = "SpawnPadSearchTooLarge", false;
    if (rc != KILN_OK || !found) return *why = "NoSpawnPad", false;
    double best = INFINITY;
    KilnAttachmentKey chosen{};
    int64_t chosen_feet[3]{};
    bool any_in_range = false;
    for (uint32_t i = 0; i < found && i < kPadMax; ++i) {
        KilnVec3 p{};
        KilnObjectRef ref{};
        if (position(pads[i], &p) != KILN_OK || core_entity_open(rider.world, pads[i], &ref) != KILN_OK) continue;
        const double d = (p.x - at.x) * (p.x - at.x) + (p.y - at.y) * (p.y - at.y) + (p.z - at.z) * (p.z - at.z);
        if (!(d < best) || !within_reach(at, p)) continue;
        any_in_range = true;
        // A pad has no player session. Without an incarnation two successive
        // opens can agree on zero even if the engine has recycled its ID.
        if (!ref.generation) continue;
        const KilnAttachmentKey candidate{pads[i], ref.generation, rider.world, 0};
        int64_t feet[3]{};
        if (frame.stock->pad_target(&rider, &candidate, feet) != KILN_OK || !within_reach(at, position_of(feet))) continue;
        best = d;
        chosen = candidate;
        std::copy(std::begin(feet), std::end(feet), chosen_feet);
    }
    if (!chosen.entity) return *why = any_in_range ? "PadTargetUnavailable" : "NoSpawnPadInRange", false;
    *out = {};
    out->rider = rider;
    out->pad = chosen;
    out->route = recover::Destination::EngineDestination;
    std::copy(std::begin(chosen_feet), std::end(chosen_feet), out->feet);
    std::copy(std::begin(chosen_feet), std::end(chosen_feet), out->base);
    return true;
}

bool moving() { return flight.ticket != 0; }

void abandon(uint64_t ticket) {
    if (!ticket || flight.ticket != ticket) return;
    flight.abandoned = true;
    flight.proof_step.store(0, std::memory_order_release);
}

const char* last_refusal() { return flight.refusal; }

KilnResult move(const Candidate& c, uint64_t protection, KilnTeleportFn callback, void* user, uint64_t* ticket) {
    if (ticket) *ticket = 0;
    if (!ticket || !protection || !callback) return KILN_ERR_INVALID_ARGUMENT;
    KilnTickInfo tick{};
    if (!now(&tick)) return KILN_ERR_WRONG_THREAD;
    if (flight.ticket || !check_fresh(tick.step, c.step) || (!c.voxel_support && !c.prop_support))
        return KILN_ERR_UNAVAILABLE;
    KilnVec3 at{};
    const Frame frame;
    const auto* fall = service<KilnRiderFallApi>(KILN_RIDER_FALL_SERVICE, KILN_RIDER_FALL_VERSION);
    uint32_t realm = 0;
    if (!frame.ready() || !fall || !fall->valid || !fall->valid(protection) || !frame.realm->resolve(&c.rider, &realm) ||
        realm != c.realm || realm != 0 || !frame.stock->ready() || !rider_position(c.rider, &at) ||
        !route_matches(frame, c, c.has_start ? c.start : at)) return KILN_ERR_UNAVAILABLE;
    flight.candidate = c;
    flight.refusal = "";
    flight.abandoned = false;
    flight.realm = frame.realm;
    flight.fall = fall;
    flight.result = callback;
    flight.user = user;
    flight.protection = protection;
    flight.proof_step.store(0, std::memory_order_release);
    RiderRecoveryTeleportRequest request{sizeof request, c.realm, c.rider, {}, &revalidate, &current, &receipt, nullptr};
    std::copy(std::begin(c.feet), std::end(c.feet), request.target);
    const auto rc = frame.stock->submit(&request, &flight.ticket);
    if (rc != KILN_OK) {
        flight.candidate = {};
        flight.ticket = 0;
        flight.result = nullptr;
        flight.user = nullptr;
        flight.protection = 0;
        return rc;
    }
    *ticket = flight.ticket;
    seam(Seam::Submitted, c);
    return KILN_OK;
}

// The state flags of a rider who lives, 0 where they can't be read.
static uint64_t live_state(const KilnAttachmentKey& rider) {
    KilnTickInfo tick{};
    if (!now(&tick) || !F.dead || L.actor_state < 0) return 0;
    const auto& l = movement_layout();
    uint32_t size = 0;
    uint64_t state = 0;
    const auto* actor = static_cast<const uint8_t*>(component(rider.entity, kActor, &size));
    if (!actor || static_cast<uint32_t>(L.actor_state) + 8 > size || !seh_copy(&state, actor + L.actor_state, sizeof state))
        return 0;
    return state & l.dead ? 0 : state;
}

bool grounded_flag(const KilnAttachmentKey& rider) { return live_state(rider) & movement_layout().grounded; }

bool grounded(const KilnAttachmentKey& rider, const Left& left) {
    const uint64_t state = live_state(rider);
    const auto& l = movement_layout();
    // Water, a ladder or a hook end a fall as ground does.
    if (state & (l.water | l.climbing | l.hook)) return true;
    if (!(state & l.grounded)) return false;
    // The flag alone ends a fall that would do damage if it were stale: where the movement results say there is no
    // contact, or the contact is with a creature in the air, it is not ground.
    std::array<uint8_t, 84> movement{};
    if (!l.ok || !copy_component(rider.entity, kMovementCollider, movement) || !movement[l.result_set]) return true;
    uint32_t support = 0;
    std::memcpy(&support, movement.data() + l.attachment, sizeof support);
    return movement[l.contact] && !in_the_air(rider, support, left);
}

recover::Body clear_body(const KilnAttachmentKey& rider, const Left& left, const KilnAttachmentKey* others, uint32_t others_count,
                         const char** why) {
    KilnTickInfo tick{};
    if (!now(&tick)) return *why = "WrongPhase", recover::Body::Unknown;
    const Frame frame;
    double width = 0, height = 0;
    KilnVec3 at{};
    uint32_t realm = 0;
    if (!frame.ready() || !frame.realm->resolve(&rider, &realm) || realm != 0)
        return *why = "RealmUnavailable", recover::Body::Unknown;
    RiderLandingProofRequest body{}, over{};
    // From just above the feet, so ground the rider touches is not inside it.
    if (!body_for(rider, &width, &height) || position(rider.entity, &at) != KILN_OK ||
        !envelope(at, width, height, &body) || !upper_box(body, kPropFloorGap, &over))
        return *why = "BodyUnavailable", recover::Body::Unknown;
    // One ID that names nobody now would refuse the whole query, so only bodies that are still there.
    std::array<KilnEntity, 9> excluded{rider.entity};  // as many as kiln.queries takes
    uint32_t count = 1;
    if (still_there(left.creature)) excluded[count++] = left.creature.entity;
    for (uint32_t i = 0; i < others_count && count < excluded.size(); ++i)
        if (still_there(others[i])) excluded[count++] = others[i].entity;
    bool contact = false;
    const auto v = volume(frame, realm, over.center, over.half_extents, kVoxels | kColliders, &contact, why,
                          excluded.data(), count);
    if (contact) return recover::Body::Stuck;
    return v == Verdict::Clear ? recover::Body::Clear : v == Verdict::Pending ? recover::Body::Busy : recover::Body::Unknown;
}

bool free_start(const KilnAttachmentKey& rider, const Left& left, KilnVec3* start) {
    KilnVec3 at{}, feet{};
    if (!still_there(left.creature) || !rider_position(rider, &at) || position(left.creature.entity, &feet) != KILN_OK)
        return false;
    const double dx = feet.x - at.x, dy = feet.y - at.y, dz = feet.z - at.z;
    if (!(dy > 0) || !(dx * dx + dy * dy + dz * dz <= kHangs * kHangs)) return false;
    *start = feet;
    return true;
}

Verdict verify(const KilnAttachmentKey& rider, const Candidate* at, const char** why, Probe* probe, const Left& left) {
    Probe local{};
    Probe& p = probe ? *probe : local;
    p = {};
    KilnTickInfo tick{};
    if (!now(&tick)) return *why = "WrongPhase", Verdict::Unresolved;
    if (!F.dead || L.actor_state < 0) return *why = "ActorLayout", Verdict::Unresolved;
    const Frame frame;
    const auto& l = movement_layout();
    uint32_t realm = 0, size = 0;
    double width = 0, height = 0;
    std::array<uint8_t, 84> movement{};
    if (!frame.ready() || !frame.realm->resolve(&rider, &realm) || realm != 0) return *why = "RealmUnavailable", Verdict::Unresolved;
    if (!body_for(rider, &width, &height) || position(rider.entity, &p.here) != KILN_OK ||
        !copy_component(rider.entity, kMovementCollider, movement)) return *why = "BodyUnavailable", Verdict::Unresolved;
    const auto* actor = static_cast<const uint8_t*>(component(rider.entity, kActor, &size));
    if (!actor || static_cast<uint32_t>(L.actor_state) + 8 > size || !seh_copy(&p.state, actor + L.actor_state, sizeof p.state))
        return *why = "ActorUnavailable", Verdict::Unresolved;
    p.result_set = movement[l.result_set];
    p.contact = movement[l.contact];
    p.walkable = movement[l.walkable];
    p.spheroid = movement[l.spheroid];
    p.player_spheroid = movement[l.player_spheroid];
    p.emergency = movement[l.emergency];
    p.prevent_fall = movement[l.prevent_fall];
    std::memcpy(&p.ground_distance, movement.data() + l.distance, sizeof p.ground_distance);
    std::memcpy(&p.attachment, movement.data() + l.attachment, sizeof p.attachment);
    std::memcpy(&p.stuck_timer, movement.data() + l.stuck_timer, sizeof p.stuck_timer);
    const auto& here = p.here;
    if (!std::isfinite(here.x) || !std::isfinite(here.y) || !std::isfinite(here.z))
        return *why = "InvalidPosition", Verdict::Blocked;
    if (at) {
        const auto target = position_of(at->feet);
        if (!(std::abs(here.x - target.x) <= kHorizontal) || !(std::abs(here.z - target.z) <= kHorizontal) ||
            !(here.y >= target.y - kBelow)) return *why = "Displaced", Verdict::Blocked;
        if (!(here.y <= target.y + kLift)) return *why = "Lifted", Verdict::Blocked;
    }
    if (p.state & l.dead) return *why = "Dead", Verdict::Blocked;
    if (!movement[l.ready] || !movement[l.enabled] || !p.result_set) return *why = "NoCollisionResults", Verdict::Pending;
    if (p.spheroid || p.player_spheroid) return *why = "SpheroidCollision", Verdict::Blocked;
    if (p.emergency) return *why = "EmergencyGround", Verdict::Blocked;
    if (!std::isfinite(p.ground_distance) || p.ground_distance < kPenetration) return *why = "GroundAboveFeet", Verdict::Blocked;
    if (!p.contact) return *why = "NoGroundContact", Verdict::Pending;
    if (in_the_air(rider, p.attachment, left)) return *why = "OnAFlyingCreature", Verdict::Pending;
    if (!p.walkable) return *why = "GroundNotWalkable", Verdict::Pending;
    if (!(p.state & l.grounded)) return *why = "NotGrounded", Verdict::Pending;
    RiderLandingProofRequest body{}, upper{}, cells{};
    if (!envelope(here, width, height, &body) || !upper_box(body, kOwnOriginGap, &upper) ||
        !settled_voxel_box(body, here.y, &cells)) return *why = "BodyEnvelope", Verdict::Unresolved;
    // The rider's own origin is at its feet, below the origin box.
    const auto o = origins(frame, upper, why, still_there(left.creature) ? left.creature.entity : 0);
    p.origin_checked = o == Verdict::Clear || o == Verdict::Blocked;
    p.origin_hit = o == Verdict::Blocked;
    if (o != Verdict::Clear) return o;
    bool contact = false;
    // Voxel cells only: the rider's own collider would be a contact, and the stock resolver's results above are the
    // native collider overlap check.
    const auto v = volume(frame, realm, cells.center, cells.half_extents, kVoxels, &contact, why);
    p.volume_checked = v == Verdict::Clear || v == Verdict::Blocked;
    return v;
}

Verdict lab_self(const KilnAttachmentKey& rider, uint32_t mode, const char** why) {
    KilnTickInfo tick{};
    if (!now(&tick)) return *why = "WrongPhase", Verdict::Unresolved;
    const Frame frame;
    double width = 0, height = 0;
    KilnVec3 here{};
    RiderLandingProofRequest body{}, upper{};
    if (!frame.ready() || !body_for(rider, &width, &height) || position(rider.entity, &here) != KILN_OK ||
        !envelope(here, width, height, &body) || !upper_box(body, kOwnOriginGap, &upper))
        return *why = "BodyUnavailable", Verdict::Unresolved;
    bool contact = false;
    // The same boxes 3 m along +x (a prop there, not the rider): the body box, the pre-move collider box (from the
    // first whole voxel cell above the surface under the feet) and the pre-move origin box reaching below the feet.
    RiderLandingProofRequest aside = body, cells{}, reach{};
    aside.center.x += 3.0;
    if (!voxel_box(aside, here.y - kGroundGap, &cells) || !reach_box(aside, kGroundDepth, &reach))
        return *why = "BodyUnavailable", Verdict::Unresolved;
    switch (mode) {
    case 1: return volume(frame, 0, body.center, body.half_extents, kColliders, &contact, why);
    case 2: return origins(frame, body, why);
    case 3: return origins(frame, upper, why);
    case 4: return volume(frame, 0, aside.center, aside.half_extents, kColliders, &contact, why);
    case 5: return origins(frame, aside, why);
    case 6: return volume(frame, 0, cells.center, cells.half_extents, kColliders, &contact, why);
    case 7: return origins(frame, reach, why);
    case 8: if (!upper_box(body, 0.25, &upper)) return *why = "BodyUnavailable", Verdict::Unresolved;
            return volume(frame, 0, upper.center, upper.half_extents, kColliders, &contact, why);
    case 9: {
        Candidate pad{};
        return pad_near(rider, &pad, why) ? Verdict::Clear : Verdict::Blocked;
    }
    }
    return *why = "Mode", Verdict::Unresolved;
}

void ready() {}

void stop() {
    flight.candidate = {};
    flight.ticket = 0;
    flight.result = nullptr;
    flight.user = nullptr;
    flight.abandoned = false;
    flight.proof_step.store(0, std::memory_order_release);
    lab_starve = 0;
}

}  // namespace kw::landing

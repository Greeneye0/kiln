// SPDX-License-Identifier: MIT
// gate: binder frame (body and standing reads on the exact qualified server, protected by the stock move permit)
#include "../../core/src/services/rider_realm.h"
#include "kiln_game_enum.hpp"
#include "rider_fall_internal.h"
#include "rider_landing_checks.h"
#include "rider_recovery_teleport.h"
#include "services/kiln_queries.h"
#include "world_internal.h"
#include "wraps.h"

#include <algorithm>
#include <array>
#include <cmath>

namespace kw {
namespace {

constexpr uint32_t kServer = KILN_WORLD_SERVER;
constexpr uint32_t kCurrentTransform = 0x027ac564u;
constexpr uint32_t kMovementCollider = 0x0499889eu;
constexpr uint32_t kMovementConfig = 0x82255e68u;
constexpr uint32_t kActor = 0x009e8b34u;
constexpr uint32_t kWholeBody = 3;  // both placement_volume_by checks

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
               query->placement_volume_by && stock && stock->pad_target && stock->ready && stock->submit;
    }
};

struct Flight {
    RiderLandingProofRequest request{};
    const RiderLandingContinuityApi* continuity = nullptr;
    const KilnRiderRealmApi* realm = nullptr;
    const KilnRiderFallApi* fall = nullptr;
    KilnTeleportFn result = nullptr;
    void* user = nullptr;
    uint64_t proof = 0;
    uint64_t protection = 0;
    uint64_t ticket = 0;
};

// The stock permit publishes the copy from Pre. The world drains jobs before the next Pre or STOPPING.
Flight flight;

bool now(KilnTickInfo* tick) {
    tick->size = sizeof *tick;
    return g_api->on_tick_thread() && !in_program() && g_api->tick_info(tick) == KILN_OK &&
           tick->world_kind == kServer && tick->step;
}

struct MovementLayout {
    uint64_t width, height, scale, ready, enabled, contact, walkable, result_set;
    uint64_t grounded, dead;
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
    // kiln-game-value: kiln.types CurrentTransform, MovementCollider, MovementColliderConfig and nested fields
    l.ok = type_size(t, cfg) == 32 && type_size(t, move) == 84 &&
        type_size(t, "keen::ecs::CurrentTransform") == 56 &&
        own(cfg, "width", 32, sizeof(float), &l.width) && own(cfg, "height", 32, sizeof(float), &l.height) &&
        own("keen::ecs::CurrentTransform", "transform", 56, 56, &base_transform) &&
        own("keen::WorldTransform", "scale", 56, 3 * sizeof(float), &l.scale) &&
        own(move, "isWorldColliderReady", 84, 1, &l.ready) && own(move, "isEnabled", 84, 1, &l.enabled) &&
        own(move, "results", 84, 68, &collider_results) && own(optional, "m_value", 68, 64, &value) &&
        own(optional, "m_isSet", 68, 1, &l.result_set) && own(results, "hasGroundCollision", 64, 1, &l.contact) &&
        own(results, "isGroundWalkable", 64, 1, &l.walkable);
    l.result_set += collider_results;
    l.contact += collider_results + value;
    l.walkable += collider_results + value;
    l.grounded = bit(t, state, "Grounded", 64);
    l.dead = bit(t, state, "Dead", 64);
    l.ok = l.ok && l.grounded && l.dead;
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

bool ray(const Frame& frame, uint32_t realm, const KilnVec3& from, double bottom, double* hit) {
    KilnQueryRayRequest request{sizeof request, realm, from, {from.x, bottom, from.z}};
    KilnQueryRayResult result{};
    result.size = sizeof result;
    if (frame.query->ray_voxels_by(g_owner, &request, &result) != KILN_OK || !result.ok || !result.hit ||
        !(result.position.y <= from.y && result.position.y >= bottom))
        return false;
    *hit = result.position.y;
    return true;
}

bool clear(const Frame& frame, const RiderLandingProofRequest& proof) {
    const auto& c = proof.candidate;
    const auto feet = position_of(c.feet);
    const auto down = [&](const auto& from, double bottom, double* hit) { return ray(frame, c.realm, from, bottom, hit); };
    if (!landing::support(feet, proof.half_extents.x, down)) return false;
    KilnQueryEntityRequest box{sizeof box, KILN_QUERY_SHAPE_BOX, proof.center, proof.half_extents};
    KilnQueryEntityResult result{};
    result.size = sizeof result;
    return frame.query->placement_volume_by(g_owner, c.realm, &box, &c.rider.entity, 1, kWholeBody, &result) == KILN_OK &&
           result.ok && result.total == 0 && (result.written & kWholeBody) == kWholeBody;
}

bool route_matches(const Frame& frame, const RiderLandingCandidate& c) {
    if (!c.pad.entity) {
        KilnVec3 at{};
        if (position(c.rider.entity, &at) != KILN_OK) return false;
        const auto target = position_of(c.feet);
        return std::abs(target.x - at.x) <= 1.85 && std::abs(target.z - at.z) <= 1.85 &&
               target.y >= at.y - 3.20 && target.y <= at.y + 0.75;
    }
    int64_t current[3]{};
    return frame.stock->pad_target(&c.rider, &c.pad, current) == KILN_OK &&
           std::equal(std::begin(current), std::end(current), c.feet);
}

bool KILN_CALL candidate(const KilnAttachmentKey* rider, const KilnAttachmentKey* pad, RiderLandingCandidate* out) {
    if (!rider || !out) return false;
    *out = {};
    KilnTickInfo tick{};
    if (!now(&tick)) return false;
    const Frame frame;
    RiderLandingProofRequest proof{};
    auto& c = proof.candidate;
    c.rider = *rider;
    c.step = tick.step;
    double width = 0, height = 0;
    if (!frame.ready() || !frame.realm->resolve(rider, &c.realm) || c.realm != 0 ||
        !body_for(*rider, &width, &height)) return false;
    if (pad) {
        c.pad = *pad;
        if (!pad->entity || frame.stock->pad_target(rider, pad, c.feet) != KILN_OK ||
            !landing::envelope(position_of(c.feet), width, height, &proof) || !clear(frame, proof)) return false;
        *out = c;
        return true;
    }
    KilnVec3 from{};
    if (position(rider->entity, &from) != KILN_OK) return false;
    for (const auto& d : landing::nearby_offsets) {
        const KilnVec3 raised{from.x + d[0], from.y + 0.5, from.z + d[1]};
        double hit_y = 0;
        if (!ray(frame, c.realm, raised, from.y - 3.0, &hit_y)) continue;
        c.feet[0] = m_to_fixed(raised.x);
        c.feet[1] = m_to_fixed(hit_y + landing::kGroundGap);
        c.feet[2] = m_to_fixed(raised.z);
        if (!landing::envelope(position_of(c.feet), width, height, &proof) || !clear(frame, proof)) continue;
        *out = c;
        return true;
    }
    return false;
}

bool exact_request(const RiderRecoveryTeleportRequest& q, const RiderLandingCandidate& c) {
    return q.realm == c.realm && q.rider.world == c.rider.world && q.rider.entity == c.rider.entity &&
           q.rider.generation == c.rider.generation && q.rider.player_session == c.rider.player_session &&
           std::equal(std::begin(q.target), std::end(q.target), c.feet);
}

bool KILN_CALL revalidate(const RiderRecoveryTeleportRequest* request, uint64_t step) {
    const Frame frame;
    auto& proof = flight.request;
    auto& c = proof.candidate;
    c.step = step;
    uint32_t realm = 0;
    double width = 0, height = 0;
    flight.proof = 0;
    return flight.ticket && exact_request(*request, c) && frame.ready() && frame.realm == flight.realm &&
           flight.fall->valid(flight.protection) && frame.realm->resolve(&c.rider, &realm) && realm == c.realm &&
           body_for(c.rider, &width, &height) && route_matches(frame, c) &&
           landing::envelope(position_of(c.feet), width, height, &proof) &&
           flight.continuity->capture(&proof, flight.protection, &flight.proof) && flight.proof &&
           clear(frame, proof) && flight.continuity->current(&proof, flight.protection, flight.proof);
}

bool KILN_CALL current(const RiderRecoveryTeleportRequest* request, uint64_t step) {
    const auto& c = flight.request.candidate;
    return flight.proof && c.step == step && exact_request(*request, c) &&
           flight.realm->current(&c.rider, c.realm, step) &&
           flight.continuity->current(&flight.request, flight.protection, flight.proof);
}

void KILN_CALL receipt(const KilnTeleportResult* result, void*) {
    if (result->request != flight.ticket || !flight.result) return;
    const auto callback = flight.result;
    void* user = flight.user;
    flight = {};
    callback(result, user);
}

KilnResult KILN_CALL move(const RiderLandingCandidate* c, uint64_t protection, KilnTeleportFn callback,
                         void* user, uint64_t* ticket) {
    if (ticket) *ticket = 0;
    if (!c || !ticket || !protection || !callback) return KILN_ERR_INVALID_ARGUMENT;
    KilnTickInfo tick{};
    if (!now(&tick)) return KILN_ERR_WRONG_THREAD;
    if (flight.ticket || !c->step || tick.step < c->step || tick.step - c->step > 1) return KILN_ERR_UNAVAILABLE;
    const Frame frame;
    const auto* continuity = service<RiderLandingContinuityApi>(kRiderLandingContinuityService, kRiderLandingVersion);
    const auto* fall = service<KilnRiderFallApi>(KILN_RIDER_FALL_SERVICE, KILN_RIDER_FALL_VERSION);
    uint32_t realm = 0;
    if (!frame.ready() || !continuity || !continuity->capture || !continuity->current ||
        !fall || !fall->valid || !fall->valid(protection) || !frame.realm->resolve(&c->rider, &realm) ||
        realm != c->realm || realm != 0 || !frame.stock->ready() || !route_matches(frame, *c)) return KILN_ERR_UNAVAILABLE;
    flight = {{*c}, continuity, frame.realm, fall, callback, user, 0, protection, 0};
    RiderRecoveryTeleportRequest request{sizeof request, c->realm, c->rider, {}, &revalidate, &current, &receipt, nullptr};
    std::copy(std::begin(c->feet), std::end(c->feet), request.target);
    const auto rc = frame.stock->submit(&request, &flight.ticket);
    if (rc != KILN_OK) flight = {};
    *ticket = flight.ticket;
    return rc;
}

bool KILN_CALL standing(const RiderLandingCandidate* c) {
    KilnTickInfo tick{};
    if (!c || !now(&tick) || !F.dead || L.actor_state < 0) return false;
    const Frame frame;
    const auto& l = movement_layout();
    uint32_t realm = 0, size = 0;
    double width = 0, height = 0;
    KilnVec3 at{};
    std::array<uint8_t, 84> movement{};
    if (!frame.ready() || !frame.realm->resolve(&c->rider, &realm) || realm != c->realm ||
        !body_for(c->rider, &width, &height) || position(c->rider.entity, &at) != KILN_OK ||
        !copy_component(c->rider.entity, kMovementCollider, movement) ||
        !movement[l.ready] || !movement[l.enabled] || !movement[l.result_set] ||
        !movement[l.contact] || !movement[l.walkable]) return false;
    const auto* actor = static_cast<const uint8_t*>(component(c->rider.entity, kActor, &size));
    uint64_t flags = 0;
    if (!actor || L.actor_state + 8 > size || !seh_copy(&flags, actor + L.actor_state, sizeof flags) ||
        (flags & (l.grounded | l.dead)) != l.grounded) return false;
    const auto target = position_of(c->feet);
    if (std::abs(at.x - target.x) > 0.2 || std::abs(at.y - target.y) > 0.25 ||
        std::abs(at.z - target.z) > 0.2) return false;
    RiderLandingProofRequest proof{*c};
    proof.candidate.feet[0] = m_to_fixed(at.x);
    proof.candidate.feet[1] = m_to_fixed(at.y + 0.03);
    proof.candidate.feet[2] = m_to_fixed(at.z);
    proof.candidate.step = tick.step;
    return landing::envelope(position_of(proof.candidate.feet), width, height, &proof) && clear(frame, proof);
}

}  // namespace

void rider_landing_ready() {
    static const RiderLandingApi api{{sizeof api, kRiderLandingVersion}, &candidate, &move, &standing};
    g_api->register_service(g_owner, kstr(kRiderLandingService), &api);
}

void rider_landing_stop() { flight = {}; }

}  // namespace kw

// SPDX-License-Identifier: MIT
#include <algorithm>
#include <cmath>

#include "registry.h"

namespace kcc {

KilnResult Broker::spawn_mover(KilnOwner owner, const KilnMoverSpawnCommand& command, KilnControlState* out) {
    if (!owner || !out || out->size < sizeof *out || command.size < sizeof command || command.reserved || command.reserved2 ||
        !std::isfinite(command.position.x) || !std::isfinite(command.position.y) || !std::isfinite(command.position.z) ||
        !std::isfinite(command.yaw_degrees) ||
        std::all_of(std::begin(command.template_id), std::end(command.template_id), [](uint8_t b) { return b == 0; }))
        return KILN_ERR_INVALID_ARGUMENT;
    if (owner_gone(owner)) return KILN_ERR_REVOKED;
    const uint64_t world = epoch();
    if (!world || !operational_ || !check_counter()) return KILN_ERR_UNAVAILABLE;
    if (bodies() >= KILN_CONTROL_MAX_BODIES || tomb_reserved_ >= KILN_CONTROL_MAX_TOMBSTONES)
        return KILN_ERR_BUFFER_TOO_SMALL;
    const uint32_t before = counter_;
    KilnEntity entity = 0;
    const KilnResult spawned = game_->spawn_mover(command, &entity);
    if (spawned != KILN_OK) return spawned;
    // Only an ID issued by this spawn in the current world may ever be retired. In an identity fault we cannot
    // destroy anything: the spawn is transient and the world owns its eventual cleanup.
    if (epoch() != world || !check_counter() || entity < kFirstBodyId || entity > kLastBodyId ||
        entity <= before || entity > counter_ || by_entity_.contains(entity)) {
        log(KILN_LOG_ERROR, "mover admission: cannot establish the identity of body %u (entity counter %u -> %u)",
            entity, before, counter_);
        return KILN_ERR_UNAVAILABLE;
    }
    const BodyRead read = game_->read(entity);
    if (same_ && (!read.incarnation || read.lifetime_busy)) {
        log(KILN_LOG_ERROR, "mover admission: kiln.world's lifetime ledger names no incarnation for body %u", entity);
        return KILN_ERR_UNAVAILABLE;
    }
    const uint32_t b = allocate_body(owner, entity, KILN_CONTROL_BASELINE_EXPLICIT_NO_AI, read.incarnation);
    if (b == kNone) return KILN_ERR_BUFFER_TOO_SMALL;
    Body& body = bodies_[b];
    body.mover_owner = owner;
    KilnControlRequest request{};
    request.size = sizeof request;
    request.body = body.key;
    request.role = KILN_CONTROL_ROLE_VEHICLE;
    KilnResult admitted = KILN_OK;
    if (!read.exists || read.player || !read.readable || read.dead || !game_->mover_compatible(entity)) {
        refuse(out, request, KILN_CONTROL_RESULT_NONE, "UnsupportedBody: the template does not have compatible ground locomotion");
    } else {
        // A temporary lease may wait for the next Pre to inhibit AI. An owned mover starts parked as soon as it exists.
        if (read.enemy_ai) body.ai_layer = game_->ai_layer(entity, true) == KILN_OK;
        if (read.enemy_ai && (!body.ai_layer || game_->ai_enabled(entity) != 0)) {
            refuse(out, request, KILN_CONTROL_RESULT_AI_INHIBITED, "AiInhibited: the mover's AI could not be disabled on spawn");
            body.fatal = true;
            latch(b, KILN_CONTROL_CAUSE_CONTROL_FAILURE);
            return KILN_OK;
        }
        admitted = next_request(owner, &request.request_id);
        if (admitted == KILN_OK) admitted = acquire(owner, &request, out);
        if (admitted == KILN_OK && out->lease) {
            body.mover_lease = out->lease;
            return KILN_OK;
        }
    }
    body.fatal = true;
    latch(b, KILN_CONTROL_CAUSE_CONTROL_FAILURE);
    return admitted;
}

KilnResult Broker::retire_mover(KilnOwner owner, const KilnControlBodyKey& key) {
    if (!owner || key.reserved || !key.world_epoch || !key.entity || !key.body_generation)
        return KILN_ERR_INVALID_ARGUMENT;
    const auto b = find_body(key);
    if (b == kNone || bodies_[b].mover_owner != owner) return KILN_ERR_NOT_FOUND;
    // The ID may have been reused since Pre. A busy ledger still allows
    // revocation, but destruction waits for positive proof at the next barrier.
    const auto read = game_->read(key.entity);
    if (!unanswered(read) && !alive(bodies_[b], read)) return KILN_ERR_NOT_FOUND;
    bodies_[b].fatal = true;
    latch(b, KILN_CONTROL_CAUSE_RELEASE);
    return KILN_OK;
}

void Broker::stop_ground(KilnOwner owner, KilnHandle handle) {
    const auto* lease = lease_by_handle(handle);
    if (!lease || lease->owner != owner) return;
    if (release(owner, handle) == KILN_ERR_INVALID_ARGUMENT && lease->role == KILN_CONTROL_ROLE_VEHICLE && lease->body != kNone) {
        Body& body = bodies_[lease->body];
        body.fatal = true;
        latch(lease->body, KILN_CONTROL_CAUSE_CONTROL_FAILURE);
    }
}

}  // namespace kcc

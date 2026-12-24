// SPDX-License-Identifier: MIT
#include <cmath>
#include <unordered_set>
#include <utility>

#include "ground.h"
#include "ground_pivot.h"
#include "internal.h"
#include "services/kiln_caps.h"

namespace kcc {
namespace {

constexpr KilnStr kInput = {"ActorInput", 10};
constexpr KilnStr kRequired[] = {{"Actor", 5}, {"DynamicLocomotion", 17}, {"MovementCollider", 16}};
constexpr uint64_t kFlying = uint64_t{1} << 39;  // reflection guard

const KilnWorldApi* world = nullptr;
KilnHandle program = 0;
uint32_t input_hash = 0, required_hashes[std::size(kRequired)]{};
int32_t input_slot = -1, read_slots[std::size(kRequired)]{};
GroundLayout layout{};
bool registered = false;
uint32_t last_reason = KILN_CAP_REASON_SESSION;
uint64_t active_epoch = 0, current_step = 0;  // change at the Pre job barrier
std::mutex feed_mu;
GroundFeeds queued;
GroundFeeds applied;
std::unordered_set<KilnOwner> warned_pivot;
std::atomic<bool> has_work{false};

bool has_input(KilnEntity entity) {
    uint32_t size = 0;
    return world->component(entity, input_hash, &size) && size >= layout.input.size;
}

bool has_ground_actor(const void* actor, uint32_t size) {
    if (!actor || size < g_layout.actor_state + sizeof(uint64_t)) return false;
    uint64_t flags;
    std::memcpy(&flags, static_cast<const uint8_t*>(actor) + g_layout.actor_state, sizeof flags);
    const uint64_t ready = uint64_t{1} << g_layout.bit_ready;
    const uint64_t dead = uint64_t{1} << g_layout.bit_dead;
    return (flags & (ready | dead | kFlying)) == ready;
}

bool has_authority(const GroundFeed& f) {
    return f.body.world_epoch == active_epoch && !world_stopping(active_epoch) &&
           g_broker->with_ground_authority(f.owner, f.lease, f.body, f.sequence);
}

// A busy incarnation ledger can deny a write without revoking the lease.
// Use the published transition only to track cleanup. drive() still checks lifetime.
bool same_transition(const GroundFeed& f) {
    KilnControlState state{};
    state.size = sizeof state;
    return f.body.world_epoch == active_epoch && !world_stopping(active_epoch) &&
           g_broker->query(f.lease, &state) == KILN_OK && state.lease_state == KILN_CONTROL_ACTIVE &&
           state.winning_lease == f.lease && state.transition_sequence == f.sequence;
}

struct GroundWrite {
    uint8_t* data;
    uint32_t size;
    const GroundFeed& feed;
};

bool apply(void* arg) {
    const auto& write = *static_cast<const GroundWrite*>(arg);
    return !world_stopping(write.feed.body.world_epoch) &&
           write_ground(write.data, write.size, layout, write.feed.command);
}

bool drive(KilnProgramCtx* ctx, uint64_t* iter, const GroundFeed& f) {
    if (!has_authority(f) || flight_owns_body(f.body.entity)) return false;
    uint32_t size = 0;
    const auto* actor = world->read_other(ctx, iter[read_slots[0]], f.body.entity, &size);
    if (!has_ground_actor(actor, size)) return false;
    for (size_t i = 1; i < std::size(read_slots); ++i)
        if (!world->read_other(ctx, iter[read_slots[i]], f.body.entity, nullptr)) return false;
    auto* data = static_cast<uint8_t*>(world->write_other(ctx, iter[input_slot], f.body.entity, &size));
    if (!data || size < layout.input.size) return false;
    GroundWrite write{data, size, f};
    const bool written = g_broker->with_ground_authority(f.owner, f.lease, f.body, f.sequence, &apply, &write);
    if (written && f.jump) ground_jump_queue(f.owner, f.body, f.lease, f.sequence);
    if (written) ground_pivot_order(f.body.entity, f.command.pivot);
    return written;
}

void KILN_CALL each(KilnProgramCtx* ctx, uint64_t* iter, KilnEntity, void*) {
    if (!has_work.load(std::memory_order_acquire)) return;
    // Submission is at a tick boundary. Release the queue lock before an ECS access.
    GroundFeeds next;
    {
        std::lock_guard lock(feed_mu);
        next.swap(queued);
        // A submit after this drain must be able to wake the next step.
        has_work.store(false, std::memory_order_release);
    }
    std::erase_if(next, [](const auto& item) { return !current_ground_command(item.second.submitted, current_step); });
    // A take-off at a run: until the engine flies, the newest order goes on, so no step is without a driver. An order to
    // stand is none: a ride seat gives one in every step in which the mod steers, and the run would brake.
    for (const auto& [entity, prev] : applied) {
        const auto it = next.find(entity);
        if (it != next.end() && (it->second.command.speed || it->second.sequence != prev.sequence)) continue;
        if (!flight_entering(entity)) continue;
        auto held = prev;
        held.jump = false;
        next.insert_or_assign(entity, held);
    }
    settle_ground_feeds(next, applied, [&](const GroundFeed& f) { return drive(ctx, iter, f); }, same_transition);
    applied.swap(next);
    if (!applied.empty()) has_work.store(true, std::memory_order_release);
}

}  // namespace

bool ground_program_register(const KilnWorldApi* w, std::string* why) {
    world = w;
    if (!world->read_other || world->header.size < offsetof(KilnWorldApi, write_other) + sizeof(world->write_other) ||
        !world->write_other) {
        *why = "kiln.world lacks other-entity component access";
        return false;
    }
    layout = GroundLayout{{g_layout.input_size, g_layout.input_local_move, g_layout.input_world_move, g_layout.input_speed},
                          g_layout.input_look};
    KilnProgramDesc d{};
    d.size = sizeof d;
    d.flags = KILN_PROGRAM_SYSTEM | KILN_PROGRAM_HOST_ONLY;
    d.name = KilnStr{"kiln_ground_drive", 17};
    d.each = &each;
    d.other_read = KilnNames{kRequired, std::size(kRequired), 0};
    d.other_write = KilnNames{&kInput, 1, 0};
    if (world->register_program(g_owner, &d, &program) != KILN_OK || !program) {
        *why = "kiln.world refused the ground drive program";
        return false;
    }
    input_hash = world->component_hash(kInput);
    input_slot = world->program_slot(program, KILN_SLOT_OTHER_WRITE, kInput);
    if (!input_hash || input_slot < 0) {
        world->unregister_program(program);
        program = 0;
        *why = "the ground drive program has no ActorInput write slot";
        return false;
    }
    for (size_t i = 0; i < std::size(kRequired); ++i) {
        required_hashes[i] = world->component_hash(kRequired[i]);
        read_slots[i] = world->program_slot(program, KILN_SLOT_OTHER_READ, kRequired[i]);
        if (!required_hashes[i] || read_slots[i] < 0) {
            world->unregister_program(program);
            program = 0;
            *why = "the ground drive program lacks a required body component";
            return false;
        }
    }
    registered = true;
    return true;
}

void ground_program_update(uint64_t epoch, uint32_t broker_id, uint64_t step) {
    if (!registered) return;
    current_step = step;
    KilnProgramInfo info{};
    info.size = sizeof info;
    const bool reported = world->program_info(program, &info) == KILN_OK;
    const bool covered = ground_lifetime_ready();
    const bool usable = covered && epoch && step && broker_id && reported &&
                        info.state == KILN_PROGRAM_ACTIVE && info.engine_id > broker_id;
    if (usable && active_epoch == epoch) return;
    if (active_epoch) {
        std::lock_guard lock(feed_mu);
        if (!usable && active_epoch == epoch) {
            // The feed can no longer neutralize a body in this world. Releasing returns it through broker recovery.
            for (const auto& [_, f] : applied)
                if (same_transition(f)) g_broker->stop_ground(f.owner, f.lease);
            for (const auto& [_, f] : queued)
                if (same_transition(f)) g_broker->stop_ground(f.owner, f.lease);
        }
        applied.clear();
        queued.clear();
        warned_pivot.clear();
        has_work.store(false, std::memory_order_release);
    }
    active_epoch = usable ? epoch : 0;
    if (usable) {
        last_reason = KILN_CAP_REASON_NONE;
        ground_report(last_reason, "");
        logf(KILN_LOG_INFO, "ground drive program #%u follows creature control broker #%u", info.engine_id, broker_id);
    } else {
        const uint32_t reason = !covered || (epoch && (!reported || info.state != KILN_PROGRAM_PENDING))
            ? KILN_CAP_REASON_FAULTED : KILN_CAP_REASON_SESSION;
        if (last_reason == reason) return;
        last_reason = reason;
        ground_report(reason, !covered ? "EntityLifetimeUnverified: the entity lifetime ledger stopped" :
            reason == KILN_CAP_REASON_FAULTED
            ? "ground drive program is unavailable or out of order (see kiln.log)"
            : "awaiting a server world with ordered creature control programs");
    }
}

bool ground_shape(KilnEntity entity) {
    if (!registered || !has_input(entity)) return false;
    for (const auto hash : required_hashes)
        if (!world->component(entity, hash, nullptr)) return false;
    return true;
}

bool ground_ready(uint64_t epoch) {
    return epoch && epoch == active_epoch && !world_stopping(epoch) && ground_lifetime_ready();
}

KilnResult ground_submit(KilnOwner owner, const KilnGroundDriveCommand* q, uint32_t* result) {
    constexpr uint32_t kFirstSize = offsetof(KilnGroundDriveCommand, pivot);  // before 0.2.0-dev.33.28
    if (!result || !q || q->size < kFirstSize || q->reserved || q->body.reserved || q->jump > 1 || !owner)
        return KILN_ERR_INVALID_ARGUMENT;
    const bool can_pivot = q->size >= sizeof *q;
    if (can_pivot && (!std::isfinite(q->pivot) || q->reserved2)) return KILN_ERR_INVALID_ARGUMENT;
    GroundFeed f{owner, q->body, q->lease, q->transition_sequence, current_step, {}, q->jump != 0};
    if (!prepare_ground(q->move_x, q->move_z, q->look_x, q->look_z, q->gait, &f.command))
        return KILN_ERR_INVALID_ARGUMENT;
    if (can_pivot) {
        f.command.pivot = q->pivot;
        if (std::abs(q->pivot) > kMaxPivot) {
            bool warn = false;
            {
                std::lock_guard lock(feed_mu);
                warn = warned_pivot.insert(owner).second;
            }
            if (warn)
                logf(KILN_LOG_WARN,
                     "ground drive pivot %.6g m is outside the tested -%.0f..%.0f m range; a far pivot can sweep the body rapidly into geometry",
                     q->pivot, kMaxPivot, kMaxPivot);
        }
    }
    *result = KILN_GROUND_UNAVAILABLE;
    if (!ground_ready(active_epoch)) return KILN_OK;
    *result = KILN_GROUND_NO_AUTHORITY;
    if (!has_authority(f)) return KILN_OK;
    *result = KILN_GROUND_UNSUPPORTED_BODY;
    if (flight_owns_body(q->body.entity) || !has_input(q->body.entity)) return KILN_OK;
    uint32_t size = 0;
    const auto* actor = world->component(q->body.entity, required_hashes[0], &size);
    if (!has_ground_actor(actor, size)) return KILN_OK;
    for (size_t i = 1; i < std::size(required_hashes); ++i)
        if (!world->component(q->body.entity, required_hashes[i], nullptr)) return KILN_OK;
    if (f.jump && !ground_jump_supported(f.body.entity)) {
        *result = KILN_GROUND_JUMP_UNAVAILABLE;
        return KILN_OK;
    }
    if (f.command.pivot && !ground_pivot_ready()) {
        *result = KILN_GROUND_PIVOT_UNAVAILABLE;
        return KILN_OK;
    }
    std::lock_guard lock(feed_mu);
    queued.insert_or_assign(f.body.entity, f);
    has_work.store(true, std::memory_order_release);
    *result = KILN_GROUND_QUEUED;
    return KILN_OK;
}

}  // namespace kcc

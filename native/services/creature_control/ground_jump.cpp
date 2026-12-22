// SPDX-License-Identifier: MIT
// gate: binder creatureState (the active control lease's jump at kiln.world's checked actor_jump slice)
#include <algorithm>
#include <array>
#include <string_view>

#include "ground_jump.h"
#include "internal.h"
#include "services/kiln_caps.h"

namespace kcc {
namespace {

constexpr KilnStr kProgram{"actor_jump", 10};
constexpr uint32_t kContract = 0x334e9f22;  // verified server/client descriptor for the named jump consumer
constexpr GroundJumpLayout kLayout{};
// Remaining required components of the verified actor_jump descriptor, beyond the ground-drive checks.
constexpr KilnStr kPhysics[] = {{"CurrentTransform", 16}, {"Gravity", 7}, {"InertialFrame", 13},
                                {"Movement", 8}, {"Velocity", 8}};

struct Pending {
    KilnOwner owner;
    KilnControlBodyKey key;
    KilnHandle lease;
    uint64_t sequence;
    uint64_t written_at;
};

const KilnWorldApi* world = nullptr;
KilnHandle wrap = 0;
uint64_t epoch = 0, step = 0;  // Pre and the engine's job barrier establish their lifetime
int64_t ecs_time = 0;
int32_t actor_slot = -1, input_slot = -1;
uint32_t collider_config_hash = 0;
uint32_t physics_hashes[std::size(kPhysics)]{};
bool active = false, incompatible_program = false;
enum class SliceFailure : uint32_t { None, Actor, Input, Tracker, Iterate, Cleanup, Original };
std::atomic<SliceFailure> incompatible_slice{SliceFailure::None};
uint32_t reason = KILN_CAP_REASON_SESSION;
std::mutex pending_mu;
std::unordered_map<KilnEntity, Pending> pending;
std::atomic<bool> has_pending{false};

void slice_failed(SliceFailure failure) {
    auto unset = SliceFailure::None;
    incompatible_slice.compare_exchange_strong(unset, failure, std::memory_order_acq_rel);
}

void status(uint32_t why, const std::string& text) {
    if (why == reason) return;
    reason = why;
    jump_report(why, text);
}

struct JumpWrite {
    uint8_t* input;
    uint32_t size;
    uint64_t flags;
};

bool apply(void* arg) {
    const auto& write = *static_cast<const JumpWrite*>(arg);
    return !world_stopping(epoch) && write_ground_jump(write.input, write.size, kLayout, write.flags, ecs_time);
}

struct JumpSlice {
    KilnGameSlice* slice;
    std::array<KilnEntity, KILN_CONTROL_MAX_BODIES> written;
    size_t count = 0;
};

uint32_t KILN_CALL submit_jump(uint64_t* iter, uint32_t, KilnEntity entity, void* user) {
    auto& job = *static_cast<JumpSlice*>(user);
    auto* slice = job.slice;
    if (job.count >= job.written.size()) return 1;
    Pending request{};
    {
        std::lock_guard lock(pending_mu);
        if (auto entry = pending.find(entity); entry != pending.end() && entry->second.written_at + 1 == slice->step) {
            request = entry->second;
            pending.erase(entry);
            has_pending.store(!pending.empty(), std::memory_order_release);
        }
    }
    // A creature that takes off at a run doesn't jump as well: the rider's press meant the take-off.
    if (!request.lease || flight_owns_body(entity) || flight_entering(entity) ||
        !g_broker->with_ground_authority(request.owner, request.lease, request.key, request.sequence)) return 0;
    uint32_t n = 0;
    const auto* actor = static_cast<const uint8_t*>(world->game_slice_slot(slice, iter, KILN_GAME_LIST_WRITE,
                                                                          actor_slot, &n, nullptr));
    if (!actor || (n && (n < g_layout.actor_state + sizeof(uint64_t) || n <= g_layout.actor_play_state))) {
        slice_failed(SliceFailure::Actor);
        return 0;
    }
    if (actor[g_layout.actor_play_state] & (1u << g_layout.bit_active)) return 0;
    uint64_t flags;
    std::memcpy(&flags, actor + g_layout.actor_state, sizeof flags);
    uint8_t writable = 0;
    auto* input = static_cast<uint8_t*>(world->game_slice_slot(slice, iter, KILN_GAME_LIST_WRITE, input_slot, &n, &writable));
    if (!input || !writable || (n && n < kLayout.input_size)) {
        slice_failed(SliceFailure::Input);
        return 0;
    }
    if (input[kLayout.type] != kLayout.invalid) return 0;
    const auto marked = world->game_slice_mark(slice, iter, KILN_GAME_LIST_WRITE, input_slot);
    // Native actor_jump also writes this ephemeral input when its optional per-slice change tracker is absent.
    // The named write slot and the independent ActorInput layout guard must still be valid.
    if (marked != KILN_OK && marked != KILN_ERR_UNAVAILABLE) {
        slice_failed(SliceFailure::Tracker);
        return 0;
    }
    JumpWrite write{input, n ? n : kLayout.input_size, flags};
    if (g_broker->with_ground_authority(request.owner, request.lease, request.key, request.sequence, &apply, &write))
        job.written[job.count++] = entity;
    return 0;
}

uint32_t KILN_CALL clear_unconsumed_jump(uint64_t* iter, uint32_t, KilnEntity entity, void* user) {
    const auto& job = *static_cast<const JumpSlice*>(user);
    const auto end = job.written.begin() + job.count;
    if (std::find(job.written.begin(), end, entity) == end) return 0;
    uint32_t size = 0;
    uint8_t writable = 0;
    auto* input = static_cast<uint8_t*>(world->game_slice_slot(job.slice, iter, KILN_GAME_LIST_WRITE,
                                                              input_slot, &size, &writable));
    if (!input || !writable) {
        slice_failed(SliceFailure::Cleanup);
        return 1;
    }
    if (pending_ground_jump(input, size ? size : kLayout.input_size, kLayout, ecs_time)) {
        // The Before write already marked this same slice record. Clear only the pulse the body let us set.
        input[kLayout.type] = kLayout.invalid;
    }
    return 0;
}

bool slice_has_intent(KilnGameSlice* slice) {
    if (!active || !has_pending.load(std::memory_order_acquire) || slice->world_kind != KILN_WORLD_SERVER ||
        !slice->count || !slice->entity_ids || slice->step != step || world_stopping(epoch)) return false;
    // Skip unrelated slices without walking their component iterators.
    std::lock_guard lock(pending_mu);
    const auto* ids = reinterpret_cast<const uint8_t*>(slice->entity_ids);
    for (uint32_t i = 0; i < slice->count; ++i) {
        KilnEntity id;
        std::memcpy(&id, ids + static_cast<size_t>(i) * slice->entity_stride, sizeof id);
        if (const auto it = pending.find(id); it != pending.end() && it->second.written_at + 1 == step) return true;
    }
    return false;
}

void KILN_CALL around_jump(KilnGameSlice* slice, void*) {
    if (!slice_has_intent(slice)) {
        world->game_slice_run_original(slice);
        return;
    }
    JumpSlice job{slice, {}};
    const auto prepared = world->game_slice_iterate(slice, &submit_jump, &job);
    const auto ran = world->game_slice_run_original(slice);
    // A completed engine update usually consumed the request. It cannot carry over to a later lease or step.
    const auto finished = job.count ? world->game_slice_iterate(slice, &clear_unconsumed_jump, &job) : KILN_OK;
    if (prepared != KILN_OK) slice_failed(SliceFailure::Iterate);
    if (ran != KILN_OK) slice_failed(SliceFailure::Original);
    if (finished != KILN_OK) slice_failed(SliceFailure::Cleanup);
}

bool resolve_program(int32_t program) {
    uint32_t contract = 0;
    if (world->game_program_contract(KILN_WORLD_SERVER, program, &contract, nullptr, 0, nullptr) != KILN_OK ||
        contract != kContract) return false;
    KilnStr names[8]{};
    const int32_t count = world->game_program_list(KILN_WORLD_SERVER, program, KILN_GAME_LIST_WRITE, names, std::size(names));
    if (count < 0 || count > static_cast<int32_t>(std::size(names))) return false;
    actor_slot = input_slot = -1;
    for (int32_t i = 0; i < count; ++i) {
        const std::string_view name(names[i].ptr, names[i].len);
        if (name == "Actor") actor_slot = i;
        if (name == "ActorInput") input_slot = i;
    }
    return actor_slot >= 0 && input_slot >= 0;
}

}  // namespace

bool ground_jump_init(const KilnWorldApi* w) {
    if (!has_template_component_api(w) ||
        !w->game_program_find || !w->game_program_list || !w->game_program_contract ||
        !w->game_program_wrap || !w->game_program_unwrap || !w->game_wrap_info || !w->game_slice_iterate ||
        !w->game_slice_slot || !w->game_slice_mark || !w->game_slice_run_original) return false;
    collider_config_hash = w->component_hash(KilnStr{"MovementColliderConfig", 22});
    if (!collider_config_hash) return false;
    for (size_t i = 0; i < std::size(kPhysics); ++i) {
        physics_hashes[i] = w->component_hash(kPhysics[i]);
        if (!physics_hashes[i]) return false;
    }
    world = w;
    return true;
}

void ground_jump_pre(uint64_t next_epoch, const KilnTickInfo* tick) {
    if (!world) return;
    if (epoch != next_epoch) {
        if (wrap) world->game_program_unwrap(wrap);
        wrap = 0;
        incompatible_program = false;
        incompatible_slice.store(SliceFailure::None, std::memory_order_release);
        epoch = next_epoch;
        std::lock_guard lock(pending_mu);
        pending.clear();
        has_pending.store(false, std::memory_order_release);
    }
    active = false;
    if (!epoch || !tick) {
        status(KILN_CAP_REASON_SESSION, "awaiting an active server ground program");
        return;
    }
    step = tick->step;
    ecs_time = tick->clock && tick->clock_period > 0 && tick->clock_period <= INT64_MAX / tick->clock
        ? tick->clock_period * tick->clock : 0;
    if (has_pending.load(std::memory_order_acquire)) {
        std::lock_guard lock(pending_mu);
        std::erase_if(pending, [&](const auto& item) { return item.second.written_at + 1 < step; });
        has_pending.store(!pending.empty(), std::memory_order_release);
    }
    if (incompatible_program) return;
    const auto failure = incompatible_slice.load(std::memory_order_acquire);
    if (!wrap) {
        const int32_t program = world->game_program_find(KILN_WORLD_SERVER, kProgram);
        if (program < 0) {
            if (reason != KILN_CAP_REASON_SESSION)
                status(KILN_CAP_REASON_SESSION, "awaiting the native jump program in this server world");
            return;
        }
        if (!resolve_program(program) || world->game_program_wrap(g_owner, KILN_WORLD_SERVER, program, KILN_WRAP_REPLACE,
                                                                  0, &around_jump, nullptr, &wrap) != KILN_OK) {
            incompatible_program = true;
            status(KILN_CAP_REASON_SYMBOL_MISSING, "the native jump consumer or its checked writable slots are unavailable");
            return;
        }
    }
    KilnGameWrapInfo info{};
    info.size = sizeof info;
    if (world->game_wrap_info(wrap, &info) != KILN_OK || info.disabled || info.gone || info.state == KILN_WRAP_REFUSED ||
        info.state == KILN_WRAP_REMOVED) {
        status(KILN_CAP_REASON_FAULTED, "the native jump stage is unavailable");
        return;
    }
    if (failure != SliceFailure::None || std::string_view(info.detail).starts_with("no slot view")) {
        status(KILN_CAP_REASON_FAULTED, "the native jump stage could not verify its write (stage " +
               std::to_string(static_cast<uint32_t>(failure)) + "): " + info.detail);
        return;
    }
    active = info.state == KILN_WRAP_ACTIVE && ecs_time > 0;
    if (active) status(KILN_CAP_REASON_NONE, "");
    else status(KILN_CAP_REASON_SESSION, "awaiting the checked jump stage and a usable server clock");
}

bool ground_jump_supported(KilnEntity entity) {
    if (!active) return false;
    if (!world->template_component(entity, collider_config_hash, nullptr)) return false;
    for (uint32_t hash : physics_hashes)
        if (!world->component(entity, hash, nullptr)) return false;
    return true;
}

void ground_jump_queue(KilnOwner owner, const KilnControlBodyKey& key, KilnHandle lease, uint64_t sequence) {
    if (!active || key.world_epoch != epoch) return;
    std::lock_guard lock(pending_mu);
    pending.insert_or_assign(key.entity, Pending{owner, key, lease, sequence, step});
    has_pending.store(true, std::memory_order_release);
}

}  // namespace kcc

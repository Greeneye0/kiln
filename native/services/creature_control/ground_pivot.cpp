// SPDX-License-Identifier: MIT
// gate: binder creatureState (an exact active control lease's turn at kiln.world's checked actor_rotation stage)
#include "ground_pivot.h"

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstring>
#include <mutex>
#include <string_view>
#include <unordered_map>

#include "internal.h"

namespace kcc {
namespace {

constexpr std::string_view kTurning = "actor_rotation", kMoved = "movement_vector";
constexpr std::string_view kTransform = "CurrentTransform", kLast = "LastTransform", kVector = "MovementVector", kNetwork = "NetworkMovementVelocity";
constexpr double kUnit = 4294967296.0;  // a world position is 32.32 fixed point
constexpr double kStill = 1e-5;         // metres in a step: the body stands

struct Point {
    int64_t x = 0, y = 0, z = 0;
};

struct Turn {
    double pivot = 0;
    double facing_x = 0, facing_z = 0;  // before the engine turned the body
    bool faced = false, moved = false;
    Point at;                           // before Kiln moved it
    double dx = 0, dz = 0;              // by how much
};

// Pre and the engine's job barrier establish the lifetime of these for the stages.
const KilnWorldApi* world = nullptr;
bool can_write = false, refused = false;  // refused: in this world
uint64_t epoch = 0, step = 0;
double steps_per_second = 60;
KilnHandle wraps[3]{};
int32_t transform_slot = -1, place_slot = -1, last_slot = -1, vector_slot = -1, network_slot = -1;

std::mutex turn_mu;
std::unordered_map<KilnEntity, Turn> turns, ordered;  // of this step, for the next one
std::atomic<bool> has_turns{false}, write_failed{false};

KilnStr str(std::string_view s) { return KilnStr{s.data(), s.size()}; }

// The heading alone: a body on the ground stands upright, and a nose or roll left from a flight doesn't move the point.
bool facing(const uint8_t* transform, double& x, double& z) {
    float q[4];
    std::memcpy(q, transform + g_layout.orientation, sizeof q);
    x = 2 * (double{q[0]} * q[2] + double{q[1]} * q[3]);
    z = 1 - 2 * (double{q[0]} * q[0] + double{q[1]} * q[1]);
    const double length = std::hypot(x, z);
    if (!std::isfinite(length) || length < 1e-3) return false;
    x /= length, z /= length;
    return true;
}

uint8_t* slot(KilnGameSlice* slice, const uint64_t* iter, int32_t list, int32_t index, uint32_t need) {
    uint32_t size = 0;
    uint8_t writable = 0;
    auto* p = static_cast<uint8_t*>(world->game_slice_slot(slice, iter, list, index, &size, &writable));
    return p && (!size || size >= need) && (writable || list != KILN_GAME_LIST_WRITE) ? p : nullptr;
}

// A slot without a change tracker on this build is written as the engine writes it.
bool mark(KilnGameSlice* slice, const uint64_t* iter, int32_t index) {
    const auto rc = world->game_slice_mark(slice, iter, KILN_GAME_LIST_WRITE, index);
    if (rc == KILN_OK || rc == KILN_ERR_UNAVAILABLE) return true;
    if (!write_failed.exchange(true)) logf(KILN_LOG_WARN, "turning about a pivot: the body can't be moved (%d)", static_cast<int>(rc));
    return false;
}

uint32_t KILN_CALL before_one(uint64_t* iter, uint32_t, KilnEntity entity, void* user) {
    const auto* transform = slot(static_cast<KilnGameSlice*>(user), iter, KILN_GAME_LIST_WRITE, transform_slot, g_layout.transform_size);
    std::lock_guard lock(turn_mu);
    const auto it = turns.find(entity);
    if (transform && it != turns.end()) it->second.faced = facing(transform, it->second.facing_x, it->second.facing_z);
    return 0;
}

uint32_t KILN_CALL after_one(uint64_t* iter, uint32_t, KilnEntity entity, void* user) {
    auto* slice = static_cast<KilnGameSlice*>(user);
    std::lock_guard lock(turn_mu);
    const auto it = turns.find(entity);
    if (it == turns.end() || !it->second.faced || it->second.moved) return 0;
    Turn& turn = it->second;
    auto* transform = slot(slice, iter, KILN_GAME_LIST_WRITE, transform_slot, g_layout.transform_size);
    double x, z;
    if (!transform || !facing(transform, x, z)) return 0;
    turn.dx = turn.pivot * (turn.facing_x - x), turn.dz = turn.pivot * (turn.facing_z - z);
    if (std::hypot(turn.dx, turn.dz) < 1e-6) return 0;
    Point at;
    std::memcpy(&at, transform + g_layout.position, sizeof at);
    // A pivot past any place (finite, so taken with a warning) moves nothing: the body turns about its feet, as the game
    // turns it, and its place is never wrapped around.
    const auto translate = [](int64_t& pos, double metres) {
        const double fixed = metres * kUnit;
        if (!(fixed >= -0x1p63 && fixed < 0x1p63)) return false;
        const int64_t delta = std::llround(fixed);
        if ((delta > 0 && pos > INT64_MAX - delta) || (delta < 0 && pos < INT64_MIN - delta)) return false;
        pos += delta;
        return true;
    };
    Point to = at;
    if (!translate(to.x, turn.dx) || !translate(to.z, turn.dz) || !mark(slice, iter, transform_slot)) return 0;
    turn.at = at;
    std::memcpy(transform + g_layout.position, &to, sizeof to);
    turn.moved = true;
    return 0;
}

uint32_t KILN_CALL moved_one(uint64_t* iter, uint32_t, KilnEntity entity, void* user) {
    auto* slice = static_cast<KilnGameSlice*>(user);
    std::lock_guard lock(turn_mu);
    const auto it = turns.find(entity);
    if (it == turns.end() || !it->second.moved) return 0;
    Turn& turn = it->second;
    turn.moved = turn.faced = false;
    const auto* transform = slot(slice, iter, KILN_GAME_LIST_READ, place_slot, g_layout.transform_size);
    const auto* last = slot(slice, iter, KILN_GAME_LIST_READ, last_slot, g_layout.transform_size);
    auto* vector = slot(slice, iter, KILN_GAME_LIST_WRITE, vector_slot, g_layout.vector_size);
    if (!transform || !last || !vector) return 0;
    Point now, before;
    std::memcpy(&now, transform + g_layout.position, sizeof now);
    std::memcpy(&before, last + g_layout.position, sizeof before);
    // A wall may have stopped the body on the way, or let it slide along: a body that stood before the turn went only
    // because of it, and of one that walks it is as much of the move as is left.
    double off_x = (static_cast<double>(now.x) - turn.at.x) / kUnit, off_z = (static_cast<double>(now.z) - turn.at.z) / kUnit;
    if (std::hypot(static_cast<double>(turn.at.x) - before.x, static_cast<double>(turn.at.z) - before.z) > kStill * kUnit) {
        off_x = std::clamp(off_x, std::min(turn.dx, 0.0), std::max(turn.dx, 0.0));
        off_z = std::clamp(off_z, std::min(turn.dz, 0.0), std::max(turn.dz, 0.0));
    }
    float velocity[3], moved[3];
    std::memcpy(velocity, vector + g_layout.moved_velocity, sizeof velocity);
    std::memcpy(moved, vector + g_layout.moved_by, sizeof moved);
    double along = 0, length = 0;
    for (int i = 0; i < 3; ++i) along += double{velocity[i]} * moved[i], length += double{moved[i]} * moved[i];
    const double per_second = length > 1e-8 ? along / length : steps_per_second;  // the engine's own, where it can be read
    const double off[3] = {off_x, 0, off_z};
    double speed = 0;
    for (int i = 0; i < 3; ++i) {
        moved[i] = static_cast<float>(moved[i] - off[i]);
        velocity[i] = static_cast<float>(velocity[i] - off[i] * per_second);
        if (std::abs(moved[i]) < kStill) moved[i] = velocity[i] = 0;  // rounding
        speed += double{velocity[i]} * velocity[i];
    }
    speed = std::sqrt(speed);
    if (!std::isfinite(speed) || !mark(slice, iter, vector_slot)) return 0;
    std::memcpy(vector + g_layout.moved_velocity, velocity, sizeof velocity);
    std::memcpy(vector + g_layout.moved_by, moved, sizeof moved);
    auto* network = slot(slice, iter, KILN_GAME_LIST_WRITE, network_slot, g_layout.network_size);
    if (!network || !mark(slice, iter, network_slot)) return 0;
    const float sent = static_cast<float>(speed);
    float direction[3]{};
    if (speed > 0)
        for (int i = 0; i < 3; ++i) direction[i] = static_cast<float>(velocity[i] / speed);
    std::memcpy(network + g_layout.network_speed, &sent, sizeof sent);
    std::memcpy(network + g_layout.network_direction, direction, sizeof direction);
    return 0;
}

template <KilnSliceEntityFn Each>
void KILN_CALL stage(KilnGameSlice* slice, void*) {
    if (!has_turns.load(std::memory_order_acquire) || slice->world_kind != KILN_WORLD_SERVER || !slice->count ||
        !slice->entity_ids || slice->entity_stride < sizeof(KilnEntity) || slice->step != step || world_stopping(epoch))
        return;
    {
        std::lock_guard lock(turn_mu);  // a slice without a body of ours isn't walked
        const auto* ids = reinterpret_cast<const uint8_t*>(slice->entity_ids);
        uint32_t i = 0;
        for (; i < slice->count; ++i) {
            KilnEntity id;
            std::memcpy(&id, ids + static_cast<size_t>(i) * slice->entity_stride, sizeof id);
            if (turns.contains(id)) break;
        }
        if (i == slice->count) return;
    }
    world->game_slice_iterate(slice, Each, slice);
}

int32_t find_slot(int32_t program, int32_t list, std::string_view name) {
    KilnStr names[16]{};
    const int32_t count = world->game_program_list(KILN_WORLD_SERVER, program, list, names, std::size(names));
    for (int32_t i = 0; i < std::min(count, static_cast<int32_t>(std::size(names))); ++i)
        if (std::string_view(names[i].ptr, names[i].len) == name) return i;
    return -1;
}

void unwrap() {
    for (KilnHandle& wrap : wraps) {
        if (wrap) world->game_program_unwrap(wrap);
        wrap = 0;
    }
}

bool refuse(const char* why) {
    unwrap();
    refused = true;
    logf(KILN_LOG_WARN, "turning about a pivot is off in this world: %s", why);
    return false;
}

}  // namespace

void ground_pivot_init(const KilnWorldApi* w, bool layout_ok) {
    world = w;
    can_write = layout_ok && w->header.size >= offsetof(KilnWorldApi, game_slice_mark) + sizeof(w->game_slice_mark) &&
                w->game_program_find && w->game_program_list && w->game_program_wrap && w->game_program_unwrap &&
                w->game_wrap_info && w->game_slice_iterate && w->game_slice_slot && w->game_slice_mark;
}

void ground_pivot_pre(uint64_t next_epoch, const KilnTickInfo* tick) {
    if (!can_write) return;
    std::lock_guard lock(turn_mu);
    if (next_epoch != epoch) {
        unwrap();
        refused = false;
        write_failed.store(false);
        ordered.clear();
        epoch = next_epoch;
    }
    step = tick ? tick->step : 0;
    if (tick && tick->clock_delta) steps_per_second = 60.0 / tick->clock_delta;
    turns.clear();
    turns.swap(ordered);
    has_turns.store(!turns.empty(), std::memory_order_release);
}

bool ground_pivot_ready() {
    if (!can_write || refused || !epoch) return false;
    if (wraps[0]) {
        for (const KilnHandle wrap : wraps) {
            KilnGameWrapInfo info{};
            info.size = sizeof info;
            if (world->game_wrap_info(wrap, &info) != KILN_OK || info.disabled || info.gone ||
                info.state == KILN_WRAP_REFUSED || info.state == KILN_WRAP_REMOVED ||
                std::string_view(info.detail).starts_with("no slot view"))
                return refuse(info.detail[0] ? info.detail : "a stage stopped");
        }
        return true;
    }
    const int32_t turning = world->game_program_find(KILN_WORLD_SERVER, str(kTurning));
    const int32_t moved = world->game_program_find(KILN_WORLD_SERVER, str(kMoved));
    if (turning < 0 || moved < 0) return false;  // not in this world yet: the next call asks again
    transform_slot = find_slot(turning, KILN_GAME_LIST_WRITE, kTransform);
    place_slot = find_slot(moved, KILN_GAME_LIST_READ, kTransform);
    last_slot = find_slot(moved, KILN_GAME_LIST_READ, kLast);
    vector_slot = find_slot(moved, KILN_GAME_LIST_WRITE, kVector);
    network_slot = find_slot(moved, KILN_GAME_LIST_WRITE, kNetwork);
    if (transform_slot < 0 || place_slot < 0 || last_slot < 0 || vector_slot < 0 || network_slot < 0)
        return refuse("the game's turning or moving step doesn't declare what Kiln needs");
    const struct {
        int32_t program, when;
        KilnWrapStageFn run;
    } stages[] = {{turning, KILN_WRAP_BEFORE, &stage<&before_one>},
                  {turning, KILN_WRAP_AFTER, &stage<&after_one>},
                  {moved, KILN_WRAP_AFTER, &stage<&moved_one>}};
    for (size_t i = 0; i < std::size(stages); ++i)
        if (world->game_program_wrap(g_owner, KILN_WORLD_SERVER, stages[i].program, stages[i].when, 0, stages[i].run, nullptr,
                                     &wraps[i]) != KILN_OK) {
            wraps[i] = 0;
            return refuse("a stage on the game's turning or moving step was refused");
        }
    return true;
}

void ground_pivot_order(KilnEntity entity, float metres) {
    if (!metres || !wraps[0]) return;
    std::lock_guard lock(turn_mu);
    Turn turn;
    turn.pivot = metres;
    ordered.insert_or_assign(entity, turn);
}

void ground_pivot_reset_for_test() {
    std::lock_guard lock(turn_mu);
    if (world) unwrap();
    world = nullptr;
    can_write = refused = false;
    epoch = step = 0;
    turns.clear();
    ordered.clear();
    has_turns.store(false);
    write_failed.store(false);
}

}  // namespace kcc

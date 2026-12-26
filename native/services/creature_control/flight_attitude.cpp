// SPDX-License-Identifier: MIT
// gate: binder creatureState (an exact active control lease's attitude at kiln.world's checked actor_rotation stage)
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstring>
#include <mutex>
#include <string_view>
#include <unordered_map>

#include "flight_attitude.h"
#include "internal.h"

namespace kcc {
namespace {

constexpr KilnStr kProgram{"actor_rotation", 14};
constexpr KilnStr kTransform{"CurrentTransform", 16};
// Per 1/60 s: 90 degrees a second, which a rider sees as levelling out. The engine takes a nose back four times as fast, so
// the stage goes on from the angles Kiln wrote last, not from what it finds.
constexpr double kLevelStep = 1.5 * 3.14159265358979323846 / 180;
// Without an order a body keeps its last nose and roll for one step, and for 0.1 s of short ones, before it levels out. A
// lease that goes back to its older one (a ride's end) loses the orders of one step: a rider seated away from the feet was
// carried up to 0.6 m into the ground in it.
constexpr uint32_t kHold = 6;  // clocks of 1/60 s
constexpr double kUpright = 1e-4;  // radians

struct Body {
    uint32_t incarnation = 0;
    bool live = false;     // the same body is still there in this step
    bool ordered = false;  // this step writes `order`
    bool tilted = false;   // Kiln wrote a tilt, and the body isn't upright yet
    uint32_t idle = 0;     // clocks that passed without an order before this step
    float order[4]{};
    double nose = 0, roll = 0;  // of what was written last, radians
    uint64_t written = 0;       // the step of that write
};

// Pre and the engine's job barrier establish the lifetime of these for the stage.
const KilnWorldApi* world = nullptr;
uint32_t transform_hash = 0;
bool can_write = false;
uint64_t epoch = 0, step = 0;
uint32_t clocks = 0;  // of this step
double level_by = 0;
KilnHandle wrap = 0;
int32_t transform_slot = -1;
bool wanted = false, refused = false;  // of this world

std::mutex tilt_mu;  // the Pre takes it inside the flight controller's lock; the stage takes it alone
std::unordered_map<KilnEntity, Body> bodies;
std::atomic<bool> has_bodies{false}, write_failed{false};

// Heading about +Y, then the nose (positive: down), then the roll.
struct Angles {
    double heading, nose, roll;
};

Angles angles_of(const float (&q)[4]) {
    const double x = q[0], y = q[1], z = q[2], w = q[3];
    const double sin_nose = 2 * (x * w - y * z);
    const double right_y = 2 * (x * y + z * w), up_y = 1 - 2 * (x * x + z * z);
    const double cos_nose = std::hypot(right_y, up_y);
    const double nose = std::atan2(sin_nose, cos_nose);
    if (cos_nose > 1e-4)
        return {std::atan2(2 * (x * z + y * w), 1 - 2 * (x * x + y * y)), nose, std::atan2(right_y, up_y)};
    // Straight down or up, the facing is where the body's right side still tells it.
    const double right_x = 1 - 2 * (y * y + z * z), up_x = 2 * (x * y - z * w);
    return {std::atan2(sin_nose > 0 ? up_x : -up_x, right_x), nose, 0};
}

void compose(const Angles& a, float (&q)[4]) {
    const double sh = std::sin(a.heading / 2), ch = std::cos(a.heading / 2);
    const double sn = std::sin(a.nose / 2), cn = std::cos(a.nose / 2);
    const double sr = std::sin(a.roll / 2), cr = std::cos(a.roll / 2);
    const double x = sn * cr, y = -sn * sr, z = cn * sr, w = cn * cr;  // nose, then roll
    q[0] = static_cast<float>(ch * x + sh * z);
    q[1] = static_cast<float>(ch * y + sh * w);
    q[2] = static_cast<float>(ch * z - sh * x);
    q[3] = static_cast<float>(ch * w - sh * y);
}

double towards_upright(double angle) { return std::abs(angle) <= level_by + kUpright ? 0 : angle - std::copysign(level_by, angle); }

uint32_t KILN_CALL turn_one(uint64_t* iter, uint32_t, KilnEntity entity, void* user) {
    auto* slice = static_cast<KilnGameSlice*>(user);
    std::lock_guard lock(tilt_mu);
    const auto found = bodies.find(entity);
    if (found == bodies.end() || !found->second.live || found->second.written == step) return 0;
    Body& body = found->second;
    uint32_t size = 0;
    uint8_t writable = 0;
    auto* transform = static_cast<uint8_t*>(
        world->game_slice_slot(slice, iter, KILN_GAME_LIST_WRITE, transform_slot, &size, &writable));
    KilnResult marked = KILN_ERR_NOT_FOUND;
    if (transform && writable && (!size || size >= g_layout.orientation + sizeof body.order))
        marked = world->game_slice_mark(slice, iter, KILN_GAME_LIST_WRITE, transform_slot);
    // A slot without a change tracker on this build is written as the engine writes it.
    if (marked != KILN_OK && marked != KILN_ERR_UNAVAILABLE) {
        if (!write_failed.exchange(true)) logf(KILN_LOG_WARN, "flight attitude: the body's rotation can't be written");
        return 0;
    }
    float q[4];
    std::memcpy(q, transform + g_layout.orientation, sizeof q);
    if (body.ordered) {
        std::memcpy(q, body.order, sizeof q);
        const Angles a = angles_of(q);
        body.nose = a.nose, body.roll = a.roll;
    } else {
        if (body.idle >= kHold) body.nose = towards_upright(body.nose), body.roll = towards_upright(body.roll);
        compose({angles_of(q).heading, body.nose, body.roll}, q);
    }
    body.tilted = std::abs(body.nose) > kUpright || std::abs(body.roll) > kUpright;
    body.written = step;
    std::memcpy(transform + g_layout.orientation, q, sizeof q);
    return 0;
}

void KILN_CALL after_turning(KilnGameSlice* slice, void*) {
    if (!has_bodies.load(std::memory_order_acquire) || slice->world_kind != KILN_WORLD_SERVER || !slice->count ||
        !slice->entity_ids || slice->entity_stride < sizeof(KilnEntity) || slice->step != step || world_stopping(epoch))
        return;
    {
        std::lock_guard lock(tilt_mu);  // a slice without a body of ours isn't walked
        const auto* ids = reinterpret_cast<const uint8_t*>(slice->entity_ids);
        uint32_t i = 0;
        for (; i < slice->count; ++i) {
            KilnEntity id;
            std::memcpy(&id, ids + static_cast<size_t>(i) * slice->entity_stride, sizeof id);
            if (bodies.contains(id)) break;
        }
        if (i == slice->count) return;
    }
    world->game_slice_iterate(slice, &turn_one, slice);
}

}  // namespace

bool unit_rotation(const float (&q)[4]) {
    double sum = 0;
    for (const float n : q) sum += double{n} * n;
    return std::isfinite(sum) && std::abs(sum - 1) <= 0.002;
}

void normalize_rotation(float (&q)[4]) {
    double sum = 0;
    for (const float n : q) sum += double{n} * n;
    const double length = std::sqrt(sum);
    for (float& n : q) n = static_cast<float>(n / length);
}

void attitude_init(const KilnWorldApi* w, bool layout_ok) {
    world = w;
    transform_hash = layout_ok ? w->component_hash(kTransform) : 0;
    can_write = transform_hash &&
                w->header.size >= offsetof(KilnWorldApi, game_slice_mark) + sizeof(w->game_slice_mark) &&
                w->game_program_find && w->game_program_list && w->game_program_wrap && w->game_program_unwrap &&
                w->game_slice_iterate && w->game_slice_slot && w->game_slice_mark;
}

void attitude_pre(uint64_t next_epoch, const KilnTickInfo* tick, const KilnWorldLifetimeInternalApi* ledger) {
    std::lock_guard lock(tilt_mu);
    if (next_epoch != epoch) {
        if (wrap) world->game_program_unwrap(wrap);
        wrap = 0;
        wanted = refused = false;
        write_failed.store(false);
        bodies.clear();
        epoch = next_epoch;
    }
    step = tick ? tick->step : 0;
    const uint32_t passed = clocks;
    clocks = tick ? std::min<uint32_t>(tick->clock_delta, 12) : 0;
    level_by = clocks * kLevelStep;
    for (auto it = bodies.begin(); it != bodies.end();) {
        Body& body = it->second;
        uint32_t incarnation = 0;
        const auto rc = ledger && ledger->current ? ledger->current(it->first, &incarnation) : KILN_ERR_UNAVAILABLE;
        if (!body.tilted || rc == KILN_ERR_NOT_FOUND || (rc == KILN_OK && incarnation != body.incarnation)) {
            it = bodies.erase(it);
            continue;
        }
        body.idle = body.ordered ? 0 : std::min(body.idle + passed, kHold);
        body.ordered = false;
        body.live = rc == KILN_OK;  // unknown: kept, not written
        ++it;
    }
    has_bodies.store(!bodies.empty(), std::memory_order_release);
}

void attitude_order(KilnEntity entity, uint32_t incarnation, const float (&q)[4]) {
    if (!can_write || refused) return;
    std::lock_guard lock(tilt_mu);
    Body& body = bodies[entity];
    if (body.incarnation != incarnation) body = Body{incarnation};
    body.live = body.ordered = true;
    std::memcpy(body.order, q, sizeof body.order);
    wanted = true;
    has_bodies.store(true, std::memory_order_release);
}

void attitude_commit() {
    if (!wanted || wrap || refused || !epoch) return;
    const int32_t program = world->game_program_find(KILN_WORLD_SERVER, kProgram);
    if (program < 0) return;  // not in this world yet: the next order asks again
    KilnStr names[8]{};
    const int32_t count = world->game_program_list(KILN_WORLD_SERVER, program, KILN_GAME_LIST_WRITE, names, std::size(names));
    transform_slot = -1;
    for (int32_t i = 0; i < std::min(count, static_cast<int32_t>(std::size(names))); ++i)
        if (std::string_view(names[i].ptr, names[i].len) == std::string_view(kTransform.ptr, kTransform.len)) transform_slot = i;
    if (transform_slot >= 0 && world->game_program_wrap(g_owner, KILN_WORLD_SERVER, program, KILN_WRAP_AFTER, 0,
                                                        &after_turning, nullptr, &wrap) == KILN_OK)
        return;
    wrap = 0;
    refused = true;
    logf(KILN_LOG_WARN, "flight attitude is off in this world: no stage on actor_rotation with its CurrentTransform write");
}

void attitude_want() {
    if (can_write && !refused) wanted = true;
}

bool attitude_turns() { return wrap && !write_failed.load(std::memory_order_relaxed); }

void attitude_read(KilnEntity entity, float (&out)[4]) {
    if (!transform_hash) return;
    uint32_t size = 0;
    const auto* transform = static_cast<const uint8_t*>(world->component(entity, transform_hash, &size));
    if (transform && size >= g_layout.orientation + sizeof out)
        std::memcpy(out, transform + g_layout.orientation, sizeof out);
}

void attitude_next(KilnEntity entity, float (&out)[4]) {
    attitude_read(entity, out);
    if (!wrap) return;
    std::lock_guard lock(tilt_mu);
    if (const auto it = bodies.find(entity); it != bodies.end() && it->second.ordered)
        std::memcpy(out, it->second.order, sizeof out);
}

void attitude_reset_for_test() {
    std::lock_guard lock(tilt_mu);
    if (wrap && world) world->game_program_unwrap(wrap);
    world = nullptr;
    transform_hash = 0;
    can_write = wanted = refused = false;
    epoch = step = 0;
    clocks = 0;
    level_by = 0;
    wrap = 0;
    transform_slot = -1;
    bodies.clear();
    has_bodies.store(false);
    write_failed.store(false);
}

}  // namespace kcc

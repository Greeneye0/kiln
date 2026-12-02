// SPDX-License-Identifier: MIT
#include <bit>
#include <string_view>

#include "flight_math.h"
#include "ground.h"
#include "internal.h"
#include "kiln_hook.hpp"
#include "services/kiln_caps.h"
#include "services/kiln_queries.h"

namespace kcc {
namespace {

using CurrentEntityIdFn = uint32_t* (*)(void*, uint32_t*);
constexpr KilnStr kInput{"ActorInput", 10}, kStart{"StartFlyingEvent", 16};
constexpr uint64_t kFlying = uint64_t{1} << 39, kGrounded = 1;

struct Flight {
    KilnOwner owner;
    KilnFlightAuthority authority;
    FlightTuning tuning;
    uint64_t start_ns, command_step = 0, store_step = 0;
    FlightPhase phase = FlightPhase::TakingOff;
    bool start_sent = false;
    bool reached_air = false;
    FlightVector move{}, look{}, velocity{};
    float clearance = -1;
};

struct Frame {
    KilnOwner owner;
    KilnFlightAuthority authority;
    FlightVector move, look, velocity;
    bool start, flying;
    mutable uint32_t store_observed = 0;
};

struct FlyingEvent {
    int64_t timestamp;
    KilnEntity target;
    uint32_t reserved;
};

const KilnWorldApi* world = nullptr;
const KilnQueriesApi* queries = nullptr;
CurrentEntityIdFn current_entity = nullptr;
int64_t storage_offset = -1;
KilnHandle program = 0;
int32_t input_slot = -1;
uint32_t actor_hash = 0, velocity_hash = 0, flying_hash = 0, dynamic_hash = 0;
GroundLayout input_layout{};
kiln::MidHook2 active_hook, neutral_hook;
bool registered = false;
uint32_t reported = KILN_CAP_REASON_SESSION;
uint64_t epoch = 0, step = 0, now_ns = 0;
std::atomic<uintptr_t> server_storage{0};
std::atomic<bool> frame_ready{false};
// Only the server Pre changes the tick map or publishes the worker frame, at its world-job barrier.
std::unordered_map<KilnEntity, Flight> flights;
std::vector<Frame> frames;

KilnStr str(std::string_view text) { return {text.data(), text.size()}; }

bool match(const KilnFlightAuthority& a, const KilnFlightAuthority& b) {
    return a.lease == b.lease && a.transition_sequence == b.transition_sequence &&
           a.body.world_epoch == b.body.world_epoch && a.body.body_generation == b.body.body_generation &&
           a.body.entity == b.body.entity && !a.body.reserved && !b.body.reserved;
}

bool allowed(KilnOwner owner, const KilnFlightAuthority& a) {
    return a.body.world_epoch == epoch && !world_stopping(epoch) &&
           g_broker->with_ground_authority(owner, a.lease, a.body, a.transition_sequence, nullptr, nullptr, true);
}

bool read_actor(KilnEntity entity, uint64_t* flags, bool* action) {
    uint32_t n = 0;
    const auto* a = static_cast<const uint8_t*>(world->component(entity, actor_hash, &n));
    if (!a || n < g_layout.actor_state + sizeof(uint64_t) || n <= g_layout.actor_play_state) return false;
    std::memcpy(flags, a + g_layout.actor_state, sizeof *flags);
    *action = (a[g_layout.actor_play_state] & (1u << g_layout.bit_active)) != 0;
    return (*flags & (uint64_t{1} << g_layout.bit_ready)) && !(*flags & (uint64_t{1} << g_layout.bit_dead));
}

FlightVector velocity_of(KilnEntity entity) {
    uint32_t n = 0;
    const void* data = world->component(entity, velocity_hash, &n);
    FlightVector v{};
    if (data && n == sizeof v) std::memcpy(&v, data, sizeof v);
    return std::isfinite(v.x) && std::isfinite(v.y) && std::isfinite(v.z) ? v : FlightVector{};
}

float surface_clearance(KilnOwner owner, KilnEntity entity, double down) {
    KilnVec3 p{};
    if (world->position(entity, &p) != KILN_OK) return -1;
    KilnQueryRayRequest ray{sizeof(KilnQueryRayRequest), 0, p, {p.x, p.y - down, p.z}};
    KilnQueryRayResult hit{};
    hit.size = sizeof hit;
    if (queries->ray_voxels_by(owner, &ray, &hit) != KILN_OK || !hit.ok || !hit.hit ||
        !std::isfinite(hit.position.y) || hit.position.y > p.y) return -1;
    return static_cast<float>(p.y - hit.position.y);
}

struct RegisterWrite {
    KilnRegisters& regs;
    const Frame& frame;
};

bool apply_velocity(void* data) {
    auto& write = *static_cast<RegisterWrite*>(data);
    if (world_stopping(write.frame.authority.body.world_epoch)) return false;
    const auto& v = write.frame.velocity;
    std::memcpy(write.regs.xmm6.bytes, &v.x, sizeof v.x);
    std::memcpy(write.regs.xmm6.bytes + 4, &v.y, sizeof v.y);
    // The engine's store reads EBX; leave the register's upper word alone for the continuation.
    write.regs.rbx = (write.regs.rbx & ~uintptr_t{0xffffffffu}) | std::bit_cast<uint32_t>(v.z);
    return true;
}

void velocity_store(KilnRegisters& r) {
    if (!frame_ready.load(std::memory_order_acquire) || !r.rsi || !r.rax) return;
    const uintptr_t storage = server_storage.load(std::memory_order_acquire);
    if (!storage) return;
    const auto ctx = *reinterpret_cast<const uintptr_t*>(r.rsi);
    const uintptr_t job = ctx ? *reinterpret_cast<const uintptr_t*>(ctx) : 0;
    // The first job member is the world identity also used by kiln.world's own program.
    // The separate world/job.storage member is an accessor for ReadOther and WriteOther.
    if (!job || *reinterpret_cast<const uintptr_t*>(job) != storage) return;
    KilnEntity entity = 0;
    current_entity(reinterpret_cast<void*>(ctx), &entity);
    for (const auto& f : frames) {
        if (!f.flying || f.authority.body.entity != entity) continue;
        RegisterWrite write{r, f};
        if (g_broker->with_ground_authority(f.owner, f.authority.lease, f.authority.body, f.authority.transition_sequence,
                                            &apply_velocity, &write, true))
            std::atomic_ref(f.store_observed).store(1, std::memory_order_relaxed);
        break;
    }
}

struct InputWrite {
    uint8_t* data;
    uint32_t size;
    const Frame& frame;
};

bool apply_input(void* raw) {
    const auto& w = *static_cast<const InputWrite*>(raw);
    const auto& f = w.frame;
    if (world_stopping(f.authority.body.world_epoch)) return false;
    GroundCommand ground{};
    if (!prepare_ground(f.move.x, f.move.z, f.look.x, f.look.z, KILN_GROUND_RUN, &ground) ||
        !write_ground(w.data, w.size, input_layout, ground)) return false;
    std::memcpy(w.data + input_layout.input.world_move + sizeof(float), &f.move.y, sizeof(float));
    std::memcpy(w.data + input_layout.input.local_move + sizeof(float), &f.move.y, sizeof(float));
    const double look_length = std::hypot(static_cast<double>(f.look.x), f.look.y, f.look.z);
    if (look_length > 0) {
        const float facing[] = {static_cast<float>(f.look.x / look_length), static_cast<float>(f.look.y / look_length),
                                static_cast<float>(f.look.z / look_length)};
        std::memcpy(w.data + input_layout.look, facing, sizeof facing);
    }
    if (f.move.y != 0) w.data[input_layout.input.speed] = 3;
    return true;
}

void KILN_CALL each(KilnProgramCtx* ctx, uint64_t* iter, KilnEntity, void*) {
    if (!frame_ready.load(std::memory_order_acquire)) return;
    for (const auto& f : frames) {
        if (!allowed(f.owner, f.authority)) continue;
        const KilnEntity entity = f.authority.body.entity;
        uint32_t size = 0;
        auto* input = static_cast<uint8_t*>(world->write_other(ctx, iter[input_slot], entity, &size));
        InputWrite write{input, size, f};
        g_broker->with_ground_authority(f.owner, f.authority.lease, f.authority.body, f.authority.transition_sequence,
                                         &apply_input, &write, true);
        // program_emit only enqueues a copy for a later engine program. There is no reentrant gameplay callback.
        if (f.start && allowed(f.owner, f.authority)) {
            const FlyingEvent event{0, entity, 0};
            world->program_emit(ctx, kStart, &event, sizeof event);
        }
    }
}

bool symbol(std::string_view name, uintptr_t* out) {
    return g_api->symbol(str(name), out) == KILN_OK && *out;
}

void status(uint32_t reason, const std::string& why) {
    if (reason == reported) return;
    reported = reason;
    flight_report(reason, why);
}

void fill(const Flight& f, KilnFlightState* out) {
    out->phase = static_cast<uint32_t>(f.phase);
    out->result = f.phase == FlightPhase::Airborne && !recent_flight_store(step, f.store_step)
        ? KILN_FLIGHT_NOT_READY : KILN_FLIGHT_ACCEPTED;
    out->command_step = f.command_step;
    out->velocity_x = f.velocity.x;
    out->velocity_y = f.velocity.y;
    out->velocity_z = f.velocity.z;
    out->clearance_metres = f.clearance;
}

}  // namespace

bool flight_register(const KilnWorldApi* w, std::string* why) {
    static_assert(sizeof(FlyingEvent) == 16 && offsetof(FlyingEvent, target) == 8);
    world = w;
    if (world->header.size < offsetof(KilnWorldApi, program_emit) + sizeof(world->program_emit) || !world->program_emit || !world->write_other || !world->component || !world->template_component || !world->position) {
        *why = "flight needs checked world input, position and native events";
        return false;
    }
    queries = static_cast<const KilnQueriesApi*>(g_api->service(str(KILN_QUERIES_SERVICE), KILN_QUERIES_VERSION));
    if (!queries || queries->header.size < offsetof(KilnQueriesApi, ray_voxels_by) + sizeof(queries->ray_voxels_by) ||
        !queries->ray_voxels_by || !g_api->feature(str("queries.voxel_ray"))) {
        *why = "flight needs the terrain voxel column query";
        return false;
    }
    uintptr_t eid = 0, active = 0, neutral = 0;
    if (!g_api->feature(str("creature_flight.velocity_stores")) || !symbol("world/CurrentEntityId", &eid) ||
        !symbol("creature-flight/ActiveVelocityStore", &active) || !symbol("creature-flight/NeutralVelocityStore", &neutral) ||
        active == neutral || g_api->constant(str("world.storage"), &storage_offset) != KILN_OK || storage_offset < 0) {
        *why = "flight needs both checked stores and the server world identity in the job context";
        return false;
    }
    current_entity = reinterpret_cast<CurrentEntityIdFn>(eid);
    actor_hash = world->component_hash(str("Actor"));
    velocity_hash = world->component_hash(str("Velocity"));
    flying_hash = world->component_hash(str("Flying"));
    dynamic_hash = world->component_hash(str("DynamicFlying"));
    input_layout = {{g_layout.input_size, g_layout.input_local_move, g_layout.input_world_move, g_layout.input_speed},
                    g_layout.input_look};
    KilnProgramDesc d{};
    d.size = sizeof d;
    d.flags = KILN_PROGRAM_SYSTEM | KILN_PROGRAM_HOST_ONLY;
    d.name = str("kiln_flight_drive");
    d.each = &each;
    d.other_write = KilnNames{&kInput, 1, 0};
    d.events_out = KilnNames{&kStart, 1, 0};
    if (world->register_program(g_owner, &d, &program) != KILN_OK ||
        (input_slot = world->program_slot(program, KILN_SLOT_OTHER_WRITE, kInput)) < 0) {
        *why = "the world refused the flight input program";
        return false;
    }
    if (!active_hook.install_checked(g_api, g_owner, active, &velocity_store, "creature-flight/active") ||
        !neutral_hook.install_checked(g_api, g_owner, neutral, &velocity_store, "creature-flight/neutral")) {
        active_hook.revoke();
        neutral_hook.revoke();
        *why = "kiln.hooks could not install both flight stores";
        return false;
    }
    registered = true;
    return true;
}

void flight_pre(uint64_t next_epoch, uint32_t broker_id, const KilnTickInfo* tick, uint64_t sim_ns) {
    if (!registered) return;
    frame_ready.store(false, std::memory_order_release);
    if (next_epoch != epoch) flights.clear();
    for (const auto& frame : frames) {
        if (!std::atomic_ref(frame.store_observed).load(std::memory_order_relaxed)) continue;
        auto i = flights.find(frame.authority.body.entity);
        if (i != flights.end() && match(i->second.authority, frame.authority)) i->second.store_step = step;
    }
    frames.clear();
    epoch = next_epoch;
    step = tick ? tick->step : 0;
    now_ns = sim_ns;
    KilnProgramInfo info{};
    info.size = sizeof info;
    const bool run = epoch && tick && broker_id && world->program_info(program, &info) == KILN_OK &&
                     info.state == KILN_PROGRAM_ACTIVE && info.engine_id > broker_id;
    const uintptr_t current = run ? g_api->world(KILN_WORLD_SERVER) : 0;
    server_storage.store(current ? current + storage_offset : 0, std::memory_order_release);
    if (!current) {
        status(epoch && info.state != KILN_PROGRAM_PENDING ? KILN_CAP_REASON_FAULTED : KILN_CAP_REASON_SESSION,
               "awaiting an ordered flight program in the server world");
        return;
    }
    if (reported != KILN_CAP_REASON_NONE)
        logf(KILN_LOG_INFO, "flight input program #%u follows creature control broker #%u", info.engine_id, broker_id);
    status(KILN_CAP_REASON_NONE, "");
    const float dt = static_cast<float>(std::min<uint32_t>(tick->clock_delta, 12)) / 60;
    for (auto it = flights.begin(); it != flights.end();) {
        auto& f = it->second;
        if (!allowed(f.owner, f.authority)) {
            it = flights.erase(it);
            continue;
        }
        ++it;
        uint64_t flags = 0;
        bool action = false;
        if (!read_actor(f.authority.body.entity, &flags, &action)) {
            f.velocity = {};
            f.clearance = -1;
            if (f.reached_air) f.phase = FlightPhase::LostAuthority;
            else if (sim_ns - f.start_ns >= 10 * kSecond) f.phase = FlightPhase::TimedOut;
            continue;
        }
        if (f.phase == FlightPhase::LostAuthority || f.phase == FlightPhase::TimedOut) continue;
        const bool flying = (flags & kFlying) != 0, grounded = (flags & kGrounded) != 0;
        const bool taking_off = !f.reached_air;
        f.phase = flight_phase(flying, grounded, action, taking_off, static_cast<float>(sim_ns - f.start_ns) / kSecond);
        if (f.phase == FlightPhase::TimedOut || f.phase == FlightPhase::LostAuthority || f.phase == FlightPhase::Grounded) {
            f.velocity = {};
            f.clearance = -1;
            continue;
        }
        const bool steer = f.phase == FlightPhase::Airborne;
        const bool start = taking_off && !flying && grounded && !f.start_sent;
        f.start_sent |= start;
        f.reached_air |= steer;
        FlightVector move{};
        if (steer) {
            const bool controlled = recent_flight_store(step, f.store_step);
            if (controlled && current_ground_command(f.command_step, step)) move = f.move;
            f.clearance = surface_clearance(f.owner, f.authority.body.entity, f.tuning.ceiling_metres + 30);
            // A new or interrupted flight proves a store under neutral input before publishing nonzero ActorInput.
            f.velocity = controlled
                ? hover_velocity(velocity_of(f.authority.body.entity), move, f.tuning, dt, f.clearance, f.clearance >= 0)
                : FlightVector{};
            if (f.clearance < 0) move = {};
        }
        frames.push_back(Frame{f.owner, f.authority, move, steer ? f.look : FlightVector{}, f.velocity, start, steer});
    }
    frame_ready.store(!frames.empty(), std::memory_order_release);
}

KilnResult flight_start(KilnOwner owner, const KilnFlightAuthority* a, const KilnFlightProfile* p, KilnFlightState* out) {
    if (!a || !p || !out || out->size < sizeof *out || p->size < sizeof *p || p->mode != KILN_FLIGHT_HOVER || a->body.reserved)
        return KILN_ERR_INVALID_ARGUMENT;
    const FlightTuning tuning{p->horizontal_mps, p->climb_mps, p->acceleration_mps2, p->ceiling_metres};
    if (!valid_tuning(tuning)) return KILN_ERR_INVALID_ARGUMENT;
    *out = KilnFlightState{sizeof *out, KILN_FLIGHT_GROUNDED, KILN_FLIGHT_UNAVAILABLE, 0, 0, 0, 0, 0, -1};
    if (!server_storage.load(std::memory_order_acquire)) return KILN_OK;
    out->result = KILN_FLIGHT_NO_AUTHORITY;
    if (!allowed(owner, *a)) return KILN_OK;
    auto it = flights.find(a->body.entity);
    if (it != flights.end() && it->second.owner == owner && match(it->second.authority, *a)) {
        fill(it->second, out);
        return KILN_OK;
    }
    out->result = KILN_FLIGHT_UNSUPPORTED_BODY;
    uint32_t n = 0;
    if (!world->template_component(a->body.entity, flying_hash, &n) || n != 176 ||
        !world->component(a->body.entity, dynamic_hash, nullptr)) return KILN_OK;
    out->result = KILN_FLIGHT_NOT_READY;
    uint64_t flags = 0;
    bool action = false;
    if (!read_actor(a->body.entity, &flags, &action) || !(flags & (kFlying | kGrounded))) return KILN_OK;
    Flight f{owner, *a, tuning, now_ns};
    if (flags & kFlying) {
        f.reached_air = true;
        f.phase = FlightPhase::Airborne;
    }
    flights.insert_or_assign(a->body.entity, f);
    fill(f, out);
    out->result = KILN_FLIGHT_ACCEPTED;
    return KILN_OK;
}

KilnResult flight_submit(KilnOwner owner, const KilnFlightCommand* q, uint32_t* result) {
    if (!q || !result || q->size < sizeof *q || q->reserved || q->authority.body.reserved) return KILN_ERR_INVALID_ARGUMENT;
    FlightVector move{}, look{};
    if (!flight_input({q->move_x, q->move_y, q->move_z}, &move) || !flight_input({q->look_x, q->look_y, q->look_z}, &look))
        return KILN_ERR_INVALID_ARGUMENT;
    *result = KILN_FLIGHT_UNAVAILABLE;
    if (!server_storage.load(std::memory_order_acquire)) return KILN_OK;
    *result = KILN_FLIGHT_NO_AUTHORITY;
    if (!allowed(owner, q->authority)) return KILN_OK;
    *result = KILN_FLIGHT_NOT_STARTED;
    auto i = flights.find(q->authority.body.entity);
    if (i == flights.end() || i->second.owner != owner || !match(i->second.authority, q->authority)) return KILN_OK;
    auto& f = i->second;
    if (f.phase == FlightPhase::TimedOut || f.phase == FlightPhase::Grounded || f.phase == FlightPhase::LostAuthority) return KILN_OK;
    if (f.phase == FlightPhase::Airborne && !recent_flight_store(step, f.store_step)) {
        *result = KILN_FLIGHT_NOT_READY;
        return KILN_OK;
    }
    f.move = move;
    f.look = look;
    f.command_step = step;
    *result = KILN_FLIGHT_ACCEPTED;
    return KILN_OK;
}

KilnResult flight_inspect(KilnOwner owner, const KilnFlightAuthority* a, KilnFlightState* out) {
    if (!a || !out || out->size < sizeof *out || a->body.reserved) return KILN_ERR_INVALID_ARGUMENT;
    *out = KilnFlightState{sizeof *out, KILN_FLIGHT_LOST_AUTHORITY, KILN_FLIGHT_NO_AUTHORITY, 0, 0, 0, 0, 0, -1};
    if (!allowed(owner, *a)) return KILN_OK;
    if (!server_storage.load(std::memory_order_acquire)) {
        out->result = KILN_FLIGHT_UNAVAILABLE;
        return KILN_OK;
    }
    auto i = flights.find(a->body.entity);
    if (i == flights.end() || i->second.owner != owner || !match(i->second.authority, *a)) {
        out->result = KILN_FLIGHT_NOT_STARTED;
        return KILN_OK;
    }
    fill(i->second, out);
    return KILN_OK;
}

bool flight_owns_body(KilnEntity entity) {
    const auto it = flights.find(entity);
    return it != flights.end() && it->second.phase != FlightPhase::Grounded && it->second.phase != FlightPhase::TimedOut &&
           it->second.phase != FlightPhase::LostAuthority && allowed(it->second.owner, it->second.authority);
}

}  // namespace kcc

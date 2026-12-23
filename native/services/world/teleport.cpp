// SPDX-License-Identifier: MIT
// gate: binder frame (tracked stock Teleport requests and checked recovery writes in the current world)
// gate: raw-function world/GuardedTeleportUpdate is a comparison anchor for the ECS program table, never called directly
// Teleport the way the game's fast travel does it (EMF docs/engine_parts/re_teleport.md §5 and §8.3, re-verified on
// svn 1285601): kiln.world's own system program pushes a kind-3 "add component" record carrying the engine's 80-byte
// Teleport component into its slice's command buffer; the engine adds it at the end of the step, its `teleport`
// program moves the entity on the next step and bumps TeleportCount, and removes the component the step after.
//
//   Pre (tick thread)     validate the request (components, dead, duplicates), build the payload   -> staged
//   kiln_world program    QueuePush kind 3 (+ kind 0x10 checkpoint for players)                    -> pushed
//   Pre, later steps      TeleportCount changed -> MOVED callback; 10 s without -> kind-4 remove, FAILED
#include <algorithm>
#include <chrono>
#include <cmath>
#include <deque>
#include <memory>
#include <string_view>

#include "../../core/src/entity_stamp.h"
#include "kiln_game_enum.hpp"
#include "attachment_core.h"
#include "rider_departures.h"
#include "rider_recovery_teleport.h"
#include "rider_spawn_pad.h"
#include "rider_teleport_permit.h"
#include "world_internal.h"
#include "wraps.h"
#include "transform_layout.h"

namespace kw {
namespace {

constexpr uint32_t kTeleport = 0x23384d40u;          // keen::ecs::Teleport (80 bytes)
constexpr uint32_t kTeleportCount = 0xbffe34efu;     // keen::ecs::TeleportCount (u8 counter @0)
constexpr uint32_t kLastTransform = 0x4b6abcf9u;     // keen::ecs::LastTransform
constexpr uint32_t kCurrentTransform = 0x027ac564u;  // keen::ecs::CurrentTransform
constexpr uint32_t kActor = 0x009e8b34u;             // keen::ecs::Actor (state u64 @actor.state, bit 7 = Dead)
constexpr uint32_t kPlayerSpawnPoint = 0x08060e71u;  // keen::ecs::PlayerSpawnPoint (204 bytes)
constexpr uint32_t kTeleportSize = 80;
constexpr size_t kMaxPending = 256;
constexpr double kTimeoutMs = 10000.0;  // stuck Teleport: remove it (re_teleport.md §5.2 step 5)
constexpr double kBusyMs = 2000.0;      // the entity already has a Teleport (the game is moving it)
constexpr double kStagedMs = 3000.0;    // our program did not push
constexpr uint32_t kServer = KILN_WORLD_SERVER;

enum State { QUEUED, STAGED, PUSHED, REMOVING, WORLD_STOPPED, IDENTITY_LOST, DONE };

struct Request {
    uint64_t id = 0;
    KilnOwner owner = 0;
    KilnEntity entity = 0;
    KilnVec3 target{};
    float yaw = 0;
    KilnEntity spawn_point = 0;
    uint32_t incarnation = 0, spawn_incarnation = 0;
    uint32_t flags = 0;
    KilnTeleportFn cb = nullptr;
    void* user = nullptr;
    State state = QUEUED;
    uint64_t step0 = 0;   // tick step when first seen in Pre
    double t0 = 0;        // accepted (ms)
    double t_push = 0;    // pushed (ms)
    uint8_t baseline = 0; // TeleportCount.counter before the push
    rider_teleport::Packet payload{};
    bool removed = false; // the kind-4 removal was pushed
    bool forced = false;  // self-test only: staged without the checks (an entity the engine never moves)
    std::unique_ptr<RiderRecoveryTeleportRequest> guarded;
    KilnObjectRef push_ref{};
    uint64_t pushed_step = 0;
    bool licensed = false;
};

// Public teleports can wait several steps, including a watchdog removal long
// after the push. Capture identities at submission, never on a later retry.
void bind_targets(Request& q) {
    if (lifetime_refusal() && !lifetime_suspended()) return;  // build without lifetime coverage
    if (lifetime_current(q.entity, &q.incarnation) != KILN_OK || !q.incarnation ||
        (q.spawn_point && (lifetime_current(q.spawn_point, &q.spawn_incarnation) != KILN_OK || !q.spawn_incarnation)))
        q.state = IDENTITY_LOST;
}

KilnResult check_targets(const Request& q) {
    if (!q.incarnation) return KILN_OK;  // legacy build or privately guarded rider
    const auto check = [](KilnEntity id, uint32_t expected) -> KilnResult {
        uint32_t now = 0;
        const auto rc = lifetime_current(id, &now);
        if (rc != KILN_OK) return rc;
        return now == expected ? KILN_OK : KILN_ERR_NOT_FOUND;
    };
    const auto subject = check(q.entity, q.incarnation);
    if (subject != KILN_OK || !q.spawn_point || (q.state != QUEUED && q.state != STAGED)) return subject;
    return check(q.spawn_point, q.spawn_incarnation);
}

struct Result {
    KilnTeleportFn cb;
    void* user;
    KilnTeleportResult r;
    std::string reason;
    uint64_t id;
};

std::mutex g_mutex;
std::deque<std::unique_ptr<Request>> g_incoming;
std::vector<std::unique_ptr<Request>> g_active;
std::atomic<uint64_t> g_next_id{1};
std::atomic<bool> g_any{false};   // Pre has work
std::atomic<bool> g_work{false};  // the program has work (staged pushes or removals)
std::atomic<bool> g_broken{false};
uint64_t g_step = 0;

struct GuardFrame {
    RiderRecoveryTeleportRequest request{};
    KilnObjectRef rider{};
    int32_t write_slot = -1;
    std::atomic<bool> ran{false};
};

kiln::entitystamp::Source g_player_stamp;
rider_teleport::Permit g_permit;
GuardFrame g_guard_frame;
KilnHandle g_guard_wrap = 0;
int32_t g_guard_slot = -1;
bool g_guard_build = false;
uintptr_t g_stock_teleport = 0;

double now_ms() {
    using namespace std::chrono;
    return duration<double, std::milli>(steady_clock::now().time_since_epoch()).count();
}

template <class T>
T rd(const void* p, size_t off = 0) {
    T v;
    std::memcpy(&v, static_cast<const uint8_t*>(p) + off, sizeof v);
    return v;
}

bool pos_of(KilnEntity e, KilnVec3* out) { return position(e, out) == KILN_OK; }

bool open_rider(const KilnAttachmentKey& key, KilnObjectRef* out) {
    uint64_t player_session = 0;
    return key.world && game_world_session(kServer) == key.world && key.player_session &&
           core_entity_open(key.world, key.entity, out) == KILN_OK && out->generation == key.generation &&
           g_player_stamp.now(key.entity, kiln::entitystamp::kPlayers, &player_session) &&
           player_session == key.player_session;
}

struct GuardSlice {
    KilnGameSlice* slice;
    uint8_t* packet = nullptr;
};

uint32_t KILN_CALL find_guarded_packet(uint64_t* iter, uint32_t, KilnEntity entity, void* opaque) {
    auto& search = *static_cast<GuardSlice*>(opaque);
    if (entity != g_guard_frame.rider.entity) return 0;
    uint32_t size = 0;
    uint8_t writable = 0;
    auto* packet = static_cast<uint8_t*>(game_slice_slot(search.slice, iter, KILN_GAME_LIST_WRITE,
                                                       g_guard_frame.write_slot, &size, &writable));
    if (packet && writable && size == kTeleportSize &&
        g_permit.matches(game_world_session(kServer), search.slice->step, entity, packet))
        search.packet = packet;
    return 1;
}

void run_authorized(KilnGameSlice* slice, uint8_t* packet) {
    __try {
        packet[L.tp_applied] = 0;
        g_guard_frame.ran.store(game_slice_run_original(slice) == KILN_OK, std::memory_order_release);
    } __finally {
        // Stock normally sets applied itself. Reseal even when it returns without applying or faults.
        packet[L.tp_applied] = 1;
    }
}

void KILN_CALL guarded_teleport_slice(KilnGameSlice* slice, void*) {
    // A multi-row stock invocation can move another body before it reaches ours. Only enable the
    // single intended row here; the stock update still handles all ordinary rows on every slice.
    if (slice->world_kind == kServer && slice->count == 1 && g_permit.active(slice->step)) {
        GuardSlice search{slice};
        if (game_slice_iterate(slice, &find_guarded_packet, &search) == KILN_OK && search.packet) {
            const auto& rider = g_guard_frame.rider;
            if (!lifetime_suspended() && core_entity_live(rider) && g_guard_frame.request.current(&g_guard_frame.request, slice->step) &&
                g_permit.claim(game_world_session(kServer), slice->step, rider.entity, search.packet)) {
                run_authorized(slice, search.packet);
                return;
            }
        }
    }
    departures::Waiting waited;
    if (slice->world_kind == kServer) departures::waiting(waited);
    game_slice_run_original(slice);
    departures::let_go(waited, attachments::kNobody);
}

bool KILN_CALL guarded_ready() {
    if (!g_guard_build || lifetime_suspended() || !g_api->on_tick_thread() || in_program() || !teleport_init() ||
        !ecs_prod_available() || !F.dead || g_broken.load() || g_queue_broken.load())
        return false;
    ProgramRef program{};
    uintptr_t current = 0;
    if (!game_program_lookup(kServer, "teleport", &program) || !program.entry ||
        !seh_copy(&current, reinterpret_cast<const void*>(program.entry + kEntryUpdateAt), sizeof current) ||
        wraps_resolve(program.entry, current) != g_stock_teleport)
        return false;
    KilnStr writes[32]{};
    const int32_t count = game_program_list(kServer, program.index, KILN_GAME_LIST_WRITE, writes, 32);
    if (count <= 0 || count > 32) return false;
    g_guard_slot = -1;
    for (int32_t i = 0; i < count; ++i) {
        const std::string_view name(writes[i].ptr, writes[i].len);
        if (name == "Teleport" || name == "keen::ecs::Teleport") g_guard_slot = i;
    }
    if (g_guard_slot < 0) return false;
    if (!g_guard_wrap && game_program_wrap(g_owner, kServer, program.index, KILN_WRAP_REPLACE, 0, &guarded_teleport_slice,
                                         nullptr, &g_guard_wrap) != KILN_OK)
        return false;
    KilnGameWrapInfo wrap{};
    wrap.size = sizeof wrap;
    return game_wrap_info(g_guard_wrap, &wrap) == KILN_OK && wrap.state == KILN_WRAP_ACTIVE && !wrap.disabled;
}

bool publish_guard(Request& q) {
    KilnObjectRef rider{};
    if (g_step != q.pushed_step + 1 || !guarded_ready() || !open_rider(q.guarded->rider, &rider)) return false;
    uint32_t size = 0;
    const auto* packet = static_cast<const uint8_t*>(component(q.entity, kTeleport, &size));
    rider_teleport::Packet observed{};
    if (!packet || size != kTeleportSize || !seh_copy(observed.data(), packet, observed.size()) || observed != q.payload)
        return false;
    if (!q.guarded->revalidate(q.guarded.get(), g_step)) return false;
    g_guard_frame.request = *q.guarded;
    g_guard_frame.rider = rider;
    g_guard_frame.write_slot = g_guard_slot;
    g_guard_frame.ran.store(false, std::memory_order_relaxed);
    g_permit.publish(rider.session, g_step, q.entity, packet, q.payload);
    q.licensed = true;
    return true;
}

double dist(const KilnVec3& a, const KilnVec3& b) {
    const double dx = a.x - b.x, dy = a.y - b.y, dz = a.z - b.z;
    return std::sqrt(dx * dx + dy * dy + dz * dz);
}

void finish(Request& q, uint32_t status, uint32_t flags, const std::string& reason, std::vector<Result>& out) {
    const bool stopped = q.state == WORLD_STOPPED || q.state == IDENTITY_LOST;
    q.state = DONE;
    Result res{q.cb, q.user, {}, reason, q.id};
    KilnTeleportResult& r = res.r;
    r.size = sizeof r;
    r.entity = q.entity;
    r.request = q.id;
    r.status = status;
    r.flags = flags;
    r.target = q.target;
    KilnObjectRef ref{};
    if (!stopped && (!q.guarded || open_rider(q.guarded->rider, &ref))) pos_of(q.entity, &r.position);
    r.distance = (status == KILN_TELEPORT_MOVED) ? dist(r.position, q.target) : 0;
    r.steps = static_cast<uint32_t>(g_step >= q.step0 ? g_step - q.step0 : 0);
    if (status == KILN_TELEPORT_MOVED) {
        const double limit = q.spawn_point ? 25.0 : 1.0;
        if (r.distance > limit) r.flags |= KILN_TELEPORT_OFF_TARGET;
        if ((q.flags & KILN_TELEPORT_FIND_GROUND) && !q.spawn_point && r.distance < 0.01)
            r.flags |= KILN_TELEPORT_RAW_TARGET;
        KW_I("teleport #%llu: entity %u moved to (%.2f, %.2f, %.2f), %.2f m from the target, after %u steps%s%s",
             static_cast<unsigned long long>(q.id), q.entity, r.position.x, r.position.y, r.position.z, r.distance,
             r.steps, (r.flags & KILN_TELEPORT_OFF_TARGET) ? " (off target)" : "",
             (r.flags & KILN_TELEPORT_RAW_TARGET) ? " (raw target: no ground found)" : "");
    } else {
        KW_W("teleport #%llu: entity %u not moved: %s", static_cast<unsigned long long>(q.id), q.entity,
             reason.c_str());
    }
    out.push_back(std::move(res));
}

// Validates a queued request and builds the engine's Teleport component. Tick thread, no world job running.
// Returns false and sets `why` when the request must fail now; `wait` = keep it queued (entity busy).
bool stage(Request& q, std::string& why, bool& wait) {
    wait = false;
    if (!exists(q.entity)) {
        why = "no such entity";
        return false;
    }
    uint32_t ct_size = 0, tc_size = 0, lt_size = 0;
    const void* ct = component(q.entity, kCurrentTransform, &ct_size);
    const void* lt = component(q.entity, kLastTransform, &lt_size);
    const void* tc = component(q.entity, kTeleportCount, &tc_size);
    if (!ct || ct_size < 52 || !lt || !tc || tc_size < 1) {
        why = "the entity has no CurrentTransform/LastTransform/TeleportCount (props, chests and altars cannot be "
              "teleported)";
        return false;
    }
    if (F.dead) {
        uint32_t asize = 0;
        const void* actor = component(q.entity, kActor, &asize);
        if (actor && asize >= static_cast<uint32_t>(L.actor_state) + 8 &&
            (rd<uint64_t>(actor, static_cast<size_t>(L.actor_state)) >> 7 & 1)) {
            why = "the entity is dead";
            return false;
        }
    }
    for (auto& o : g_active)
        if (o.get() != &q && o->entity == q.entity && (o->state == STAGED || o->state == PUSHED || o->state == REMOVING)) {
            why = "a teleport for this entity is already in flight (#" + std::to_string(o->id) + ")";
            return false;
        }
    if (component(q.entity, kTeleport, nullptr)) {
        wait = true;
        why = "the entity already has a Teleport component (the game is moving it)";
        return false;
    }
    if (q.spawn_point) {
        if (!component(q.spawn_point, component_hash("PlayerSpawnPoint"), nullptr)) {
            why = "spawn_point " + std::to_string(q.spawn_point) + " has no PlayerSpawnPoint";
            return false;
        }
        if (!pos_of(q.spawn_point, &q.target)) {
            why = "spawn_point has no position";
            return false;
        }
    }
    // keen::ecs::Teleport: WorldTransform targetTransform @0 (i64 x,y,z 32.32; quat @0x18; scale @0x28),
    // EntityId targetEntityId @0x38, Time delayEndTime @0x40, bool applied @0x48, bool searchBestSpawnPosition @0x49.
    q.payload.fill(0);
    uint8_t* p = q.payload.data();
    const int64_t xyz[] = {m_to_fixed(q.target.x), m_to_fixed(q.target.y), m_to_fixed(q.target.z)};
    const int64_t* pos = q.guarded ? q.guarded->target : xyz;
    std::memcpy(p + g_teleport_source.position[0], &pos[0], sizeof pos[0]);
    std::memcpy(p + g_teleport_source.position[1], &pos[1], sizeof pos[1]);
    std::memcpy(p + g_teleport_source.position[2], &pos[2], sizeof pos[2]);
    if (q.flags & KILN_TELEPORT_FACE_YAW) {
        const double h = q.yaw * 3.14159265358979323846 / 360.0;
        const float quat[4] = {0.0f, static_cast<float>(std::sin(h)), 0.0f, static_cast<float>(std::cos(h))};
        std::memcpy(p + g_teleport_source.rotation, quat, sizeof quat);
    } else {
        std::memcpy(p + g_teleport_source.rotation, static_cast<const uint8_t*>(ct) + g_transform_source.rotation, 16);
    }
    std::memcpy(p + g_teleport_source.scale, static_cast<const uint8_t*>(ct) + g_transform_source.scale, 12);  // #701 copies scale too: keep the current one
    std::memcpy(p + L.tp_target_entity, &q.spawn_point, 4);
    p[L.tp_find_ground] = (q.flags & KILN_TELEPORT_FIND_GROUND) ? 1 : 0;
    p[L.tp_applied] = 0;
    if (q.guarded) rider_teleport::seal(q.payload, q.id, L.tp_applied, L.tp_target_entity, L.tp_find_ground);
    q.baseline = rd<uint8_t>(tc);
    return true;
}

void deliver(std::vector<Result>& results) {
    for (Result& res : results) {
        if (!res.cb) continue;
        res.r.reason = KilnStr{res.reason.data(), res.reason.size()};
        unsigned long code = 0;
        if (!seh_teleport_cb(res.cb, &res.r, res.user, &code))
            KW_E("teleport #%llu: the result callback faulted (0x%08lx)", static_cast<unsigned long long>(res.id), code);
    }
}

bool guarded_layout() {
    using namespace kiln::game_enum;
    const auto* t = types(g_api);
    const auto field_at = [&](std::string_view type, std::string_view name, uint64_t expected, uint32_t n) {
        uint64_t offset = 0;
        uint32_t bytes = 0;
        return field(t, type, name, &offset, &bytes) && offset == expected && bytes == n;
    };
    constexpr std::string_view tp = "keen::ecs::Teleport";
    constexpr std::string_view off = "keen::ecs::Offset";
    constexpr std::string_view pad = "keen::ecs::PlayerSpawnPoint";
    constexpr std::string_view kind = "keen::ecs::PlayerSpawnType";
    return L.tp_applied >= 0 && L.tp_find_ground >= 0 && L.tp_target_entity >= 0 &&
           type_size(t, tp) == kTeleportSize && type_size(t, pad) == rider_teleport::PadBytes{}.size() &&
           field_at(tp, "targetEntityId", L.tp_target_entity, sizeof(KilnEntity)) &&
           field_at(tp, "delayEndTime", L.tp_target_entity + 2 * sizeof(uint32_t), sizeof(uint64_t)) &&
           field_at(tp, "applied", L.tp_applied, sizeof(uint8_t)) &&
           field_at(tp, "searchBestSpawnPosition", L.tp_find_ground, sizeof(uint8_t)) &&
           L.tp_find_ground + 1 + sizeof(uint32_t) <= kTeleportSize &&
           field_at(pad, "target", 0, 1) && field_at(pad, "landingPads", 4, 200) &&
           field_at(off, "localOffset", 0, 12) && field_at(off, "worldOffset", 12, 12) &&
           field_at("keen::WorldTransform", "position", 0, sizeof(rider_teleport::Target)) &&
           field_at("keen::ecs::CurrentTransform", "transform", 0, 56) &&
           value(t, kind, "StartLocation") == 0 && value(t, kind, "SavePoint") == 1 && value(t, kind, "Base") == 2;
}

KilnResult KILN_CALL submit_guarded(const RiderRecoveryTeleportRequest* req, uint64_t* out) {
    if (out) *out = 0;
    if (!req || req->size < sizeof *req || !out || !req->revalidate || !req->current || !req->result)
        return KILN_ERR_INVALID_ARGUMENT;
    if (!g_api->on_tick_thread() || in_program()) return KILN_ERR_WRONG_THREAD;
    KilnObjectRef rider{};
    if (!guarded_ready() || !open_rider(req->rider, &rider)) return KILN_ERR_UNAVAILABLE;
    const KilnVec3 target{fixed_to_m(req->target[0]), fixed_to_m(req->target[1]), fixed_to_m(req->target[2])};
    if (target.x < -1000 || target.x > 12000 || target.z < -1000 || target.z > 12000 ||
        target.y < -1000 || target.y > 5000)
        return KILN_ERR_INVALID_ARGUMENT;
    auto q = std::make_unique<Request>();
    q->guarded = std::make_unique<RiderRecoveryTeleportRequest>(*req);
    q->id = g_next_id.fetch_add(1);
    q->entity = req->rider.entity;
    q->target = target;
    q->cb = req->result;
    q->user = req->user;
    q->t0 = now_ms();
    {
        std::lock_guard lock(g_mutex);
        auto guarded = [](const auto& pending) { return pending->guarded != nullptr; };
        if (std::any_of(g_active.begin(), g_active.end(), guarded) ||
            std::any_of(g_incoming.begin(), g_incoming.end(), guarded) ||
            g_incoming.size() + g_active.size() >= kMaxPending)
            return KILN_ERR_UNAVAILABLE;
        *out = q->id;
        g_incoming.push_back(std::move(q));
    }
    g_any.store(true, std::memory_order_release);
    return KILN_OK;
}

KilnResult KILN_CALL guarded_pad_target(const KilnAttachmentKey* rider, const KilnAttachmentKey* pad, int64_t* out) {
    if (!rider || !pad || !out || !pad->entity || !pad->generation || pad->world != rider->world || pad->player_session)
        return KILN_ERR_INVALID_ARGUMENT;
    std::fill_n(out, 3, 0);
    if (!g_api->on_tick_thread() || in_program()) return KILN_ERR_WRONG_THREAD;
    KilnObjectRef child{}, anchor{};
    if (!g_guard_build || lifetime_suspended() || !open_rider(*rider, &child) ||
        core_entity_open(pad->world, pad->entity, &anchor) != KILN_OK || anchor.generation != pad->generation)
        return KILN_ERR_UNAVAILABLE;
    rider_teleport::Target origin{}, target{};
    rider_teleport::PadBytes landing{};
    uint32_t transform_size = 0, pad_size = 0;
    const auto* transform = component(pad->entity, kCurrentTransform, &transform_size);
    const auto* point = component(pad->entity, kPlayerSpawnPoint, &pad_size);
    if (!transform || transform_size != 56 || !point || pad_size != landing.size() ||
        !seh_copy(origin.data(), transform, sizeof origin) || !seh_copy(landing.data(), point, landing.size()) ||
        !core_entity_live(child) || !core_entity_live(anchor) ||
        !rider_teleport::spawn_pad_target(rider->entity, origin, landing, &target))
        return KILN_ERR_UNAVAILABLE;
    std::copy(target.begin(), target.end(), out);
    return KILN_OK;
}

}  // namespace

void rider_teleport_ready() {
    KilnBuildInfo build{};
    build.size = sizeof build;
    g_guard_build = g_api->build_info(&build) == KILN_OK && build.verified && build.hooks_enabled &&
        g_api->feature(kstr("qualified/world.rider_teleport")) &&
        g_api->symbol(kstr("world/GuardedTeleportUpdate"), &g_stock_teleport) == KILN_OK && g_stock_teleport &&
        guarded_layout();
    if (!g_guard_build) return;
    g_player_stamp.init(g_api);
    static const RiderRecoveryTeleportApi table{{sizeof table, kRiderRecoveryTeleportVersion},
                                                &guarded_ready, &submit_guarded, &guarded_pad_target};
    g_api->register_service(g_owner, KilnStr{kRiderRecoveryTeleportService, sizeof kRiderRecoveryTeleportService - 1},
                            &table);
}

void rider_teleport_stop() {
    // STOPPING follows the world's job drain. Private callback state belongs to the stopped world.
    g_permit.revoke();
    std::lock_guard lock(g_mutex);
    auto guarded = [](const auto& pending) { return pending->guarded != nullptr; };
    std::erase_if(g_incoming, guarded);
    std::erase_if(g_active, guarded);
    // Public callbacks belong on the tick thread in Pre and can still be cancelled.
    // Keep only a failure to deliver. No queued move or watchdog removal may run
    // against a reused entity ID when a host opens the next server world.
    for (auto& q : g_incoming) q->state = WORLD_STOPPED;
    for (auto& q : g_active) q->state = WORLD_STOPPED;
    g_work.store(false, std::memory_order_release);
    g_any.store(!g_incoming.empty() || !g_active.empty(), std::memory_order_release);
    g_guard_frame.request = {};
    g_guard_frame.rider = {};
}

// Self-test only (selftest.cpp): a teleport of an entity without TeleportCount/LastTransform, staged without the
// checks. The engine's teleport program never applies it, so it exercises the 10 s watchdog (kind-4 removal).
KilnResult teleport_force_stuck(KilnEntity entity, KilnTeleportFn cb, void* user) {
    if (!teleport_init() || !g_world.load()) return KILN_ERR_UNAVAILABLE;
    uint32_t size = 0;
    const void* ct = component(entity, kCurrentTransform, &size);
    if (!ct || size < 52) return KILN_ERR_NOT_FOUND;
    auto q = std::make_unique<Request>();
    q->id = g_next_id.fetch_add(1);
    q->entity = entity;
    if (!transform_position(static_cast<const uint8_t*>(ct), size, &q->target)) return KILN_ERR_UNAVAILABLE;
    uint8_t* p = q->payload.data();
    for (unsigned i = 0; i < 3; ++i)
        std::memcpy(p + g_teleport_source.position[i], static_cast<const uint8_t*>(ct) + g_transform_source.position[i], 8);
    std::memcpy(p + g_teleport_source.rotation, static_cast<const uint8_t*>(ct) + g_transform_source.rotation, 16);
    std::memcpy(p + g_teleport_source.scale, static_cast<const uint8_t*>(ct) + g_transform_source.scale, 12);
    q->cb = cb;
    q->user = user;
    q->t0 = now_ms();
    q->forced = true;
    bind_targets(*q);
    {
        std::lock_guard lock(g_mutex);
        g_incoming.push_back(std::move(q));
    }
    g_any.store(true, std::memory_order_release);
    return KILN_OK;
}

bool teleport_init() {
    return F.teleport && F.queue && F.programs && F.entities &&
           g_transform_source.complete(kTransformMinSize) && g_teleport_source.complete(kTeleportSize);
}

uint32_t teleports_pending() {
    std::lock_guard lock(g_mutex);
    return static_cast<uint32_t>(g_incoming.size() + g_active.size());
}

// Whether the Teleport component on this entity is one asked for here (a mod, a command), not one of the game's or of the
// rider recovery.
bool teleport_pushed(KilnEntity entity) {
    std::lock_guard lock(g_mutex);
    return std::any_of(g_active.begin(), g_active.end(),
                       [&](const auto& q) { return q->entity == entity && !q->guarded && q->state == PUSHED; });
}

KilnResult teleport(KilnOwner owner, const KilnTeleportRequest* req, uint64_t* out) {
    if (out) *out = 0;
    if (!req || req->size < sizeof(KilnTeleportRequest) || !req->entity) return KILN_ERR_INVALID_ARGUMENT;
    if (req->flags & ~(KILN_TELEPORT_FIND_GROUND | KILN_TELEPORT_FACE_YAW | KILN_TELEPORT_CHECKPOINT))
        return KILN_ERR_INVALID_ARGUMENT;
    const auto session = game_world_session(kServer);
    const auto world = g_world.load();
    if (!teleport_init() || g_broken.load() || !world) return KILN_ERR_UNAVAILABLE;
    if (!req->spawn_point) {
        const KilnVec3& t = req->target;
        if (!std::isfinite(t.x) || !std::isfinite(t.y) || !std::isfinite(t.z) || t.x < -1000 || t.x > 12000 ||
            t.z < -1000 || t.z > 12000 || t.y < -1000 || t.y > 5000)
            return KILN_ERR_INVALID_ARGUMENT;
    }
    if ((req->flags & KILN_TELEPORT_FACE_YAW) && !std::isfinite(req->yaw_deg)) return KILN_ERR_INVALID_ARGUMENT;
    auto q = std::make_unique<Request>();
    q->id = g_next_id.fetch_add(1);
    q->owner = owner;
    q->entity = req->entity;
    q->target = req->target;
    q->yaw = req->yaw_deg;
    q->spawn_point = req->spawn_point;
    bind_targets(*q);
    q->flags = req->flags;
    q->cb = req->callback;
    q->user = req->user;
    q->t0 = now_ms();
    const uint64_t id = q->id;
    {
        std::lock_guard lock(g_mutex);
        if (g_world.load() != world || game_world_session(kServer) != session) return KILN_ERR_UNAVAILABLE;
        if (g_incoming.size() + g_active.size() >= kMaxPending) {
            KW_W("teleport refused: %zu requests pending", kMaxPending);
            return KILN_ERR_UNAVAILABLE;
        }
        g_incoming.push_back(std::move(q));
    }
    g_any.store(true, std::memory_order_release);
    if (out) *out = id;
    return KILN_OK;
}

KilnResult teleport_cancel(uint64_t id) {
    std::lock_guard lock(g_mutex);
    for (auto& q : g_incoming)
        if (q->id == id && !q->guarded) {
            q->cb = nullptr;
            return KILN_OK;
        }
    for (auto& q : g_active)
        if (q->id == id && !q->guarded && q->state != DONE) {
            q->cb = nullptr;
            return KILN_OK;
        }
    return KILN_ERR_NOT_FOUND;
}

void teleport_pre(const KilnTickInfo* tick) {
    g_permit.revoke();
    g_step = tick->step;
    if (!g_any.load(std::memory_order_acquire)) return;
    std::vector<Result> results;
    {
        std::lock_guard lock(g_mutex);
        while (!g_incoming.empty()) {
            g_incoming.front()->step0 = g_step;
            g_active.push_back(std::move(g_incoming.front()));
            g_incoming.pop_front();
        }
        const double now = now_ms();
        bool work = false;
        for (auto& qp : g_active) {
            Request& q = *qp;
            if (q.state != WORLD_STOPPED && q.state != IDENTITY_LOST) {
                const auto rc = check_targets(q);
                if (rc == KILN_ECS_ERR_BUSY) {
                    // A busy reader has no verdict. Preserve the existing state deadline.
                    const bool waiting = q.state == QUEUED ? now - q.t0 <= kBusyMs :
                                         q.state == STAGED ? now - q.t0 <= kStagedMs :
                                         now - q.t_push <= kTimeoutMs + 5000;
                    if (waiting) continue;
                }
                if (rc != KILN_OK) q.state = IDENTITY_LOST;
            }
            switch (q.state) {
                case QUEUED: {
                    if (q.forced) {
                        q.state = STAGED;
                        work = true;
                        break;
                    }
                    if (g_broken.load() || g_queue_broken.load()) {
                        finish(q, KILN_TELEPORT_FAILED, 0, "teleport was turned off after a fault", results);
                        break;
                    }
                    if (q.guarded && !open_rider(q.guarded->rider, &q.push_ref)) {
                        finish(q, KILN_TELEPORT_FAILED, 0, "rider identity changed", results);
                        break;
                    }
                    std::string why;
                    bool wait = false;
                    if (stage(q, why, wait)) {
                        q.state = STAGED;
                        work = true;
                    } else if (q.guarded || !wait || now - q.t0 > kBusyMs) {
                        finish(q, KILN_TELEPORT_FAILED, 0, why, results);
                    }
                    break;
                }
                case STAGED:
                    if (q.guarded || now - q.t0 > kStagedMs)
                        finish(q, KILN_TELEPORT_FAILED, 0, "kiln.world's program did not run (no server world step)",
                               results);
                    else
                        work = true;
                    break;
                case PUSHED:
                case REMOVING: {
                    uint32_t size = 0;
                    if (q.guarded) {
                        // The command applies at the end of push_step. Only the immediately following
                        // stock update may consume it; an unclaimed packet retains its remove-only flag.
                        if (g_step == q.pushed_step + 1 && publish_guard(q)) break;
                        KilnObjectRef current{};
                        const bool moves = q.licensed && g_step == q.pushed_step + 2 &&
                            g_guard_frame.ran.load(std::memory_order_acquire) &&
                            open_rider(q.guarded->rider, &current);
                        const auto* tc = moves ? component(q.entity, kTeleportCount, &size) : nullptr;
                        if (tc && size && rd<uint8_t>(tc) != q.baseline)
                            finish(q, KILN_TELEPORT_MOVED, 0, "", results);
                        else
                            finish(q, KILN_TELEPORT_FAILED, 0, "guarded stock move refused or unconfirmed", results);
                        break;
                    }
                    const void* tc = component(q.entity, kTeleportCount, &size);
                    if (!exists(q.entity) || (!tc && !q.forced)) {
                        finish(q, KILN_TELEPORT_FAILED, 0, "the entity disappeared", results);
                        break;
                    }
                    if (tc && rd<uint8_t>(tc) != q.baseline) {
                        finish(q, KILN_TELEPORT_MOVED, 0, "", results);
                        break;
                    }
                    if (q.state == PUSHED && now - q.t_push > kTimeoutMs) {
                        q.state = REMOVING;  // the program pushes the kind-4 removal
                        KW_W("teleport #%llu: entity %u did not move within 10 s; removing its Teleport component",
                             static_cast<unsigned long long>(q.id), q.entity);
                    }
                    if (q.state == REMOVING) {
                        if (q.removed && !component(q.entity, kTeleport, nullptr))
                            finish(q, KILN_TELEPORT_FAILED, KILN_TELEPORT_TIMED_OUT,
                                   "no move within 10 s (the ground search never answered?); the Teleport component "
                                   "was removed",
                                   results);
                        else if (now - q.t_push > kTimeoutMs + 5000)
                            finish(q, KILN_TELEPORT_FAILED, KILN_TELEPORT_TIMED_OUT,
                                   "no move within 10 s and the Teleport component could not be removed", results);
                        else
                            work = true;
                    }
                    break;
                }
                case IDENTITY_LOST:
                    finish(q, KILN_TELEPORT_FAILED, 0, "entity or spawn point identity unavailable or changed", results);
                    break;
                case WORLD_STOPPED:
                    finish(q, KILN_TELEPORT_FAILED, 0, "the server world stopped", results);
                    break;
                case DONE: break;
            }
        }
        std::erase_if(g_active, [](const std::unique_ptr<Request>& q) { return q->state == DONE; });
        g_work.store(work, std::memory_order_release);
        g_any.store(!g_active.empty() || !g_incoming.empty(), std::memory_order_release);
    }
    deliver(results);
}

// kiln.world's own program update (system program, worker thread, inside the sim step): the slice's command buffer
// is exclusive to us while we run.
void teleport_in_program(KilnProgramCtx* ctx) {
    if (!g_work.load(std::memory_order_acquire) || g_broken.load(std::memory_order_relaxed)) return;
    if (g_queue_broken.load()) {
        g_broken.store(true);  // pending requests fail in the next Pre
        return;
    }
    std::lock_guard lock(g_mutex);
    bool more = false;
    for (auto& qp : g_active) {
        Request& q = *qp;
        // If a target changed after Pre, leave the failure to the next Pre.
        if ((q.state == STAGED || (q.state == REMOVING && !q.removed)) && check_targets(q) != KILN_OK) continue;
        if (q.state == STAGED) {
            if (q.guarded && !core_entity_live(q.push_ref)) continue;
            auto* r = static_cast<uint8_t*>(queue_push(ctx, 3, static_cast<uint32_t>(L.tp_add_size), q.entity));
            if (!r) {
                more = true;  // buffer full: next step
                continue;
            }
            const uint16_t sz = kTeleportSize;
            std::memcpy(r + L.rec_hashes, &kTeleport, 4);
            std::memcpy(r + L.rec_sizes, &sz, 2);
            std::memcpy(r + L.rec_data, q.payload.data(), kTeleportSize);
            if ((q.flags & KILN_TELEPORT_CHECKPOINT) && q.entity >= 1 && q.entity <= 1023) {
                if (auto* c = static_cast<uint8_t*>(queue_push(ctx, 0x10, 0x10, q.entity)))
                    std::memcpy(c + 0xC, &q.entity, 4);
            }
            q.state = PUSHED;
            if (q.guarded) q.pushed_step = g_step;
            q.t_push = now_ms();
        } else if (q.state == REMOVING && !q.removed) {
            if (queue_remove(ctx, q.entity, kTeleport) == KILN_OK)
                q.removed = true;
            else
                more = true;
        }
    }
    g_work.store(more, std::memory_order_release);
}

}  // namespace kw

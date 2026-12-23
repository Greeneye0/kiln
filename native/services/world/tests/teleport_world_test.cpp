// SPDX-License-Identifier: MIT
// A host can re-enter a world with the same address and player ID. Exercise the actual queues,
// stop, Pre and worker. The Windows-only guarded stock invocation is never reached in this test.
#include <cassert>
#include <cstdio>
#define __finally catch (...) { throw; }
#include "../teleport.cpp"
#undef __finally

namespace kw {
KilnOwner g_owner = 1;
const KilnApi* g_api = nullptr;
Layout L{};
Features F{};
std::atomic<uintptr_t> g_world{0x10000};
std::atomic<bool> g_queue_broken{false};
uint64_t session = 1;
uint64_t game_world_session(uint32_t kind) { assert(kind == KILN_WORLD_SERVER); return session; }
void logf(int, const char*, ...) {}
bool seh_teleport_cb(KilnTeleportFn cb, const KilnTeleportResult* result, void* user, unsigned long*) {
    cb(result, user);
    return true;
}

// Failing a stale request may neither inspect nor mutate the new entity.
bool exists(KilnEntity) { std::abort(); }
KilnResult position(KilnEntity, KilnVec3*) { std::abort(); }
const void* component(KilnEntity, uint32_t, uint32_t*) { std::abort(); }
void* queue_push(KilnProgramCtx*, uint8_t, uint32_t, KilnEntity) { std::abort(); }
bool allow_removal = false;
unsigned removals = 0;
KilnResult queue_remove(KilnProgramCtx*, KilnEntity entity, uint32_t hash) {
    assert(allow_removal && entity == 16 && hash == kTeleport);
    ++removals;
    return KILN_OK;
}
uint32_t component_hash(std::string_view) { std::abort(); }
int64_t m_to_fixed(double) { std::abort(); }
bool seh_copy(void*, const void*, size_t) { std::abort(); }
KilnResult core_entity_open(uint64_t, KilnEntity, KilnObjectRef*) { std::abort(); }
bool core_entity_live(const KilnObjectRef&) { std::abort(); }
bool ecs_prod_available() { std::abort(); }
uint32_t in_program() { return 0; }
bool suspended = true, busy = false, covered = true;
uint32_t subject_serial = 42, pad_serial = 55;
bool lifetime_suspended() { return suspended; }
const char* lifetime_refusal() { return !covered || suspended ? "no coverage" : nullptr; }
KilnResult lifetime_current(KilnEntity entity, uint32_t* serial) {
    *serial = 0;
    if (lifetime_refusal()) return KILN_ERR_UNAVAILABLE;
    if (busy) return KILN_ECS_ERR_BUSY;
    assert(entity == 16 || entity == 1025);
    *serial = entity == 16 ? subject_serial : pad_serial;
    return *serial ? KILN_OK : KILN_ERR_NOT_FOUND;
}
bool game_program_lookup(uint32_t, std::string_view, ProgramRef*) { std::abort(); }
uintptr_t wraps_resolve(uintptr_t, uintptr_t) { std::abort(); }
int32_t game_program_list(uint32_t, int32_t, int32_t, KilnStr*, uint32_t) { std::abort(); }
KilnResult game_program_wrap(KilnOwner, uint32_t, int32_t, int32_t, int32_t, KilnWrapStageFn, void*, KilnHandle*) { std::abort(); }
KilnResult game_wrap_info(KilnHandle, KilnGameWrapInfo*) { std::abort(); }
void* game_slice_slot(KilnGameSlice*, const uint64_t*, int32_t, int32_t, uint32_t*, uint8_t*) { std::abort(); }
bool game_moves = false;
uint8_t applied = 0;
KilnEntity seat = 900;
KilnResult game_slice_run_original(KilnGameSlice*) {
    if (game_moves) applied = 1;
    return KILN_OK;
}
KilnResult game_slice_iterate(KilnGameSlice*, KilnSliceEntityFn, void*) { std::abort(); }
}

// The wrapped program: a seated rider's seat lets go when the game's own update has moved them, in the server world.
static void a_teleported_rider_leaves_the_seat() {
    using namespace kw;
    const departures::Rider rider{16, 900, false};
    KilnGameSlice slice{};
    slice.size = sizeof slice;
    slice.count = 2;
    const auto run = [&](uint32_t kind, bool moves, uint8_t before) {
        slice.world_kind = kind;
        applied = before, seat = 900, game_moves = moves;
        departures::publish({&rider, 1}, [](const departures::Rider&) { return departures::Seat{&applied, &seat}; });
        guarded_teleport_slice(&slice, nullptr);
        return departures::gone().size() == 1 && seat == attachments::kNobody;
    };
    assert(run(KILN_WORLD_SERVER, true, 0));
    assert(!run(KILN_WORLD_SERVER, false, 0) && seat == 900);  // still looks for ground
    assert(!run(KILN_WORLD_SERVER, false, 1) && seat == 900);  // cancelled
    assert(!run(KILN_WORLD_CLIENT, true, 0) && seat == 900);   // the client world of a player who hosts
    departures::publish({}, nullptr);

    // Which teleports were asked for through kiln.world: from the step they are in the engine.
    for (const auto state : {QUEUED, STAGED, PUSHED, REMOVING}) for (const bool guarded : {false, true}) {
        auto q = std::make_unique<Request>();
        q->entity = 16;
        q->state = state;
        if (guarded) q->guarded = std::make_unique<RiderRecoveryTeleportRequest>();
        g_active.push_back(std::move(q));
        assert(teleport_pushed(16) == (state == PUSHED && !guarded) && !teleport_pushed(17));
        g_active.clear();
    }
}

static uint32_t process_side;
static bool looked_up, qualified;
int main(int argc, char**) {
    using namespace kw;
    process_side = argc > 1 ? KILN_SIDE_CLIENT : KILN_SIDE_SERVER;
    a_teleported_rider_leaves_the_seat();
    // The process may prepare the private service in the menu. Missing program
    // and unqualified images still refuse before any game state is touched.
    KilnApi api{};
    api.build_info = [](KilnBuildInfo* b) -> KilnResult {
        b->verified = b->hooks_enabled = 1;
        b->side = process_side;
        return KILN_OK;
    };
    api.feature = [](KilnStr name) { return qualified && std::string_view(name.ptr, name.len) == "qualified/world.rider_teleport"; };
    api.symbol = [](KilnStr name, uintptr_t*) -> KilnResult {
        looked_up = std::string_view(name.ptr, name.len) == "world/GuardedTeleportUpdate";
        return KILN_ERR_NOT_FOUND;
    };
    g_api = &api;
    rider_teleport_ready();
    assert(!looked_up && !g_guard_build);
    qualified = true;
    rider_teleport_ready();
    assert(looked_up && !g_guard_build);
    // An absent pad incarnation cannot identify a particular spawn point, even if a second open would return zero.
    api.on_tick_thread = []() { return false; };
    KilnAttachmentKey rider{16, 7, 1, 42}, pad{1025, 0, 1, 0};
    int64_t target[3]{};
    assert(guarded_pad_target(&rider, &pad, target) == KILN_ERR_INVALID_ARGUMENT);
    // An installed guard must refuse immediately on lost coverage, before any ECS access.
    api.on_tick_thread = []() { return true; };
    g_guard_build = true;
    pad.generation = 2;
    assert(guarded_pad_target(&rider, &pad, target) == KILN_ERR_UNAVAILABLE);
    assert(!guarded_ready());
    g_guard_build = false;
    suspended = false;
    g_api = nullptr;
    F.teleport = F.queue = F.programs = F.entities = true;
    g_transform_source = g_teleport_source = {{0, 8, 16}, 24, 40};
    KilnTeleportRequest req{};
    req.size = sizeof req;
    req.entity = 16;
    unsigned callbacks = 0;
    req.user = &callbacks;
    req.callback = [](const KilnTeleportResult* r, void* user) {
        assert(r->status == KILN_TELEPORT_FAILED && r->entity == 16 && r->request);
        assert(!r->position.x && !r->position.y && !r->position.z && r->reason.len);
        ++*static_cast<unsigned*>(user);
    };
    uint64_t id = 0;
    for (auto state : {STAGED, PUSHED, REMOVING, QUEUED}) {
        assert(teleport(1, &req, &id) == KILN_OK);
        if (state == QUEUED) continue;
        g_incoming.back()->state = state;
        g_active.push_back(std::move(g_incoming.back()));
        g_incoming.pop_back();
    }
    g_work = true;
    assert(teleport(1, &req, &id) == KILN_OK);
    auto guarded = std::make_unique<Request>();
    guarded->guarded = std::make_unique<RiderRecoveryTeleportRequest>();
    guarded->cb = req.callback;
    g_incoming.push_back(std::move(guarded));
    g_world = 0;
    ++session;
    rider_teleport_stop();
    assert(!g_work && !callbacks);
    assert(teleport_cancel(id) == KILN_OK);
    assert(teleport(1, &req, &id) == KILN_ERR_UNAVAILABLE);
    g_world = 0x10000;
    ++session;
    teleport_in_program(nullptr);
    KilnTickInfo tick{};
    tick.step = 1;
    teleport_pre(&tick);
    teleport_pre(&tick);
    assert(callbacks == 4 && !teleports_pending() && !g_any && !g_work);
    std::puts("PASS hosted teleport shutdown, callback cancellation and ID reuse");

    // Keep the same server session. The subject or spawn point changes after
    // submission, either before Pre or between Pre and the worker.
    for (bool replace_pad : {false, true}) {
        req.spawn_point = replace_pad ? 1025 : 0;
        for (auto state : {QUEUED, STAGED, PUSHED, REMOVING}) {
            if (replace_pad && (state == PUSHED || state == REMOVING)) continue;
            const auto prior = callbacks;
            assert(teleport(1, &req, &id) == KILN_OK);
            if (state != QUEUED) {
                g_incoming.back()->state = state;
                g_active.push_back(std::move(g_incoming.back()));
                g_incoming.pop_back();
                g_work = true;
            }
            ++(replace_pad ? pad_serial : subject_serial);
            teleport_in_program(nullptr);
            assert(callbacks == prior);
            teleport_pre(&tick);
            assert(callbacks == prior + 1 && !teleports_pending() && !g_work);
        }
    }
    // A failed capture must never be retried against whoever has the ID later.
    req.spawn_point = 0;
    auto prior = callbacks;
    busy = true;
    assert(teleport(1, &req, &id) == KILN_OK);
    busy = false;
    ++subject_serial;
    teleport_pre(&tick);
    assert(callbacks == prior + 1 && !teleports_pending());
    std::puts("PASS same-world teleport subject and pad reuse, watchdog and unanswered submission");

    // An unanswered lookup after capture defers the operation. A current
    // subject can still be cleaned up, including on a legacy build.
    for (bool enabled : {true, false}) {
        covered = enabled;
        prior = callbacks;
        assert(teleport(1, &req, &id) == KILN_OK);
        g_incoming.back()->state = REMOVING;
        g_incoming.back()->t_push = now_ms();
        g_active.push_back(std::move(g_incoming.back()));
        g_incoming.pop_back();
        if (enabled) {
            busy = true;
            g_work = true;
            teleport_in_program(nullptr);
            teleport_pre(&tick);
            assert(!g_work && callbacks == prior && teleports_pending() == 1);
            busy = false;
        }
        g_work = true;
        const auto before = removals;
        allow_removal = true;
        teleport_in_program(nullptr);
        allow_removal = false;
        assert(removals == before + 1 && g_active.front()->removed);
        rider_teleport_stop();
        teleport_pre(&tick);
        assert(callbacks == prior + 1 && !teleports_pending());
    }
    std::puts("PASS busy retry and valid watchdog removal with and without lifetime coverage");
}

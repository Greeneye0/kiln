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
KilnResult queue_remove(KilnProgramCtx*, KilnEntity, uint32_t) { std::abort(); }
uint32_t component_hash(std::string_view) { std::abort(); }
int64_t m_to_fixed(double) { std::abort(); }
bool seh_copy(void*, const void*, size_t) { std::abort(); }
KilnResult core_entity_open(uint64_t, KilnEntity, KilnObjectRef*) { std::abort(); }
bool core_entity_live(const KilnObjectRef&) { std::abort(); }
bool ecs_prod_available() { std::abort(); }
uint32_t in_program() { return 0; }
bool lifetime_suspended() { return true; }
bool game_program_lookup(uint32_t, std::string_view, ProgramRef*) { std::abort(); }
uintptr_t wraps_resolve(uintptr_t, uintptr_t) { std::abort(); }
int32_t game_program_list(uint32_t, int32_t, int32_t, KilnStr*, uint32_t) { std::abort(); }
KilnResult game_program_wrap(KilnOwner, uint32_t, int32_t, int32_t, int32_t, KilnWrapStageFn, void*, KilnHandle*) { std::abort(); }
KilnResult game_wrap_info(KilnHandle, KilnGameWrapInfo*) { std::abort(); }
void* game_slice_slot(KilnGameSlice*, const uint64_t*, int32_t, int32_t, uint32_t*, uint8_t*) { std::abort(); }
KilnResult game_slice_run_original(KilnGameSlice*) { std::abort(); }
KilnResult game_slice_iterate(KilnGameSlice*, KilnSliceEntityFn, void*) { std::abort(); }
}

static uint32_t process_side;
static bool looked_up, qualified;
int main(int argc, char**) {
    using namespace kw;
    process_side = argc > 1 ? KILN_SIDE_CLIENT : KILN_SIDE_SERVER;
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
}

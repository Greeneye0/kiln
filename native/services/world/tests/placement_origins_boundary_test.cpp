// SPDX-License-Identifier: MIT
#include "../placement_origins_api.h"
#include "../world_internal.h"
#include "services/kiln_engine.h"
#include "services/kiln_window_clock.h"

#include <cassert>
#include <cstdio>

namespace {
constexpr uintptr_t kWorld = 0x1000;
const KilnWorldPlacementOriginApi* scan = nullptr;
uint64_t step = 40, epoch = 3;
uint32_t phase = KILN_WINDOW_PRE, reads = 0;
bool inside_program = false;
const KilnWindowClockApiV1 window{{sizeof(KilnWindowClockApiV1), KILN_WINDOW_CLOCK_VERSION},
    [](KilnWindowStateV1* out) -> KilnResult {
        out->world_epoch = epoch;
        out->step = step;
        out->phase = phase;
        out->world_thread = 1;
        return KILN_OK;
    }};
const KilnEngineApi engine = [] {
    KilnEngineApi api{};
    api.header = {sizeof(api), KILN_ENGINE_VERSION};
    api.identity = [](KilnEngineIdentity* out) -> KilnResult {
        out->status = KILN_ENGINE_EXACT;
        std::strcpy(out->profile_id, "enshrouded-server-27054986");
        return KILN_OK;
    };
    return api;
}();
}

namespace kw {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 9;
Layout L{};
std::atomic<uintptr_t> g_world{kWorld};
bool ecs_prod_available() { return true; }
uint32_t KILN_CALL in_program() { return inside_program; }
KilnResult KILN_CALL t_ecs_registration(uint32_t, uint32_t, KilnEcsRegistrationDetail*) {
    ++reads;
    return KILN_ERR_UNAVAILABLE;
}
bool seh_call(void (*)(void*), void*, unsigned long*) { assert(false); return false; }
void logf(int, const char*, ...) {}
}

int main() {
    KilnApi api{};
    api.on_tick_thread = [] { return true; };
    api.server_world = []() -> uintptr_t { return kWorld; };
    api.session = [](KilnSessionInfo* out) -> KilnResult {
        out->lifecycle = 1;
        out->state = KILN_SESSION_DEDICATED;
        out->sessions[KILN_WORLD_SERVER] = epoch;
        out->steps[KILN_WORLD_SERVER] = step;
        out->worlds[KILN_WORLD_SERVER] = kWorld;
        return KILN_OK;
    };
    api.service = [](KilnStr name, uint32_t) -> const void* {
        const std::string_view id(name.ptr, name.len);
        if (id == KILN_ENGINE_SERVICE) return &engine;
        if (id == KILN_WINDOW_CLOCK_SERVICE) return &window;
        return nullptr;
    };
    api.register_service = [](KilnOwner owner, KilnStr name, const void* table) -> KilnResult {
        assert(owner == kw::g_owner && std::string_view(name.ptr, name.len) == kWorldOriginScan);
        scan = static_cast<const KilnWorldPlacementOriginApi*>(table);
        return KILN_OK;
    };
    kw::g_api = &api;
    kw::placement_origins_register();
    assert(scan && scan->header.size == sizeof(*scan));

    KilnWorldPlacementOriginRequest request{epoch, step, {0, 0, 0}, {1, 1, 1}};
    KilnWorldPlacementOriginResult result{};
    inside_program = true;
    assert(scan->origin_overlap(&request, &result) == KILN_ERR_WRONG_THREAD && reads == 0);
    inside_program = false;
    phase = KILN_WINDOW_SIM;
    assert(scan->origin_overlap(&request, &result) == KILN_OK &&
           result.status == KILN_WORLD_ORIGIN_UNREADABLE && reads == 0);
    phase = KILN_WINDOW_PRE;
    ++request.step;
    assert(scan->origin_overlap(&request, &result) == KILN_OK && reads == 0);
    --request.step;
    assert(scan->origin_overlap(&request, &result) == KILN_OK && reads == 1);
    phase = KILN_WINDOW_POST;
    assert(scan->origin_overlap(&request, &result) == KILN_OK &&
           result.status == KILN_WORLD_ORIGIN_BUDGET && reads == 1);
    request.step = ++step;
    assert(scan->origin_overlap(&request, &result) == KILN_OK && reads == 2);
    request.session = ++epoch;
    assert(scan->origin_overlap(&request, &result) == KILN_OK && reads == 3);
    std::puts("private origin scan phase and quota passed");
}

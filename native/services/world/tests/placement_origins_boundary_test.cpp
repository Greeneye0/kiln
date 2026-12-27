// SPDX-License-Identifier: MIT
#include "../placement_origins_api.h"
#include "../transform_layout.h"
#include "../world_internal.h"
#include "services/kiln_engine.h"
#include "services/kiln_window_clock.h"
#include "placement_origins_fixture.h"

#include <cassert>
#include <chrono>
#include <cstdio>
#include <string_view>
#include <thread>

#ifndef KILN_WORLD_ORIGIN_BUDGET_MS
#error "compile with the provider's test deadline, -DKILN_WORLD_ORIGIN_BUDGET_MS=250 (tests/run.sh)"
#endif

namespace {
// past the provider's deadline (KILN_WORLD_ORIGIN_BUDGET_MS, lengthened for host tests)
constexpr auto kPastDeadline = std::chrono::milliseconds(KILN_WORLD_ORIGIN_BUDGET_MS + 50);
uintptr_t world_at = 0x1000;
const KilnWorldPlacementOriginApi* scan = nullptr;
const KilnWorldOriginRowsApi* batch = nullptr;
constexpr uint32_t kTestComponent = 1234;
uint64_t step = 40, epoch = 3;
uint32_t phase = KILN_WINDOW_PRE, reads = 0;
bool inside_program = false, hosting = false;
uint32_t session_state = KILN_SESSION_DEDICATED;
uint32_t engine_status = KILN_ENGINE_EXACT;
const char* active_profile = "enshrouded-server-27410843";
// The scan's own phase: the provider reads the window clock before the scan and again after it. A change armed here
// lands on the clock's next reading after the scan (window_reads counts them), as a world step or reload would.
uint32_t window_reads = 0, change_at_read = 0;
uint64_t epoch_change = 0;
uint32_t phase_change = 0;
// Registration: unavailable (the first part), or CurrentTransform at index 7 with a layout stamp that changes on the
// read numbered stamp_change_at (the provider's second read follows the scan).
bool registered = false, find_verified = true;
uint32_t stamp_change_at = 0;
// seh_call: how long the guarded scan "takes" before and after it runs
std::chrono::milliseconds stall_before{}, stall_after{};
int64_t chunk_constant = 32;
const KilnWindowClockApiV1 window{{sizeof(KilnWindowClockApiV1), KILN_WINDOW_CLOCK_VERSION},
    [](KilnWindowStateV1* out) -> KilnResult {
        ++window_reads;
        const bool changed = change_at_read && window_reads >= change_at_read;
        out->world_epoch = epoch + (changed ? epoch_change : 0);
        out->step = step;
        out->phase = changed && phase_change ? phase_change : phase;
        out->world_thread = 1;
        return KILN_OK;
    }};
const KilnEngineApi engine = [] {
    KilnEngineApi api{};
    api.header = {sizeof(api), KILN_ENGINE_VERSION};
    api.identity = [](KilnEngineIdentity* out) -> KilnResult {
        out->status = engine_status;
        std::strcpy(out->profile_id, active_profile);
        return KILN_OK;
    };
    return api;
}();
}

namespace kw {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 9;
Layout L{};
std::atomic<uintptr_t> g_world{world_at};
bool ecs_prod_available() { return true; }
bool find_layout_matches(uintptr_t world, uint32_t hash, uint32_t index) {
    return find_verified && world == world_at && hash == kTestComponent && index == 65;
}
uint32_t KILN_CALL in_program() { return inside_program; }
KilnResult KILN_CALL t_ecs_registration(uint32_t kind, uint32_t component, KilnEcsRegistrationDetail* out) {
    ++reads;
    if (!registered) return KILN_ERR_UNAVAILABLE;
    assert(kind == KILN_WORLD_SERVER && (component == kCurrentTransformHash || component == kTestComponent) && out->size == sizeof *out);
    out->status = KILN_ECS_OK;
    out->component = component;
    out->storage_hash = component;
    out->index = component == kCurrentTransformHash ? 7 : 65;
    out->runtime_size = 56;
    out->layout_stamp = 0x5eed + (stamp_change_at && reads >= stamp_change_at ? 1 : 0);
    return KILN_OK;
}
bool seh_call(void (*fn)(void*), void* context, unsigned long*) {
    assert(registered);
    std::this_thread::sleep_for(stall_before);
    fn(context);
    std::this_thread::sleep_for(stall_after);
    return true;
}
void logf(int, const char*, ...) {}
}

int main(int argc, char**) {
    hosting = argc > 1;
    session_state = hosting ? KILN_SESSION_HOST : KILN_SESSION_DEDICATED;
    active_profile = hosting ? "enshrouded-client-27410447" : "enshrouded-server-27410843";
    KilnApi api{};
    api.on_tick_thread = [] { return true; };
    api.server_world = []() -> uintptr_t { return world_at; };
    api.session = [](KilnSessionInfo* out) -> KilnResult {
        out->lifecycle = 1;
        out->state = session_state;
        if (hosting) out->worlds[KILN_WORLD_CLIENT] = 0x9000;
        out->sessions[KILN_WORLD_SERVER] = epoch;
        out->steps[KILN_WORLD_SERVER] = step;
        out->worlds[KILN_WORLD_SERVER] = world_at;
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
        batch = static_cast<const KilnWorldOriginRowsApi*>(table);
        scan = &batch->base;
        return KILN_OK;
    };
    kw::g_api = &api;
    kw::placement_origins_register();
    assert(scan && scan->header.size == sizeof(*batch) && batch->positions);

    KilnWorldPlacementOriginRequest request{epoch, step, {0, 0, 0}, {1, 1, 1}};
    KilnWorldPlacementOriginResult result{};
    // Profile qualification gate: exact qualified profiles pass; unknown, prefix-suffixed and non-exact profiles refuse.
    phase = KILN_WINDOW_SIM;
    for (const char* ok_profile : {"enshrouded-server-27054986", "enshrouded-server-27235125",
                                   "enshrouded-server-27410843", "enshrouded-client-27234833",
                                   "enshrouded-client-27410447"}) {
        active_profile = ok_profile;
        assert(scan->origin_overlap(&request, &result) == KILN_OK &&
               result.status == KILN_WORLD_ORIGIN_UNREADABLE && reads == 0);
    }
    for (const char* bad_profile : {"", "enshrouded-server-99999999", "enshrouded-client-99999999",
                                    "enshrouded-server-27410843-other", "enshrouded-client-27410447-other",
                                    "enshrouded-client-27063612"}) {
        active_profile = bad_profile;
        assert(scan->origin_overlap(&request, &result) == KILN_ERR_UNAVAILABLE && reads == 0);
    }
    active_profile = hosting ? "enshrouded-client-27410447" : "enshrouded-server-27410843";
    engine_status = KILN_ENGINE_EXACT + 1;
    assert(scan->origin_overlap(&request, &result) == KILN_ERR_UNAVAILABLE && reads == 0);
    engine_status = KILN_ENGINE_EXACT;
    phase = KILN_WINDOW_PRE;
    if (hosting) {
        session_state = KILN_SESSION_REMOTE;
        assert(scan->origin_overlap(&request, &result) == KILN_OK && reads == 0);
        session_state = KILN_SESSION_HOST;
    }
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

    // The provider over a world above the old 16,384-entry bound: the layout the dedicated profile's sigdb gives.
    api.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        const std::string_view id(name.ptr, name.len);
        if (id == "world/entity.chunk") return *out = chunk_constant, KILN_OK;
        if (id == "world/entity.index") return *out = 48, KILN_OK;
        if (id == "world/layout.strides") return *out = 128, KILN_OK;
        if (id == "world/layout.offsets") return *out = 64, KILN_OK;
        return KILN_ERR_NOT_FOUND;
    };
    kw::L.world_storage = 0;
    kw::L.storage_entities = 0;
    kw::L.map = {8, 0, 16, 24, 32};
    kw::L.entity_id = 16;
    kw::L.entity_layout = 24;
    origin_fixture::BigWorld world(22498);
    world_at = world.world();
    kw::g_world.store(world_at);
    registered = true;
    phase = KILN_WINDOW_PRE;
    const auto next = [&] {
        request = {epoch, ++step, {10, 4.35, -10}, {0.9, 1.35, 1.7}};
        result = {};
        reads = window_reads = change_at_read = stamp_change_at = 0;
        epoch_change = phase_change = 0;
        stall_before = stall_after = {};
        return scan->origin_overlap(&request, &result);
    };
    assert(next() == KILN_OK && result.status == KILN_WORLD_ORIGIN_CLEAR && result.visited == 22498 && reads == 2);
    world.position(7, 10, 4, -10);
    assert(next() == KILN_OK && result.status == KILN_WORLD_ORIGIN_OCCUPIED && result.visited == 22498);
    // one scan per authoritative step: a second request in the step defers without reading the registration
    assert(scan->origin_overlap(&request, &result) == KILN_OK && result.status == KILN_WORLD_ORIGIN_BUDGET && reads == 2);
    std::puts("private origin scan at 22,498 entities: clear, occupied, one scan per step");

    // The combat pass has its own caller and never consumes the placement query's quota.
    std::vector<KilnWorldOriginRow> rows(world.count);
    uint32_t count = 1;
    const auto positions = [&] { return batch->positions(kTestComponent, rows.data(), rows.size(), &count); };
    find_verified = false;  // find has switched to GetComponent after a bitset disagreement
    assert(positions() == kWorldRowsLayout && count == 0);
    find_verified = true;
    assert(positions() == KILN_OK && count == 0);
    origin_fixture::put<uint64_t>(world.with.data(), 8, 2); // in-place component add
    assert(positions() == KILN_OK && count == world.transforms());
    assert(rows[7].entity == world.kFirstId + 7 && rows[7].position.x == 10 && rows[7].position.z == -10);
    world.position(7, -18, 4, -10);
    assert(positions() == KILN_OK && rows[7].position.x == -18);
    assert(batch->positions(kTestComponent, rows.data(), 1, &count) == KILN_ERR_BUFFER_TOO_SMALL && count == 0);
    phase = KILN_WINDOW_SIM;
    assert(positions() != KILN_OK && count == 0);
    phase = KILN_WINDOW_PRE;
    reads = 0;
    stamp_change_at = 4;
    assert(positions() == kWorldRowsLayout && count == 0);
    stamp_change_at = 0;
    window_reads = 0;
    change_at_read = 2;
    epoch_change = 1;
    assert(positions() == kWorldRowsClock && count == 0);
    change_at_read = epoch_change = 0;
    request.step = ++step;
    assert(positions() == KILN_OK && count == world.transforms());
    assert(scan->origin_overlap(&request, &result) == KILN_OK && result.status == KILN_WORLD_ORIGIN_CLEAR);
    std::puts("filtered contact positions: live order and movement, short output, phase, registration, epoch and independent quota");

    // A complete combat pass can cost more than the placement deadline and still beat find plus
    // individual lookups. A late answer must still be rejected, including a delay after the walk.
    stall_before = kPastDeadline;
    assert(positions() == KILN_OK && count == world.transforms());
    stall_before = {};
    stall_after = 4 * kPastDeadline;
    assert(positions() == kWorldRowsDeadline && count == 0);
    stall_after = {};

    // The world epoch, the phase or the CurrentTransform registration changing across the scan leaves no answer.
    for (const bool occupied : {false, true}) {
        world.position(7, 10, occupied ? 4 : 40, -10);
        const auto changed = [&](uint64_t epoch_by, uint32_t to_phase, uint32_t at_read, uint32_t stamp_at) {
            request = {epoch, ++step, {10, 4.35, -10}, {0.9, 1.35, 1.7}};
            result = {};
            reads = window_reads = 0;
            epoch_change = epoch_by, phase_change = to_phase, change_at_read = at_read, stamp_change_at = stamp_at;
            stall_before = stall_after = {};
            return scan->origin_overlap(&request, &result);
        };
        assert(changed(1, 0, 2, 0) == KILN_OK && result.status == KILN_WORLD_ORIGIN_UNREADABLE && window_reads == 2);
        assert(changed(1, 0, 3, 0) == KILN_OK && result.status == KILN_WORLD_ORIGIN_UNREADABLE && window_reads == 3);
        assert(changed(0, KILN_WINDOW_POST, 2, 0) == KILN_OK && result.status == KILN_WORLD_ORIGIN_UNREADABLE);
        assert(changed(0, 0, 0, 2) == KILN_OK && result.status == KILN_WORLD_ORIGIN_UNREADABLE && reads == 2);
        // a world epoch that moved on takes a fresh quota: the next step's scan answers again
        epoch += 1;
        assert(next() == KILN_OK &&
               result.status == (occupied ? KILN_WORLD_ORIGIN_OCCUPIED : KILN_WORLD_ORIGIN_CLEAR));
    }
    std::puts("private origin scan: an epoch, phase or registration change across the scan leaves no answer");

    // The deadline (3 ms in the product): a scan that starts late, or whose answer comes back late, defers, clear or occupied.
    for (const bool occupied : {false, true}) {
        world.position(7, 10, occupied ? 4 : 40, -10);
        request = {epoch, ++step, {10, 4.35, -10}, {0.9, 1.35, 1.7}};
        reads = window_reads = change_at_read = stamp_change_at = 0;
        stall_before = kPastDeadline, stall_after = {};
        assert(scan->origin_overlap(&request, &result) == KILN_OK && result.status == KILN_WORLD_ORIGIN_BUDGET &&
               result.visited == 0);
        request = {epoch, ++step, {10, 4.35, -10}, {0.9, 1.35, 1.7}};
        stall_before = {}, stall_after = kPastDeadline;
        assert(scan->origin_overlap(&request, &result) == KILN_OK && result.status == KILN_WORLD_ORIGIN_BUDGET &&
               result.visited == 22498);
    }
    std::puts("private origin scan: past the deadline it defers");

    // An unknown layout or an oversized world refuses before the map is read.
    world.position(7, 10, 4, -10);
    chunk_constant = 40;
    assert(next() == KILN_OK && result.status == KILN_WORLD_ORIGIN_UNREADABLE && result.visited == 0);
    chunk_constant = 32;
    world.set_count(kw::placement::kMaxRecords + 1);
    assert(positions() == kWorldRowsLimit && count == 0);
    assert(next() == KILN_OK && result.status == KILN_WORLD_ORIGIN_LIMIT && result.visited == 0);
    world.set_count(22498);
    assert(next() == KILN_OK && result.status == KILN_WORLD_ORIGIN_OCCUPIED);
    std::puts("private origin scan: unknown layout unreadable, oversized world limited");
}

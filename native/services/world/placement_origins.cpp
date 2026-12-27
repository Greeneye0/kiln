// SPDX-License-Identifier: MIT
// gate: binder frame (kiln.world: kiln.queries' private placement-origin read of the live server entity map, read-only, in a world-safe phase)
#include "placement_origins_scan.h"

#include "services/kiln_engine.h"
#include "transform_layout.h"
#include "world_internal.h"
#include "wraps.h"

#include <windows.h>

namespace kw {
namespace {

using placement::Timer;
// The soft scan deadline. Host tests compile this file with a longer one, so a loaded runner never turns an answer they
// expect into a deferral; they stall past it to test the deferral itself. Every product build targets Windows, where the
// macro is refused, so no flag a build inherits (CXXFLAGS reach native/build.sh's first configure) can lengthen it.
#if defined(KILN_WORLD_ORIGIN_BUDGET_MS) && defined(_WIN32)
#error "KILN_WORLD_ORIGIN_BUDGET_MS is for host tests only: a Windows build keeps the 3 ms product deadline"
#endif
#ifdef KILN_WORLD_ORIGIN_BUDGET_MS
constexpr auto kOriginBudget = std::chrono::milliseconds(KILN_WORLD_ORIGIN_BUDGET_MS);
constexpr auto kPositionBudget = 2 * kOriginBudget;
#else
constexpr auto kOriginBudget = std::chrono::milliseconds(3);
// Unlike placement, a deferral here forces a second walk plus thousands of individual reads.
// At 22,500 entities under Wine the batch took 3.7 ms (p99 5 ms) against 6.4 ms for the full path.
// Leave room for scheduling jitter without changing placement or rider landing.
constexpr auto kPositionBudget = std::chrono::milliseconds(8);
#endif

struct OriginClock {
    uintptr_t world{};
    uint32_t generation{};
    uint32_t phase{};
    uint64_t epoch{};
    bool operator==(const OriginClock&) const = default;
};

OriginClock clock(const KilnWorldPlacementOriginRequest& request, KilnWindowStateV1& state) {
    if (!g_api->session || !g_api->server_world) return {};
    const auto* window = static_cast<const KilnWindowClockApiV1*>(
        g_api->service(kstr(KILN_WINDOW_CLOCK_SERVICE), KILN_WINDOW_CLOCK_VERSION));
    if (!window || window->header.size < sizeof(KilnWindowClockApiV1) || !window->get) return {};
    state.size = sizeof state;
    if (window->get(&state) != KILN_OK || !state.world_epoch || state.step != request.step ||
        !kiln_window_world_safe(&state, GetCurrentThreadId())) return {};
    KilnSessionInfo info{};
    info.size = sizeof info;
    if (g_api->session(&info) != KILN_OK || !info.lifecycle ||
        (info.state != KILN_SESSION_DEDICATED && info.state != KILN_SESSION_HOST) ||
        info.sessions[KILN_WORLD_SERVER] != request.session || info.steps[KILN_WORLD_SERVER] != request.step) return {};
    const auto world = info.worlds[KILN_WORLD_SERVER];
    if (!world || world != g_api->server_world() || world != g_world.load(std::memory_order_acquire)) return {};
    return {world, info.generation, state.phase, state.world_epoch};
}

bool profile_has_origins() {
    if (!ecs_prod_available()) return false;
    const auto* engine = static_cast<const KilnEngineApi*>(g_api->service(kstr(KILN_ENGINE_SERVICE), KILN_ENGINE_VERSION));
    if (!engine || engine->header.size < offsetof(KilnEngineApi, identity) + sizeof engine->identity ||
        !engine->identity) return false;
    KilnEngineIdentity image{};
    image.size = sizeof image;
    return engine->identity(&image) == KILN_OK && image.status == KILN_ENGINE_EXACT &&
        (std::strncmp(image.profile_id, "enshrouded-server-27054986", sizeof image.profile_id) == 0 ||
         std::strncmp(image.profile_id, "enshrouded-server-27235125", sizeof image.profile_id) == 0 ||
         std::strncmp(image.profile_id, "enshrouded-server-27410843", sizeof image.profile_id) == 0 ||
         std::strncmp(image.profile_id, "enshrouded-client-27234833", sizeof image.profile_id) == 0 ||
         std::strncmp(image.profile_id, "enshrouded-client-27410447", sizeof image.profile_id) == 0);
}

bool checked_layout(placement::Layout& out, const KilnEcsRegistrationDetail& reg) {
    if (!L.map.ok() || L.world_storage < 0 || L.storage_entities < 0 || L.entity_id != 16 || L.entity_layout != 24 ||
        reg.status != KILN_ECS_OK || reg.component != kCurrentTransformHash || reg.index >= 1024 ||
        reg.runtime_size < kTransformMinSize || reg.runtime_size > UINT16_MAX) return false;
    int64_t column_stride = -1, column_offset = -1, storage = -1, row = -1;
    if (g_api->constant(kstr("world/entity.chunk"), &storage) != KILN_OK || storage != 32 ||
        g_api->constant(kstr("world/entity.index"), &row) != KILN_OK || row != 48 ||
        g_api->constant(kstr("world/layout.strides"), &column_stride) != KILN_OK ||
        g_api->constant(kstr("world/layout.offsets"), &column_offset) != KILN_OK ||
        column_offset <= 0 || column_stride <= column_offset || column_stride > 0x10000) return false;

    const auto map_field = [](int64_t offset) { return static_cast<size_t>(L.storage_entities + offset); };
    out = {static_cast<size_t>(L.world_storage), map_field(L.map.cap), map_field(L.map.bits),
           map_field(L.map.keys), map_field(L.map.values), map_field(L.map.count),
           static_cast<size_t>(L.entity_id), static_cast<size_t>(L.entity_layout), static_cast<size_t>(storage),
           static_cast<size_t>(row), static_cast<size_t>(column_stride), static_cast<size_t>(column_offset),
           static_cast<uint16_t>(reg.index), static_cast<uint16_t>(reg.runtime_size)};
    return true;
}

struct Scan {
    uintptr_t world;
    const placement::Layout& layout;
    const KilnWorldPlacementOriginRequest& request;
    Timer::time_point deadline;
    placement::Answer answer{};
};

void scan_guarded(void* context) {
    auto& run = *static_cast<Scan*>(context);
    run.answer = placement::scan(run.world, run.layout, run.request.center, run.request.half_extents, run.deadline);
}

bool valid_box(const KilnWorldPlacementOriginRequest& request) {
    const auto& p = request.center;
    const auto& h = request.half_extents;
    return std::isfinite(p.x) && std::isfinite(p.y) && std::isfinite(p.z) &&
        std::isfinite(h.x) && std::isfinite(h.y) && std::isfinite(h.z) &&
        h.x >= 0 && h.y >= 0 && h.z >= 0;
}

KilnResult KILN_CALL t_placement_origin_overlap(const KilnWorldPlacementOriginRequest* request,
                                                 KilnWorldPlacementOriginResult* out) {
    const auto start = Timer::now();
    if (!request || !out || !request->session || !request->step || !valid_box(*request)) return KILN_ERR_INVALID_ARGUMENT;
    *out = {};
    if (!g_api->on_tick_thread() || in_program()) return KILN_ERR_WRONG_THREAD;
    if (!profile_has_origins()) return KILN_ERR_UNAVAILABLE;
    KilnWindowStateV1 state{};
    const auto before = clock(*request, state);
    if (!before.world) return KILN_OK;
    static placement::ScanQuota quota;
    if (!quota.take(state)) {
        out->status = KILN_WORLD_ORIGIN_BUDGET;
        return KILN_OK;
    }

    KilnEcsRegistrationDetail first{}, after{};
    first.size = sizeof first;
    after.size = sizeof after;
    placement::Layout layout{};
    if (t_ecs_registration(KILN_WORLD_SERVER, kCurrentTransformHash, &first) != KILN_OK ||
        !checked_layout(layout, first)) return KILN_OK;
    Scan run{before.world, layout, *request, start + kOriginBudget};
    unsigned long fault{};
    if (!seh_call(&scan_guarded, &run, &fault)) return KILN_OK;
    out->visited = run.answer.visited;
    if (clock(*request, state) != before) return KILN_OK;
    if (run.answer.status == KILN_WORLD_ORIGIN_CLEAR || run.answer.status == KILN_WORLD_ORIGIN_OCCUPIED) {
        if (t_ecs_registration(KILN_WORLD_SERVER, kCurrentTransformHash, &after) != KILN_OK ||
            after.status != KILN_ECS_OK || after.component != first.component ||
            first.layout_stamp != after.layout_stamp || first.index != after.index ||
            first.runtime_size != after.runtime_size || clock(*request, state) != before) return KILN_OK;
        if (Timer::now() >= run.deadline) {
            out->status = KILN_WORLD_ORIGIN_BUDGET;
            return KILN_OK;
        }
    }
    out->status = run.answer.status;
    return KILN_OK;
}

struct RowScan {
    uintptr_t world;
    placement::Layout layout;
    placement::FilteredRows filter;
    Timer::time_point deadline;
    placement::Answer answer{};
};

void rows_guarded(void* context) {
    auto& run = *static_cast<RowScan*>(context);
    run.answer = placement::scan<Timer, true>(run.world, run.layout, {}, {}, run.deadline, &run.filter);
}

// A separate consumer from placement: no overlap query is displaced by a death on the same step.
// Like find(), visit occupied slots in map order. Like origin_overlap(), discard the entire read on a
// clock, registration, layout, capacity or deadline failure. Combat then runs the ordinary find path.
KilnResult KILN_CALL t_positions(uint32_t component, KilnWorldOriginRow* rows, uint32_t capacity, uint32_t* count) {
    if (count) *count = 0;
    if (!component || !rows || !capacity || !count) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_api->on_tick_thread() || in_program()) return KILN_ERR_WRONG_THREAD;
    const auto deadline = Timer::now() + kPositionBudget;
    KilnSessionInfo info{};
    info.size = sizeof info;
    if (!g_api->session || g_api->session(&info) != KILN_OK || !profile_has_origins()) return KILN_ERR_UNAVAILABLE;
    const KilnWorldPlacementOriginRequest request{info.sessions[KILN_WORLD_SERVER], info.steps[KILN_WORLD_SERVER], {}, {}};
    KilnWindowStateV1 state{};
    const auto before = clock(request, state);
    if (!before.world || before.phase != KILN_WINDOW_PRE) return kWorldRowsClock;
    KilnEcsRegistrationDetail transform{}, required{};
    transform.size = sizeof transform;
    required.size = sizeof required;
    placement::Layout layout{};
    if (t_ecs_registration(KILN_WORLD_SERVER, kCurrentTransformHash, &transform) != KILN_OK ||
        !checked_layout(layout, transform) ||
        t_ecs_registration(KILN_WORLD_SERVER, component, &required) != KILN_OK ||
        required.status != KILN_ECS_OK || required.component != component || required.storage_hash != component ||
        required.index >= 1024 || !required.runtime_size || required.layout_stamp != transform.layout_stamp ||
        !find_layout_matches(before.world, component, required.index))
        return kWorldRowsLayout;
    RowScan run{before.world, layout, {required.index, rows, capacity}, deadline};
    unsigned long fault{};
    if (!seh_call(&rows_guarded, &run, &fault)) return kWorldRowsUnreadable;
    if (run.answer.status == KILN_WORLD_ORIGIN_BUDGET) return kWorldRowsDeadline;
    if (run.answer.status == KILN_WORLD_ORIGIN_LIMIT) return kWorldRowsLimit;
    if (run.answer.rows > capacity) return KILN_ERR_BUFFER_TOO_SMALL;
    if (run.answer.status != KILN_WORLD_ORIGIN_CLEAR) return kWorldRowsUnreadable;
    if (clock(request, state) != before) return kWorldRowsClock;
    for (const auto& reg : {transform, required}) {
        KilnEcsRegistrationDetail after{};
        after.size = sizeof after;
        if (t_ecs_registration(KILN_WORLD_SERVER, reg.component, &after) != KILN_OK || after.status != KILN_ECS_OK ||
            after.component != reg.component || after.index != reg.index || after.layout_stamp != reg.layout_stamp ||
            after.storage_hash != reg.storage_hash || after.runtime_size != reg.runtime_size) return kWorldRowsLayout;
    }
    if (clock(request, state) != before) return kWorldRowsClock;
    if (Timer::now() >= deadline) return kWorldRowsDeadline;
    *count = run.answer.rows;
    return KILN_OK;
}

const KilnWorldOriginRowsApi table{
    {{sizeof(KilnWorldOriginRowsApi), kWorldOriginScanVersion}, &t_placement_origin_overlap}, &t_positions,
};

}  // namespace

void placement_origins_register() {
    if (g_api->register_service(g_owner, kstr(kWorldOriginScan), &table) != KILN_OK)
        KW_W("the private origin scanner could not be published");
}

}  // namespace kw

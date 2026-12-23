// SPDX-License-Identifier: MIT
// gate: binder localPlayer (reads ecs::VoxelGrid of the server or the client world for kiln.queries.cells: the ground under a point, ball and box casts; reads only)
// gate: raw-function calls build/VoxelGridRead and build/VoxelGridReady, resolved through kiln::gate::functions, at their addresses: their typed calls are bound to the server's tick thread, the client world is asked from the caller's thread (the engine's own reader locks); build/voxel.base_size is a global float
// kiln.queries.cells (services/kiln_queries.h "the world's own cells", since 0.2.0-dev.33.28).
//
// The way is kiln.camera's (native/services/camera/voxel_source.cpp) and kiln.client.build_cursor's: a world's
// ecs::VoxelGrid holds the interface the game filled in {wrapper, read, origin, ready, ...} (sigdb feature build.read,
// docs/re/build.md). `ready` says whether the streaming tile under a point is loaded and `read` copies a box of cells;
// both take the engine's own reader locks and allocate nothing, and `ready` is always asked first, so nothing is streamed
// in. The server world is looked up in the question itself (tick thread); the client world before each of its steps, on
// its own thread. A question takes the world's lock of ours, which the world's stop takes too, so no read outlives it.
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>

#ifdef _WIN32
#include <windows.h>
#endif

#include "cells_core.h"
#include "game_functions/build.g.h"
#include "internal.h"
#include "seh.h"

namespace kq {
namespace {

namespace gf = kiln::gate::functions;
namespace kc = cells;

constexpr char kFeature[] = "queries.cells";
// kiln-game-value: sigdb build/VoxelGridRead (the engine's vertical range, as kiln.build: 8192 cells of 0.5 m)
constexpr int32_t kVerticalCells = 8192;
constexpr int64_t kMaxField = 0x10000;
constexpr uint32_t kMaxTiles = 65536;
constexpr double kMaxCoordinate = 2147483647.0;
constexpr double kDegrees = 0.017453292519943295;

struct ReadRequest {
    uint16_t* data;
    uint64_t count;
    uint32_t dims[3];
    uint32_t level;
    int32_t origin[3];
    uint32_t pad;
};
// kiln-game-value: sigdb build/VoxelGridRead (its 48-byte request, shared with kiln.build)
static_assert(sizeof(ReadRequest) == 48, "the engine's voxel read request");
using ReadFn = bool (*)(const ReadRequest* request, void* wrapper);
using ReadyFn = bool (*)(void* wrapper, const float* point4);

// Resolved at start, then never changed.
struct Game {
    uintptr_t read = 0, ready = 0;
    int64_t grid = 0, world = 0, level = 0, initialized = 0, store = 0, unavailable = 0, origin = 0, levels = 0, stride = 0;
    double cell = 0;
} g_game;
std::string g_why;               // why it is off from the start
std::atomic<bool> g_on{false};  // latched off by a fault: never back on in this process

// One live world's cells, and what was read of them.
struct Binding {
    uint32_t session = 0;
    uintptr_t world = 0, wrapper = 0;
    kc::Grid grid;
    int32_t tile[2] = {0, 0};  // cells of a streaming tile along x and z
};
struct Bound {
    std::mutex mutex;
    Binding now;  // under mutex
    kc::Cache cache;
    std::atomic<uint32_t> session{0};  // of `now`, 0: nothing bound (a step that changes nothing costs two loads)
    std::atomic<uintptr_t> world{0};
} g_server, g_client;

void say(int32_t level, const std::string& text) {
    if (g_api && g_api->log) g_api->log(g_owner, level, KilnStr{text.data(), text.size()});
}

// No object with a destructor in these frames, as __try requires. False: it faulted (in the host tests: it threw).
bool guarded_ready(uintptr_t fn, uintptr_t wrapper, const float* point4, bool* out) {
#ifdef _WIN32
    __try {
        *out = reinterpret_cast<ReadyFn>(fn)(reinterpret_cast<void*>(wrapper), point4);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
#else
    try {
        *out = reinterpret_cast<ReadyFn>(fn)(reinterpret_cast<void*>(wrapper), point4);
        return true;
    } catch (...) {
        return false;
    }
#endif
}
bool guarded_read(uintptr_t fn, uintptr_t wrapper, const ReadRequest* request, bool* out) {
#ifdef _WIN32
    __try {
        *out = reinterpret_cast<ReadFn>(fn)(request, reinterpret_cast<void*>(wrapper));
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
#else
    try {
        *out = reinterpret_cast<ReadFn>(fn)(request, reinterpret_cast<void*>(wrapper));
        return true;
    } catch (...) {
        return false;
    }
#endif
}

class GameCells final : public kc::Source {
public:
    explicit GameCells(const Binding& b) : b_(b) {}
    kc::Read read(const int32_t first[3], uint16_t out[kc::kBlockCells]) override {
        // a tile is whole blocks, so a block is in one tile: its middle is asked
        const int32_t tx = first[0] / b_.tile[0], tz = first[2] / b_.tile[1];
        alignas(16) const float middle[4] = {static_cast<float>(b_.grid.origin[0] + (tx + 0.5) * b_.tile[0] * b_.grid.cell),
                                             static_cast<float>(b_.grid.origin[1] + (first[1] + 0.5) * b_.grid.cell),
                                             static_cast<float>(b_.grid.origin[2] + (tz + 0.5) * b_.tile[1] * b_.grid.cell), 0.0f};
        bool ready = false, ok = false;
        if (!guarded_ready(g_game.ready, b_.wrapper, middle, &ready)) return kc::Read::Failed;
        if (!ready) return kc::Read::NotLoaded;
        const ReadRequest request{out, kc::kBlockCells, {kc::kEdge, kc::kEdge, kc::kEdge}, static_cast<uint32_t>(g_game.level),
                                  {first[0], first[1], first[2]}, 0};
        if (!guarded_read(g_game.read, b_.wrapper, &request, &ok)) return kc::Read::Failed;
        return ok ? kc::Read::Loaded : kc::Read::NotLoaded;
    }

private:
    const Binding& b_;
};

void report(uint32_t state, uint32_t reason, const char* why) {
    if (!g_caps || !g_caps->report) return;
    g_caps->report(g_owner, KilnStr{kFeature, sizeof kFeature - 1}, state, reason, KilnStr{why, std::strlen(why)});
}

template <typename T>
bool copy_at(uintptr_t at, T* out) {
    return at > 0x10000 && seh_copy(at, out, sizeof(T));
}

// A world's cell grid, on that world's thread. False: not (yet) there, or not what this build's layout says.
bool resolve_world(uintptr_t world, Binding* out) {
    const uintptr_t grid = g_api->singleton(world, KilnStr{"ecs::VoxelGrid", 14});
    uint64_t face[4] = {};
    if (!grid || !copy_at(grid + static_cast<uintptr_t>(g_game.grid), &face)) return false;
    const uintptr_t wrapper = static_cast<uintptr_t>(face[0]);
    if (!wrapper || static_cast<uintptr_t>(face[1]) != g_game.read || static_cast<uintptr_t>(face[3]) != g_game.ready) return false;
    uintptr_t voxels = 0, store = 0;
    uint32_t initialized = 0, level[4] = {};  // cells of a tile along x and z, tiles along x and z
    uint8_t unavailable = 1;
    float origin[3] = {};
    if (!copy_at(wrapper + static_cast<uintptr_t>(g_game.world), &voxels) ||
        !copy_at(voxels + static_cast<uintptr_t>(g_game.initialized), &initialized) || !initialized ||
        !copy_at(voxels + static_cast<uintptr_t>(g_game.store), &store) ||
        !copy_at(store + static_cast<uintptr_t>(g_game.unavailable), &unavailable) || unavailable ||
        !copy_at(voxels + static_cast<uintptr_t>(g_game.origin), &origin) ||
        !copy_at(voxels + static_cast<uintptr_t>(g_game.levels + g_game.level * g_game.stride), &level))
        return false;
    for (int i = 0; i < 2; ++i)
        if (level[i] < kc::kEdge || level[i] % kc::kEdge || level[i] > kMaxTiles || !level[2 + i] || level[2 + i] > kMaxTiles ||
            static_cast<uint64_t>(level[i]) * level[2 + i] > (uint64_t(1) << 24))
            return false;
    for (int a = 0; a < 3; ++a) {
        if (!std::isfinite(origin[a])) return false;
        out->grid.origin[a] = origin[a];
    }
    out->grid.cell = g_game.cell;
    out->grid.cells[0] = static_cast<int32_t>(level[0] * level[2]);
    out->grid.cells[1] = kVerticalCells;
    out->grid.cells[2] = static_cast<int32_t>(level[1] * level[3]);
    out->tile[0] = static_cast<int32_t>(level[0]), out->tile[1] = static_cast<int32_t>(level[1]);
    out->wrapper = wrapper;
    return true;
}

void unbind_locked(Bound& b) {
    b.now = Binding{};
    b.cache.clear();
    b.session.store(0, std::memory_order_release);
    b.world.store(0, std::memory_order_release);
}

// Binds the live world of `kind` if it is not the one bound. On that world's thread.
void bind(Bound& b, uint32_t kind) {
    KilnSessionInfo s{};
    s.size = sizeof s;
    if (g_api->session(&s) != KILN_OK) return;
    const uint32_t session = s.sessions[kind];
    const uintptr_t world = g_api->world(kind);
    if (session && world && b.session.load(std::memory_order_acquire) == session && b.world.load(std::memory_order_acquire) == world) return;
    Binding found;
    const bool there = session && world && resolve_world(world, &found);
    std::lock_guard lock(b.mutex);
    unbind_locked(b);
    if (!there) return;  // asked again at the next step or question
    found.session = session;
    found.world = world;
    b.now = found;
    b.session.store(session, std::memory_order_release);
    b.world.store(world, std::memory_order_release);
}

void KILN_CALL on_client_pre(const KilnTickInfo*, void*) {
    if (g_on.load(std::memory_order_acquire)) bind(g_client, KILN_WORLD_CLIENT);
}

// What both calls need of this build. False: *why says what is missing.
bool setup(std::string* why) {
    const auto str = [](const char* s) { return KilnStr{s, std::strlen(s)}; };
    if (g_api->size < offsetof(KilnApi, session) + sizeof g_api->session || !g_api->singleton || !g_api->session || !g_api->world ||
        !g_api->side || !g_api->subscribe_world_tick)
        return *why = "this Kiln core has no client worlds", false;
    for (const char* row : {"build.read", "singletons"})
        if (!g_api->feature || !g_api->feature(str(row))) return *why = std::string("the sigdb row ") + row + " is off on this game build", false;
    g_game.read = gf::build::voxelGridRead::address();
    g_game.ready = gf::build::voxelGridReady::address();
    if (!g_game.read || !g_game.ready) return *why = "symbols build/VoxelGridRead and build/VoxelGridReady are not resolved on this game build", false;
    const struct {
        const char* name;
        int64_t* out;
        int64_t max;
    } constants[] = {{"build/grid.interface", &g_game.grid, kMaxField},          {"build/wrapper.world", &g_game.world, kMaxField},
                     {"build/voxel.level", &g_game.level, 12},                   {"build/world.initialized", &g_game.initialized, kMaxField},
                     {"build/world.store", &g_game.store, kMaxField},            {"build/store.unavailable", &g_game.unavailable, kMaxField},
                     {"build/world.origin", &g_game.origin, kMaxField},          {"build/world.levels", &g_game.levels, kMaxField},
                     {"build/level.stride", &g_game.stride, kMaxField}};
    for (const auto& c : constants)
        if (g_api->constant(str(c.name), c.out) != KILN_OK || *c.out < 0 || *c.out >= c.max)
            return *why = std::string("constant ") + c.name + " is not usable on this game build", false;
    uintptr_t at = 0;
    float base = 0;
    if (g_api->symbol(str("build/voxel.base_size"), &at) != KILN_OK || !copy_at(at, &base) || !(base > 0 && base < 1024))
        return *why = "symbol build/voxel.base_size is not usable on this game build", false;
    g_game.cell = static_cast<double>(base) / static_cast<double>(1u << g_game.level);
    if (!(g_game.cell > 0.01 && g_game.cell < 64)) return *why = "the size of a cell looks wrong on this game build", false;
    return true;
}

bool coordinate(double v) { return std::isfinite(v) && std::fabs(v) < kMaxCoordinate; }
bool coordinates(const KilnVec3& v) { return coordinate(v.x) && coordinate(v.y) && coordinate(v.z); }

#define KQC_STR(s) KilnStr{s, sizeof(s) - 1}

template <typename Result>
KilnResult refuse(Result* out, KilnStr reason) {
    out->ok = 0;
    out->reason = reason;
    return KILN_OK;
}

// The result zeroed but for the caller's size. False: no result, or a short one.
template <typename Result>
bool start(Result* out) {
    if (!out || out->size < sizeof(Result)) return false;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof(Result));
    out->size = size;
    out->reason = KilnStr{"", 0};
    return true;
}

int64_t steady_ns() {
    return std::chrono::duration_cast<std::chrono::nanoseconds>(std::chrono::steady_clock::now().time_since_epoch()).count();
}

// Whether this thread may ask about `world`; *reason: why not, for the result (as kiln.queries' other calls).
KilnResult admit(uint32_t world, const char** reason) {
    *reason = nullptr;
    if (!g_on.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;
    if (world != KILN_WORLD_SERVER) return KILN_OK;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (in_program()) {
        *reason = kInsideProgram;
        return KILN_ERR_WRONG_THREAD;
    }
    bind(g_server, KILN_WORLD_SERVER);
    return KILN_OK;
}

// Latches both calls off after the game's reader faulted. Not under a world's lock: who listens to the row's state is
// called from in here, and may ask a question of its own. (A question that got in meanwhile faults into the same latch.)
void fault(Bound& b) {
    if (!g_on.exchange(false)) return;
    {
        std::lock_guard lock(b.mutex);
        unbind_locked(b);
    }
    say(KILN_LOG_ERROR, "queries: the game's voxel reader faulted: queries.cells is off for this process");
    report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "the game's voxel reader faulted");
}

const KilnQueriesCellsApi kCellsTable = {{sizeof(KilnQueriesCellsApi), KILN_QUERIES_CELLS_VERSION}, &t_cells_ground, &t_cells_cast};

}  // namespace

static_assert(sizeof(KilnQueryGroundRequest) == 40 && sizeof(KilnQueryGroundResult) == 48 && sizeof(KilnQueryCastRequest) == 96 &&
                  sizeof(KilnQueryCastResult) == 72 && sizeof(KilnQueriesCellsApi) == 24,
              "kiln.queries.cells v1");
static_assert(KILN_QUERY_CAST_MAX_LENGTH == kc::kMaxCast && KILN_QUERY_CAST_MAX_HALF == kc::kMaxHalf && KILN_QUERY_RAY_MAX_LENGTH == kc::kMaxDown,
              "the header's limits are the core's");

KilnResult KILN_CALL t_cells_ground(KilnOwner, const KilnQueryGroundRequest* req, KilnQueryGroundResult* out) {
    if (!start(out)) return KILN_ERR_INVALID_ARGUMENT;
    if (!req || req->size < sizeof(KilnQueryGroundRequest) || (req->world != KILN_WORLD_SERVER && req->world != KILN_WORLD_CLIENT) ||
        !coordinates(req->from) || !(req->max_down > 0 && req->max_down <= kc::kMaxDown))
        return KILN_ERR_INVALID_ARGUMENT;
    const char* why = nullptr;
    if (const KilnResult r = admit(req->world, &why); r != KILN_OK) {
        if (why) out->reason = KilnStr{why, std::strlen(why)};
        return r;
    }
    Bound& b = req->world == KILN_WORLD_SERVER ? g_server : g_client;
    kc::Ground g;
    {
        std::lock_guard lock(b.mutex);
        if (!b.now.wrapper) return refuse(out, KQC_STR("WorldNotReady"));
        GameCells source(b.now);
        g = kc::ground_below(b.now.grid, b.cache, source, steady_ns(), req->from.x, req->from.y, req->from.z, req->max_down);
    }
    if (g.answer == kc::Answer::ReadFailed) fault(b);
    switch (g.answer) {
        case kc::Answer::ReadFailed: return KILN_ERR_UNAVAILABLE;
        case kc::Answer::NotLoaded: return refuse(out, KQC_STR("NotLoaded"));
        case kc::Answer::OutOfGrid: return refuse(out, KQC_STR("OutOfGrid"));
        default: break;
    }
    out->ok = 1;
    if (g.answer == kc::Answer::None) return KILN_OK;
    out->found = 1;
    out->inside = g.answer == kc::Answer::Inside ? 1u : 0u;
    out->y = g.y;
    out->voxel = g.voxel;
    return KILN_OK;
}

KilnResult KILN_CALL t_cells_cast(KilnOwner, const KilnQueryCastRequest* req, KilnQueryCastResult* out) {
    if (!start(out)) return KILN_ERR_INVALID_ARGUMENT;
    if (!req || req->size < sizeof(KilnQueryCastRequest) || req->reserved != 0 ||
        (req->world != KILN_WORLD_SERVER && req->world != KILN_WORLD_CLIENT) || !coordinates(req->from) || !coordinates(req->to) ||
        (req->shape != KILN_QUERY_SHAPE_BALL && req->shape != KILN_QUERY_SHAPE_BOX))
        return KILN_ERR_INVALID_ARGUMENT;
    const bool ball = req->shape == KILN_QUERY_SHAPE_BALL;
    for (const double h : {req->half.x, req->half.y, req->half.z})
        if (!(h >= 0 && h <= kc::kMaxHalf)) return KILN_ERR_INVALID_ARGUMENT;
    if (!coordinate(req->yaw_degrees) || (ball && (req->half.y != 0 || req->half.z != 0 || req->yaw_degrees != 0)))
        return KILN_ERR_INVALID_ARGUMENT;
    const double from[3] = {req->from.x, req->from.y, req->from.z}, to[3] = {req->to.x, req->to.y, req->to.z};
    const double length = std::sqrt((to[0] - from[0]) * (to[0] - from[0]) + (to[1] - from[1]) * (to[1] - from[1]) + (to[2] - from[2]) * (to[2] - from[2]));
    if (!(length <= kc::kMaxCast)) return KILN_ERR_INVALID_ARGUMENT;
    const char* why = nullptr;
    if (const KilnResult r = admit(req->world, &why); r != KILN_OK) {
        if (why) out->reason = KilnStr{why, std::strlen(why)};
        return r;
    }
    const kc::Shape shape{ball, {req->half.x, req->half.y, req->half.z}, std::fmod(req->yaw_degrees, 360.0) * kDegrees};
    Bound& b = req->world == KILN_WORLD_SERVER ? g_server : g_client;
    kc::Cast c;
    {
        std::lock_guard lock(b.mutex);
        if (!b.now.wrapper) return refuse(out, KQC_STR("WorldNotReady"));
        GameCells source(b.now);
        c = kc::cast(b.now.grid, b.cache, source, steady_ns(), shape, from, to);
    }
    if (c.answer == kc::Answer::ReadFailed) fault(b);
    out->length = length;
    out->distance = c.distance;
    const double along = length > 0 ? c.distance / length : 0;
    out->stop = KilnVec3{from[0] + (to[0] - from[0]) * along, from[1] + (to[1] - from[1]) * along, from[2] + (to[2] - from[2]) * along};
    switch (c.answer) {
        case kc::Answer::ReadFailed: return KILN_ERR_UNAVAILABLE;
        case kc::Answer::NotLoaded: return refuse(out, KQC_STR("NotLoaded"));
        case kc::Answer::OutOfGrid: return refuse(out, KQC_STR("OutOfGrid"));
        default: break;
    }
    out->ok = 1;
    out->inside = c.answer == kc::Answer::Inside ? 1u : 0u;
    out->hit = c.answer == kc::Answer::Clear ? 0u : 1u;
    return KILN_OK;
}

void cells_start() {
    g_on.store(false, std::memory_order_release);
    for (Bound* b : {&g_server, &g_client}) {
        std::lock_guard lock(b->mutex);
        unbind_locked(*b);
    }
    g_why.clear();
    if (!setup(&g_why)) {
        say(KILN_LOG_WARN, "queries: " + g_why + ": ground height and shape casts are unavailable");
        return;
    }
    KilnHandle h = 0;
    if (g_api->side() == KILN_SIDE_CLIENT &&
        g_api->subscribe_world_tick(g_owner, KILN_WORLD_CLIENT, KILN_TICK_PRE, &on_client_pre, nullptr, &h) != KILN_OK) {
        g_why = "the client world's steps cannot be watched";
        return;
    }
    g_on.store(true, std::memory_order_release);
    if (g_api->register_service(g_owner, KilnStr{KILN_QUERIES_CELLS_SERVICE, sizeof(KILN_QUERIES_CELLS_SERVICE) - 1}, &kCellsTable) != KILN_OK) {
        g_on.store(false, std::memory_order_release);
        g_why = "the table was not registered";
    }
}

void cells_ready() {
    if (g_on.load(std::memory_order_acquire))
        report(KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
    else
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING, g_why.c_str());
}

void cells_world_closed(uint32_t kind) {
    if (kind != KILN_WORLD_SERVER && kind != KILN_WORLD_CLIENT) return;
    Bound& b = kind == KILN_WORLD_SERVER ? g_server : g_client;
    std::lock_guard lock(b.mutex);  // waits for a question that is reading
    unbind_locked(b);
}

}  // namespace kq

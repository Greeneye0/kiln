// SPDX-License-Identifier: MIT
// kiln.queries.cells on the host: the production cells.cpp over fake game leaves (the engine's voxel read and ready, a
// server and a client world's ecs::VoxelGrid) and a fake core API. No game.
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <memory>
#include <string>
#include <string_view>
#include <thread>

static int g_checks = 0;
#define CHECK(x)                                                              \
    do {                                                                      \
        ++g_checks;                                                           \
        if (!(x)) {                                                           \
            std::fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #x); \
            std::exit(1);                                                     \
        }                                                                     \
    } while (0)

#include "../cells.cpp"
#include "services/game_functions_core.h"

namespace kq {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 7;
const KilnWorldApi* g_world = nullptr;
const KilnCapsApi* g_caps = nullptr;
bool seh_copy(uintptr_t a, void* out, size_t n) {
    if (a < 0x10000) return false;
    std::memcpy(out, reinterpret_cast<const void*>(a), n);
    return true;
}
}  // namespace kq

// ---- two fake worlds: a ground whose top is at 8 m; the client's also has a wall at x 11 .. 11.5 m -------------------------
namespace {
struct FakeWorld {
    alignas(16) unsigned char grid[128] = {}, wrapper[64] = {}, voxels[256] = {}, store[32] = {};
    bool wall = false;
    int reads = 0;
} server_world, client_world;
float base_size = 0.5f;
bool far_side_unloaded = false, reader_broken = false;
int heard_faults = 0;

bool fake_read(const kq::ReadRequest* r, void* wrapper) {
    FakeWorld& w = wrapper == server_world.wrapper ? server_world : client_world;
    CHECK(wrapper == w.wrapper && r->level == 0 && r->count == 512 && r->dims[0] == 8 && r->dims[1] == 8 && r->dims[2] == 8);
    ++w.reads;
    if (reader_broken) throw 1;  // the host's fault
    for (int z = 0; z < 8; ++z)
        for (int y = 0; y < 8; ++y)
            for (int x = 0; x < 8; ++x) {
                const int cx = r->origin[0] + x, cy = r->origin[1] + y;
                r->data[(z * 8 + y) * 8 + x] = w.wall && cx == 22 && cy < 40 ? 0xFFC8 : cy < 16 ? 0xFF01 : 0;
            }
    return true;
}
bool fake_ready(void*, const float* point) { return !(far_side_unloaded && point[0] >= 32.0f); }

void build(FakeWorld& w) {
    const auto put = [](unsigned char* at, const auto& v) { std::memcpy(at, &v, sizeof v); };
    const uint64_t face[4] = {reinterpret_cast<uintptr_t>(w.wrapper), reinterpret_cast<uintptr_t>(&fake_read), 0, reinterpret_cast<uintptr_t>(&fake_ready)};
    put(w.grid + 40, face);
    put(w.wrapper + 8, reinterpret_cast<uintptr_t>(w.voxels));
    put(w.voxels + 20, uint32_t{1});
    put(w.voxels + 32, reinterpret_cast<uintptr_t>(w.store));
    const float origin[3] = {0, 0, 0};
    put(w.voxels + 48, origin);
    const uint32_t level[4] = {64, 64, 4, 4};  // 4x4 tiles of 64 cells: 128 m each way
    put(w.voxels + 64, level);
}

// ---- the fake API -------------------------------------------------------------------------------------------------------
KilnApi api{};
KilnCapsApi caps{};
KilnWorldApi world_api{};
std::unique_ptr<kiln::gate::GameFunctionsCore> gf_core;
uint32_t side = KILN_SIDE_CLIENT;
bool on_tick = true, in_a_program = false, have_server = true, have_client = true, have_symbols = true;
uint32_t server_session = 1, client_session = 1;
KilnTickFn client_pre = nullptr;
const KilnQueriesCellsApi* table = nullptr;
std::map<std::string, std::pair<uint32_t, uint32_t>> rows;  // capability -> state, reason

bool resolve(void*, std::string_view name, uintptr_t* out) {
    if (!have_symbols) return false;
    if (name == "build/VoxelGridRead") *out = reinterpret_cast<uintptr_t>(&fake_read);
    else if (name == "build/VoxelGridReady") *out = reinterpret_cast<uintptr_t>(&fake_ready);
    else return false;
    return true;
}

void start_service() {
    namespace gates = kiln::gate::functions;
    gates::bind(nullptr);
    gf_core.reset();
    kiln::gate::GameFunctionsEnv env{};
    env.side = side;
    env.resolve_symbol = &resolve;
    env.feature_on = [](void*, std::string_view) -> bool { return true; };
    gf_core = std::make_unique<kiln::gate::GameFunctionsCore>(env);
    gates::bind(gf_core->table());

    api.size = sizeof api;
    api.log = [](KilnOwner, int32_t, KilnStr) {};
    api.feature = [](KilnStr) { return true; };
    api.symbol = [](KilnStr n, uintptr_t* out) -> KilnResult {
        if (std::string_view(n.ptr, n.len) != "build/voxel.base_size") return KILN_ERR_NOT_FOUND;
        *out = reinterpret_cast<uintptr_t>(&base_size);
        return KILN_OK;
    };
    api.constant = [](KilnStr n, int64_t* out) -> KilnResult {
        static const std::map<std::string, int64_t> c = {{"build/grid.interface", 40},  {"build/wrapper.world", 8},     {"build/voxel.level", 0},
                                                         {"build/world.initialized", 20}, {"build/world.store", 32},    {"build/store.unavailable", 4},
                                                         {"build/world.origin", 48},    {"build/world.levels", 64},     {"build/level.stride", 40}};
        const auto it = c.find(std::string(n.ptr, n.len));
        if (it == c.end()) return KILN_ERR_NOT_FOUND;
        *out = it->second;
        return KILN_OK;
    };
    api.side = [] { return side; };
    api.on_tick_thread = [] { return on_tick; };
    api.session = [](KilnSessionInfo* out) -> KilnResult {
        out->sessions[KILN_WORLD_SERVER] = server_session;
        out->sessions[KILN_WORLD_CLIENT] = client_session;
        return KILN_OK;
    };
    api.world = [](uint32_t kind) -> uintptr_t {
        if (kind == KILN_WORLD_SERVER) return have_server ? 0x700000 : 0;
        return kind == KILN_WORLD_CLIENT && have_client ? 0x800000 : 0;
    };
    api.singleton = [](uintptr_t world, KilnStr n) -> uintptr_t {
        CHECK(std::string_view(n.ptr, n.len) == "ecs::VoxelGrid");
        return reinterpret_cast<uintptr_t>(world == 0x700000 ? server_world.grid : client_world.grid);
    };
    api.subscribe_world_tick = [](KilnOwner, uint32_t kind, int32_t phase, KilnTickFn fn, void*, KilnHandle* out) -> KilnResult {
        CHECK(kind == KILN_WORLD_CLIENT && phase == KILN_TICK_PRE);
        client_pre = fn;
        *out = 1;
        return KILN_OK;
    };
    api.register_service = [](KilnOwner, KilnStr name, const void* t) -> KilnResult {
        CHECK(std::string_view(name.ptr, name.len) == KILN_QUERIES_CELLS_SERVICE);
        table = static_cast<const KilnQueriesCellsApi*>(t);
        return KILN_OK;
    };
    caps.header = {sizeof caps, KILN_CAPS_VERSION};
    caps.report = [](KilnOwner, KilnStr name, uint32_t state, uint32_t reason, KilnStr) -> KilnResult {
        rows[std::string(name.ptr, name.len)] = {state, reason};
        if (reason == KILN_CAP_REASON_FAULTED) {
            ++heard_faults;
            // who listens may ask about either world: no world's lock is held (asked from another thread, as a held lock answers it)
            bool free = true;
            std::thread([&] {
                for (kq::Bound* b : {&kq::g_server, &kq::g_client}) {
                    if (b->mutex.try_lock()) b->mutex.unlock();
                    else free = false;
                }
            }).join();
            CHECK(free);
        }
        return KILN_OK;
    };
    world_api.header = {sizeof world_api, KILN_WORLD_VERSION};
    world_api.in_program = [] { return in_a_program ? 1u : 0u; };
    kq::g_api = &api;
    kq::g_caps = &caps;
    kq::g_world = &world_api;
    table = nullptr;
    client_pre = nullptr;
    rows.clear();
    kq::cells_start();
    kq::cells_ready();
}

void client_step() {
    KilnTickInfo t{};
    client_pre(&t, nullptr);
}

std::string text(KilnStr s) { return std::string(s.ptr ? s.ptr : "", s.len); }

KilnQueryGroundRequest ground_request(uint32_t world, double x, double y, double z) {
    KilnQueryGroundRequest r{};
    r.size = sizeof r;
    r.world = world;
    r.from = KilnVec3{x, y, z};
    r.max_down = 4;
    return r;
}
KilnQueryGroundResult ground(const KilnQueryGroundRequest& r, KilnResult want = KILN_OK) {
    KilnQueryGroundResult out{};
    out.size = sizeof out;
    CHECK(table->ground(3, &r, &out) == want);
    return out;
}
KilnQueryCastRequest ball_request(uint32_t world, double radius, KilnVec3 from, KilnVec3 to) {
    KilnQueryCastRequest r{};
    r.size = sizeof r;
    r.world = world;
    r.from = from;
    r.to = to;
    r.shape = KILN_QUERY_SHAPE_BALL;
    r.half = KilnVec3{radius, 0, 0};
    return r;
}
KilnQueryCastResult cast(const KilnQueryCastRequest& r, KilnResult want = KILN_OK) {
    KilnQueryCastResult out{};
    out.size = sizeof out;
    CHECK(table->cast(3, &r, &out) == want);
    return out;
}
}  // namespace

int main() {
    build(server_world);
    build(client_world);
    client_world.wall = true;

    // a game client that hosts: both worlds
    start_service();
    CHECK(table && table->header.size == sizeof(KilnQueriesCellsApi) && table->header.version == 1 && client_pre);
    CHECK(rows.at("queries.cells").first == KILN_CAP_AVAILABLE);

    // the server world is looked up by the question itself
    auto g = ground(ground_request(KILN_WORLD_SERVER, 10, 9, 10));
    CHECK(g.ok == 1 && g.found == 1 && g.inside == 0 && std::fabs(g.y - 8.0) < 1e-6 && (g.voxel & 0xff) == 1);
    CHECK(g.size == sizeof g && g.reason.len == 0);
    // the client world has no cells bound before its first step
    g = ground(ground_request(KILN_WORLD_CLIENT, 10, 9, 10));
    CHECK(g.ok == 0 && text(g.reason) == "WorldNotReady");
    client_step();
    on_tick = false;  // the client world from any thread
    g = ground(ground_request(KILN_WORLD_CLIENT, 10, 9, 10));
    CHECK(g.ok == 1 && g.found == 1 && std::fabs(g.y - 8.0) < 1e-6);
    // the server world only on the tick thread, and not inside a program
    ground(ground_request(KILN_WORLD_SERVER, 10, 9, 10), KILN_ERR_WRONG_THREAD);
    on_tick = true;
    in_a_program = true;
    g = ground(ground_request(KILN_WORLD_SERVER, 10, 9, 10), KILN_ERR_WRONG_THREAD);
    CHECK(text(g.reason) == "InsideProgram");
    CHECK(ground(ground_request(KILN_WORLD_CLIENT, 10, 9, 10)).ok == 1);  // a wrap stage on a client program may ask
    in_a_program = false;

    // nothing within reach, inside, not loaded, out of the grid
    g = ground(ground_request(KILN_WORLD_CLIENT, 10, 20, 10));
    CHECK(g.ok == 1 && g.found == 0);
    g = ground(ground_request(KILN_WORLD_CLIENT, 10, 7, 10));
    CHECK(g.ok == 1 && g.found == 1 && g.inside == 1 && g.y == 7.0);
    far_side_unloaded = true;
    g = ground(ground_request(KILN_WORLD_CLIENT, 70, 9, 10));
    CHECK(g.ok == 0 && text(g.reason) == "NotLoaded");
    far_side_unloaded = false;
    g = ground(ground_request(KILN_WORLD_CLIENT, -5, 9, 10));
    CHECK(g.ok == 0 && text(g.reason) == "OutOfGrid");

    // casts: the client's wall, which the server's world does not have
    auto c = cast(ball_request(KILN_WORLD_CLIENT, 0.5, {8, 10, 10}, {14, 10, 10}));
    CHECK(c.ok == 1 && c.hit == 1 && c.inside == 0 && std::fabs(c.distance - 2.5) < 0.03 && c.length == 6.0);
    CHECK(std::fabs(c.stop.x - 10.5) < 0.03 && c.stop.y == 10 && c.stop.z == 10);
    c = cast(ball_request(KILN_WORLD_SERVER, 0.5, {8, 10, 10}, {14, 10, 10}));
    CHECK(c.ok == 1 && c.hit == 0 && c.distance == 6.0 && c.stop.x == 14);
    c = cast(ball_request(KILN_WORLD_CLIENT, 0.5, {5, 7, 10}, {5, 12, 10}));
    CHECK(c.ok == 1 && c.hit == 1 && c.inside == 1 && c.distance == 0 && c.stop.y == 7);
    auto box = ball_request(KILN_WORLD_CLIENT, 0.25, {8, 10, 10}, {14, 10, 10});
    box.shape = KILN_QUERY_SHAPE_BOX;
    box.half = KilnVec3{1.0, 0.25, 0.25};
    box.yaw_degrees = 90;  // its x side now points along z
    c = cast(box);
    CHECK(c.hit == 1 && std::fabs(c.distance - 2.75) < 0.03);
    box.yaw_degrees = 0;
    c = cast(box);
    CHECK(c.hit == 1 && std::fabs(c.distance - 2.0) < 0.03);

    // bad requests
    auto r = ground_request(KILN_WORLD_CLIENT, 10, 9, 10);
    r.world = KILN_WORLD_PREDICTION;
    ground(r, KILN_ERR_INVALID_ARGUMENT);
    r = ground_request(KILN_WORLD_CLIENT, 10, std::nan(""), 10);
    ground(r, KILN_ERR_INVALID_ARGUMENT);
    r = ground_request(KILN_WORLD_CLIENT, 10, 9, 10);
    r.max_down = 0;
    ground(r, KILN_ERR_INVALID_ARGUMENT);
    r.max_down = 257;
    ground(r, KILN_ERR_INVALID_ARGUMENT);
    r.max_down = 4, r.size = 16;
    ground(r, KILN_ERR_INVALID_ARGUMENT);
    KilnQueryGroundResult small{};
    small.size = 8;
    const auto fine = ground_request(KILN_WORLD_CLIENT, 10, 9, 10);
    CHECK(table->ground(3, &fine, &small) == KILN_ERR_INVALID_ARGUMENT && table->ground(3, &fine, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    cast(ball_request(KILN_WORLD_CLIENT, 4.5, {8, 10, 10}, {14, 10, 10}), KILN_ERR_INVALID_ARGUMENT);
    cast(ball_request(KILN_WORLD_CLIENT, -1, {8, 10, 10}, {14, 10, 10}), KILN_ERR_INVALID_ARGUMENT);
    cast(ball_request(KILN_WORLD_CLIENT, 0.5, {8, 10, 10}, {80, 10, 10}), KILN_ERR_INVALID_ARGUMENT);
    auto yawed = ball_request(KILN_WORLD_CLIENT, 0.5, {8, 10, 10}, {14, 10, 10});
    yawed.yaw_degrees = 10;
    cast(yawed, KILN_ERR_INVALID_ARGUMENT);
    yawed.yaw_degrees = 0, yawed.shape = 2;
    cast(yawed, KILN_ERR_INVALID_ARGUMENT);

    // a new client world is bound at its first step; a closed one answers nothing
    kq::cells_world_closed(KILN_WORLD_CLIENT);
    CHECK(text(ground(ground_request(KILN_WORLD_CLIENT, 10, 9, 10)).reason) == "WorldNotReady");
    CHECK(ground(ground_request(KILN_WORLD_SERVER, 10, 9, 10)).ok == 1);
    client_session = 2;
    client_step();
    CHECK(ground(ground_request(KILN_WORLD_CLIENT, 10, 9, 10)).ok == 1);
    kq::cells_world_closed(KILN_WORLD_SERVER);
    have_server = false;
    CHECK(text(ground(ground_request(KILN_WORLD_SERVER, 10, 9, 10)).reason) == "WorldNotReady");
    have_server = true;

    // a dedicated server: no client steps to watch
    side = KILN_SIDE_SERVER;
    start_service();
    CHECK(table && !client_pre && rows.at("queries.cells").first == KILN_CAP_AVAILABLE);
    CHECK(ground(ground_request(KILN_WORLD_SERVER, 10, 9, 10)).ok == 1);

    // the game's reader faults: both calls are off for good, it is said once, and the reader is not asked again
    reader_broken = true;
    kq::cells_world_closed(KILN_WORLD_SERVER);  // what was read is forgotten
    ground(ground_request(KILN_WORLD_SERVER, 10, 9, 10), KILN_ERR_UNAVAILABLE);
    CHECK(heard_faults == 1 && rows.at("queries.cells").first == KILN_CAP_UNAVAILABLE && rows.at("queries.cells").second == KILN_CAP_REASON_FAULTED);
    reader_broken = false;
    const int asked = server_world.reads;
    ground(ground_request(KILN_WORLD_SERVER, 10, 9, 10), KILN_ERR_UNAVAILABLE);
    cast(ball_request(KILN_WORLD_SERVER, 0.5, {8, 10, 10}, {14, 10, 10}), KILN_ERR_UNAVAILABLE);
    CHECK(heard_faults == 1 && server_world.reads == asked);

    // a build without the voxel reader: no table, the row says why
    have_symbols = false;
    start_service();
    CHECK(!table && rows.at("queries.cells").first == KILN_CAP_UNAVAILABLE && rows.at("queries.cells").second == KILN_CAP_REASON_SYMBOL_MISSING);
    KilnQueryGroundResult out{};
    out.size = sizeof out;
    const auto any = ground_request(KILN_WORLD_SERVER, 10, 9, 10);
    CHECK(kq::t_cells_ground(3, &any, &out) == KILN_ERR_UNAVAILABLE);

    std::printf("cells_service_test: ok (%d checks)\n", g_checks);
    return 0;
}

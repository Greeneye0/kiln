// SPDX-License-Identifier: MIT
// gate: binder localPlayer (reads the client world's ecs::VoxelGrid interface for kiln.client.build_cursor's hovered terrain material)
// Client-world voxel grid reader for kiln.client.build_cursor (sigdb feature build.read, docs/re/build.md).
// Both GameServer and GameClient register ecs::VoxelGrid and populate ecs::VoxelGrid + build/grid.interface via
// build/SetVoxelInterface with {wrapper, build/VoxelGridRead, build/VoxelGridOrigin, build/VoxelGridReady, ...}.
// Both build/VoxelGridReady and build/VoxelGridRead acquire the engine's own reader locks on VoxelWorld and its store
// and allocate nothing on the heap, so apply() can safely read a tiny box at the target without mutating the voxel ray
// cache or triggering streaming on unloaded tiles (VoxelGridReady is always checked first).
#include "client_build_cursor_voxel.h"

#include <windows.h>

#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <type_traits>

#include "../crash.h"
#include "../gates.h"
#include "../guard.h"
#include "../log.h"
#include "../sigdb.h"
#include "../worldinfo.h"

namespace kiln::build_cursor_voxel {
namespace {

constexpr const char* kReadFeature = "build.read";
constexpr int32_t kMaxVerticalCells = 8192;  // matches kiln.build's vertical range (4096 m at 0.5 m/cell)
constexpr int32_t kMaxGridCells = 1 << 24;
constexpr size_t kMaxReadCells = 64;
constexpr uint32_t kMinTileCells = 8;
constexpr uint32_t kMaxTilesPerAxis = 65536;
constexpr int64_t kMaxGridIface = 0x1000;
constexpr int64_t kMaxWorldField = 0x10000;

struct Meta {
    bool ok = false;
    uintptr_t grid_read = 0;
    uintptr_t grid_ready = 0;
    int64_t grid_iface = -1;
    int64_t wrapper_world = -1;
    int64_t level = -1;
    int64_t world_init = -1;
    int64_t world_store = -1;
    int64_t store_unavailable = -1;
    int64_t world_origin = -1;
    int64_t world_levels = -1;
    int64_t level_stride = -1;
    float base_size = 0;
};

Meta g_meta{};

// Per-client-world voxel binding, published lock-free through a word-wise seqlock (writers serialized under g_mu).
struct WorldBinding {
    uint32_t session = 0;
    uint32_t level = 0;
    uintptr_t world = 0;
    uintptr_t wrapper = 0;
    double origin[3]{};
    double cell_size = 0;
    int32_t cells_max[3]{};
    uint32_t tile_cells[2]{};
    uint32_t tiles[2]{};
    uint32_t pad = 0;
};
static_assert(sizeof(WorldBinding) % 8 == 0 && std::is_trivially_copyable_v<WorldBinding>,
              "WorldBinding copied as whole words");
constexpr size_t kBindingWords = sizeof(WorldBinding) / 8;

std::mutex g_mu;
WorldBinding g_cur{};
uint32_t g_failed_session = 0;
uintptr_t g_failed_world = 0;

std::atomic<uint64_t> g_bseq{0};
std::atomic<uint64_t> g_bwords[kBindingWords]{};
std::atomic<uint32_t> g_bound_session{0};
std::atomic<uintptr_t> g_bound_world{0};

std::atomic<bool> g_faulted{false};
std::atomic<bool> g_fault_log_pending{false};
std::atomic<uint32_t> g_fault_code{0};
std::atomic<uint32_t> g_fault_stage{0};  // 1 = VoxelGridReady, 2 = VoxelGridRead

void store_binding_locked(const WorldBinding& b) {
    uint64_t w[kBindingWords];
    std::memcpy(w, &b, sizeof w);
    g_bseq.fetch_add(1, std::memory_order_acq_rel);
    for (size_t i = 0; i < kBindingWords; ++i) g_bwords[i].store(w[i], std::memory_order_release);  // reader fence
    g_bseq.fetch_add(1, std::memory_order_release);
    g_cur = b;
    g_bound_session.store(b.session, std::memory_order_release);
    g_bound_world.store(b.world, std::memory_order_release);
}

bool load_binding(WorldBinding* out) {
    for (int attempt = 0; attempt < 3; ++attempt) {
        const uint64_t before = g_bseq.load(std::memory_order_acquire);
        if (before & 1) continue;
        uint64_t w[kBindingWords];
        for (size_t i = 0; i < kBindingWords; ++i) w[i] = g_bwords[i].load(std::memory_order_relaxed);
        std::atomic_thread_fence(std::memory_order_acquire);
        if (g_bseq.load(std::memory_order_relaxed) != before) continue;
        std::memcpy(out, w, sizeof w);
        return true;
    }
    return false;
}

template <typename T>
bool read_mem(uintptr_t at, T* out) {
    return at > 0x10000 && guard::copy(out, at, sizeof(T));
}

struct ReadRequest {
    uint16_t* data;
    uint64_t count;
    uint32_t dims[3];
    uint32_t level;
    int32_t origin[3];
    uint32_t pad;
};
// kiln-game-value: sigdb build/VoxelGridRead (48-byte ReadRequest passed to VoxelGridRead, shared with kiln.build)
static_assert(sizeof(ReadRequest) == 48, "engine voxel read request");

using GridReadyFn = bool (*)(void* wrapper, const float* point4);
using GridReadFn = bool (*)(const ReadRequest* req, void* wrapper);

// SEH frames: no C++ objects with destructors (as __try requires).
bool seh_grid_ready(uintptr_t fn_addr, uintptr_t wrapper, const float* point4, bool* out_ready,
                    unsigned long* out_code) {
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        const auto fn = reinterpret_cast<GridReadyFn>(fn_addr);
        *out_ready = fn(reinterpret_cast<void*>(wrapper), point4);
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::stack_back(code);
        if (out_code) *out_code = code;
        return false;
    }
}

bool seh_grid_read(uintptr_t fn_addr, const ReadRequest* req, uintptr_t wrapper, bool* out_ok,
                   unsigned long* out_code) {
    crash::Capture cap{};
    unsigned long code = 0;
    __try {
        const auto fn = reinterpret_cast<GridReadFn>(fn_addr);
        *out_ok = fn(req, reinterpret_cast<void*>(wrapper));
        return true;
    } __except (crash::filter(GetExceptionInformation(), &cap, &code)) {
        crash::stack_back(code);
        if (out_code) *out_code = code;
        return false;
    }
}

void note_fault(uint32_t stage, unsigned long code) {
    if (!g_faulted.exchange(true, std::memory_order_acq_rel)) {
        g_fault_stage.store(stage, std::memory_order_relaxed);
        g_fault_code.store(static_cast<uint32_t>(code), std::memory_order_relaxed);
        g_fault_log_pending.store(true, std::memory_order_release);
    }
}

void drain_fault_log() {
    if (!g_fault_log_pending.exchange(false, std::memory_order_acq_rel)) return;
    const uint32_t stage = g_fault_stage.load(std::memory_order_relaxed);
    const uint32_t code = g_fault_code.load(std::memory_order_relaxed);
    KLOG_E("client.build_cursor: client voxel %s faulted (0x%08x); terrain material sampling is off for this process "
           "(SetTarget falls back to 0; SetTargetWithMaterial keeps working)",
           stage == 1 ? "ready check" : "read", code);
}

bool resolve_world(uint32_t session, uintptr_t client_world, WorldBinding* out, const char** why) {
    *out = WorldBinding{};
    *why = nullptr;
    const uintptr_t grid = worldinfo::singleton(client_world, "ecs::VoxelGrid");
    if (!grid) {
        *why = "no ecs::VoxelGrid singleton in the client world";
        return false;
    }
    uint64_t iface[7]{};
    if (!guard::copy(iface, grid + static_cast<uintptr_t>(g_meta.grid_iface), sizeof iface)) {
        *why = "client ecs::VoxelGrid interface unreadable";
        return false;
    }
    const uintptr_t wrapper = static_cast<uintptr_t>(iface[0]);
    if (!wrapper || static_cast<uintptr_t>(iface[1]) != g_meta.grid_read ||
        static_cast<uintptr_t>(iface[3]) != g_meta.grid_ready) {
        *why = "client ecs::VoxelGrid interface does not match sigdb build.read";
        return false;
    }
    uintptr_t voxels = 0;
    if (!read_mem(wrapper + static_cast<uintptr_t>(g_meta.wrapper_world), &voxels) || !voxels) {
        *why = "client VoxelWorld pointer unreadable";
        return false;
    }
    uint32_t initialized = 0;
    uintptr_t store = 0;
    float origin[3]{};
    uint32_t lvl[4]{};
    if (!read_mem(voxels + static_cast<uintptr_t>(g_meta.world_init), &initialized) || !initialized) {
        *why = "client VoxelWorld not initialized yet";
        return false;
    }
    if (!read_mem(voxels + static_cast<uintptr_t>(g_meta.world_store), &store) || !store) {
        *why = "client VoxelWorld store unreadable";
        return false;
    }
    uint8_t unavailable = 1;
    if (!read_mem(store + static_cast<uintptr_t>(g_meta.store_unavailable), &unavailable) || unavailable != 0) {
        *why = "client VoxelWorld store unavailable";
        return false;
    }
    const uintptr_t level_at =
        voxels + static_cast<uintptr_t>(g_meta.world_levels + g_meta.level * g_meta.level_stride);
    if (!guard::copy(origin, voxels + static_cast<uintptr_t>(g_meta.world_origin), sizeof origin) ||
        !guard::copy(lvl, level_at, sizeof lvl)) {
        *why = "client VoxelWorld geometry unreadable";
        return false;
    }
    if (!std::isfinite(origin[0]) || !std::isfinite(origin[1]) || !std::isfinite(origin[2]) ||
        lvl[0] < kMinTileCells || lvl[1] < kMinTileCells || (lvl[0] % kMinTileCells) != 0 ||
        (lvl[1] % kMinTileCells) != 0 || lvl[2] == 0 || lvl[3] == 0 || lvl[2] > kMaxTilesPerAxis ||
        lvl[3] > kMaxTilesPerAxis) {
        *why = "client VoxelWorld level geometry unexpected";
        return false;
    }
    const double cell = static_cast<double>(g_meta.base_size) / static_cast<double>(1u << g_meta.level);
    const uint64_t cx = static_cast<uint64_t>(lvl[0]) * lvl[2];
    const uint64_t cz = static_cast<uint64_t>(lvl[1]) * lvl[3];
    if (!std::isfinite(cell) || !(cell > 0.01 && cell < 64.0) || cx == 0 || cz == 0 ||
        cx > static_cast<uint64_t>(kMaxGridCells) || cz > static_cast<uint64_t>(kMaxGridCells)) {
        *why = "client VoxelWorld cell bounds unexpected";
        return false;
    }
    out->session = session;
    out->level = static_cast<uint32_t>(g_meta.level);
    out->world = client_world;
    out->wrapper = wrapper;
    out->origin[0] = origin[0];
    out->origin[1] = origin[1];
    out->origin[2] = origin[2];
    out->cell_size = cell;
    out->cells_max[0] = static_cast<int32_t>(cx);
    out->cells_max[1] = kMaxVerticalCells;
    out->cells_max[2] = static_cast<int32_t>(cz);
    out->tile_cells[0] = lvl[0];
    out->tile_cells[1] = lvl[1];
    out->tiles[0] = lvl[2];
    out->tiles[1] = lvl[3];
    return true;
}

bool cb_geometry(void*, uint32_t session, build_cursor::VoxelGridGeom* out) {
    if (!out || !session || !g_meta.ok || g_faulted.load(std::memory_order_acquire)) return false;
    WorldBinding b{};
    if (!load_binding(&b) || b.session != session || !b.wrapper) return false;
    out->origin[0] = b.origin[0];
    out->origin[1] = b.origin[1];
    out->origin[2] = b.origin[2];
    out->cell_size = b.cell_size;
    out->cells_max[0] = b.cells_max[0];
    out->cells_max[1] = b.cells_max[1];
    out->cells_max[2] = b.cells_max[2];
    return true;
}

bool cb_read_box(void*, uint32_t session, const int32_t origin[3], const uint32_t dims[3], uint16_t* out,
                 size_t count) {
    if (!session || !origin || !dims || !out || !g_meta.ok || g_faulted.load(std::memory_order_acquire)) return false;
    WorldBinding b{};
    if (!load_binding(&b) || b.session != session || !b.wrapper || !b.tile_cells[0] || !b.tile_cells[1]) return false;

    size_t n = 1;
    for (int a = 0; a < 3; ++a) {
        if (dims[a] == 0 || origin[a] < 0 || origin[a] >= b.cells_max[a]) return false;
        if (dims[a] > static_cast<uint32_t>(b.cells_max[a] - origin[a])) return false;
        if (dims[a] > kMaxReadCells || n > kMaxReadCells / dims[a]) return false;
        n *= dims[a];
    }
    if (n == 0 || n > count) return false;

    // Check every streaming tile touched by the box before reading so we never trigger tile streaming on unloaded
    // ground or read synthetic air from an unstreamed tile.
    const uint32_t tx0 = static_cast<uint32_t>(origin[0]) / b.tile_cells[0];
    const uint32_t tx1 = static_cast<uint32_t>(origin[0] + static_cast<int32_t>(dims[0]) - 1) / b.tile_cells[0];
    const uint32_t tz0 = static_cast<uint32_t>(origin[2]) / b.tile_cells[1];
    const uint32_t tz1 = static_cast<uint32_t>(origin[2] + static_cast<int32_t>(dims[2]) - 1) / b.tile_cells[1];
    if (tx1 >= b.tiles[0] || tz1 >= b.tiles[1]) return false;

    for (uint32_t tz = tz0; tz <= tz1; ++tz) {
        for (uint32_t tx = tx0; tx <= tx1; ++tx) {
            alignas(16) const float p[4] = {
                static_cast<float>(b.origin[0] +
                                   (static_cast<double>(tx) * b.tile_cells[0] + b.tile_cells[0] * 0.5) * b.cell_size),
                static_cast<float>(b.origin[1] + (origin[1] + 0.5) * b.cell_size),
                static_cast<float>(b.origin[2] +
                                   (static_cast<double>(tz) * b.tile_cells[1] + b.tile_cells[1] * 0.5) * b.cell_size),
                0.0f,
            };
            bool ready = false;
            unsigned long code = 0;
            if (!seh_grid_ready(g_meta.grid_ready, b.wrapper, p, &ready, &code)) {
                note_fault(1, code);
                return false;
            }
            if (!ready) return false;
        }
    }

    const ReadRequest req{out, n, {dims[0], dims[1], dims[2]}, b.level, {origin[0], origin[1], origin[2]}, 0};
    bool ok = false;
    unsigned long code = 0;
    if (!seh_grid_read(g_meta.grid_read, &req, b.wrapper, &ok, &code)) {
        note_fault(2, code);
        return false;
    }
    return ok;
}

const build_cursor::Voxels kSource{&cb_geometry, &cb_read_box, nullptr};

}  // namespace

void init() {
    Meta m{};
    uintptr_t base_size_at = 0;
    const bool have =
        sigdb::feature(kReadFeature) && !gates::is_held(kReadFeature) &&
        sigdb::symbol("build/VoxelGridRead", &m.grid_read) && m.grid_read != 0 &&
        sigdb::symbol("build/VoxelGridReady", &m.grid_ready) && m.grid_ready != 0 &&
        sigdb::symbol("build/voxel.base_size", &base_size_at) && base_size_at != 0 &&
        sigdb::constant("build/grid.interface", &m.grid_iface) &&
        sigdb::constant("build/wrapper.world", &m.wrapper_world) &&
        sigdb::constant("build/voxel.level", &m.level) &&
        sigdb::constant("build/world.initialized", &m.world_init) &&
        sigdb::constant("build/world.store", &m.world_store) &&
        sigdb::constant("build/store.unavailable", &m.store_unavailable) &&
        sigdb::constant("build/world.origin", &m.world_origin) &&
        sigdb::constant("build/world.levels", &m.world_levels) &&
        sigdb::constant("build/level.stride", &m.level_stride);
    if (!have) {
        KLOG_I("client.build_cursor: client terrain sampling off: sigdb %s is unavailable on this game build",
               kReadFeature);
        return;
    }
    float base_size = 0;
    if (!read_mem(base_size_at, &base_size) || !std::isfinite(base_size) || !(base_size > 0 && base_size < 1024) ||
        m.level < 0 || m.level >= 12 || m.grid_iface <= 0 || m.grid_iface >= kMaxGridIface ||
        m.wrapper_world < 0 || m.wrapper_world >= kMaxGridIface || m.world_init < 0 ||
        m.world_init >= kMaxWorldField || m.world_store < 0 || m.world_store >= kMaxWorldField ||
        m.store_unavailable < 0 || m.store_unavailable >= kMaxWorldField || m.world_origin < 0 ||
        m.world_origin >= kMaxWorldField || m.world_levels < 0 || m.world_levels >= kMaxWorldField ||
        m.level_stride < static_cast<int64_t>(4 * sizeof(uint32_t)) || m.level_stride >= kMaxGridIface) {
        KLOG_I("client.build_cursor: client terrain sampling off: sigdb %s layout checks failed", kReadFeature);
        return;
    }
    m.base_size = base_size;
    m.ok = true;
    g_meta = m;
}

void refresh(uint32_t session, uintptr_t client_world) {
    drain_fault_log();
    if (!g_meta.ok || g_faulted.load(std::memory_order_acquire)) return;
    if (!session || !client_world) {
        if (g_bound_session.load(std::memory_order_acquire) != 0) clear(0);
        return;
    }
    if (g_bound_session.load(std::memory_order_acquire) == session &&
        g_bound_world.load(std::memory_order_acquire) == client_world)
        return;
    std::lock_guard lock(g_mu);
    if (g_cur.session == session && g_cur.world == client_world && g_cur.wrapper != 0) return;
    if (g_cur.session != 0 && (g_cur.session != session || g_cur.world != client_world))
        store_binding_locked(WorldBinding{});
    WorldBinding b{};
    const char* why = nullptr;
    if (!resolve_world(session, client_world, &b, &why)) {
        if (g_failed_session != session || g_failed_world != client_world) {
            KLOG_D("client.build_cursor: client terrain sampling not ready yet (session %u): %s", session,
                   why ? why : "unavailable");
            g_failed_session = session;
            g_failed_world = client_world;
        }
        return;
    }
    store_binding_locked(b);
    g_failed_session = 0;
    g_failed_world = 0;
    KLOG_I("client.build_cursor: client terrain sampling bound (session %u, level %u cell %.3f m, %u x %u tiles)",
           session, b.level, b.cell_size, b.tiles[0], b.tiles[1]);
}

void clear(uint32_t session) {
    std::lock_guard lock(g_mu);
    if (session == 0 || g_cur.session <= session) {
        if (g_cur.session != 0 || g_cur.wrapper != 0) store_binding_locked(WorldBinding{});
        if (session == 0 || g_failed_session <= session) {
            g_failed_session = 0;
            g_failed_world = 0;
        }
    }
}

const build_cursor::Voxels* source() { return &kSource; }

}  // namespace kiln::build_cursor_voxel

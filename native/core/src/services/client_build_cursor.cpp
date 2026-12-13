// SPDX-License-Identifier: MIT
// gate: binder localPlayer (kiln.client.build_cursor reads and writes the verified query result in client_cursor's frame)
#include "client_build_cursor.h"

#include <atomic>
#include <chrono>
#include <cmath>
#include <cstring>
#include <mutex>

namespace kiln::build_cursor {
namespace {

constexpr size_t kPositionBytes = 3 * sizeof(int64_t);  // the result's position: three 32.32 fixed-point words
constexpr double kFixedOne = 4294967296.0;              // 2^32: one metre in the game's 32.32 fixed point
constexpr double kMaxMetres = 2147483648.0;             // 2^31: a position must be strictly inside +-this
constexpr double kNormalSlack = 1e-2;                   // a normal's length must be 1 within this
constexpr uint8_t kFirstBuildingMaterial = 128;         // level-6 voxel materials: 1..127 terrain, 128..255 building
constexpr uint8_t kMinTerrainFill = 9;                  // skip thin terrain slivers (fill <= 8), matching ground rays
constexpr uint8_t kFullFill = 255;
constexpr size_t kMaxSampleCells = 64;                  // probe spans <= 4 cells per axis (4 x 4 x 4)
constexpr int32_t kMaxGridCells = 1 << 24;              // sane upper bound on grid cell count per axis

int64_t steady_ns() {
    return std::chrono::duration_cast<std::chrono::nanoseconds>(std::chrono::steady_clock::now().time_since_epoch()).count();
}

const char* const kUnbound =
    "no verified building cursor query on this game build: sigdb has no client.build_cursor_query (client_cursor's call "
    "of the cursor query and its result layout) for it";
const char* const kInstallFailed = "hooking the building cursor's query failed (kiln.log says why)";
const char* const kInstallThrew = "hooking the building cursor's query failed at the first begin: it threw";
const char* const kBadLayout = "the installer gave a layout outside client_cursor's frame";

std::atomic<int64_t (*)()> g_clock{&steady_ns};

// The target the producer reads: a seqlock over whole words, one writer at a time (set/end under g_mu).
struct Target {
    uint64_t session;  // the session it belongs to (0: none)
    uint64_t flags;    // SET and optional MATERIAL
    int64_t fixed[3];  // the position, 32.32
    float normal[3];
    uint32_t material;  // carried with the position and normal in the same snapshot
};
static_assert(sizeof(Target) % 8 == 0, "copied as whole words");
constexpr size_t kWords = sizeof(Target) / 8;
std::atomic<uint64_t> g_tseq{0};  // odd while a write is in progress
std::atomic<uint64_t> g_twords[kWords]{};
std::atomic<bool> g_held_for_tests{false};

void store_target(const Target& t) {
    uint64_t w[kWords];
    std::memcpy(w, &t, sizeof w);
    g_tseq.fetch_add(1, std::memory_order_acq_rel);
    for (size_t i = 0; i < kWords; ++i) g_twords[i].store(w[i], std::memory_order_release);  // pairs with reader fence
    if (g_held_for_tests.load(std::memory_order_relaxed)) return;  // the write stays half-done
    g_tseq.fetch_add(1, std::memory_order_release);
}

bool load_target(Target* out) {
    const uint64_t before = g_tseq.load(std::memory_order_acquire);
    if (before & 1) return false;
    uint64_t w[kWords];
    for (size_t i = 0; i < kWords; ++i) w[i] = g_twords[i].load(std::memory_order_relaxed);
    std::atomic_thread_fence(std::memory_order_acquire);
    if (g_tseq.load(std::memory_order_relaxed) != before) return false;
    std::memcpy(out, w, sizeof w);
    return true;
}

// The session (under g_mu): the active one, else the newest that ended.
struct Session {
    uint64_t id = 0;
    KilnOwner owner = 0;
    uint32_t client_session = 0;
    uint32_t state = KILN_BUILD_CURSOR_STATE_UNKNOWN;
    uint32_t end_reason = KILN_BUILD_CURSOR_END_NONE;
    bool has_target = false;
};
std::mutex g_mu;
Session g_cur;
uint64_t g_next_id = 0;

// What the producer reads without the mutex.
std::atomic<uint64_t> g_active{0};        // the active session's id; 0: none
std::atomic<uint32_t> g_active_world{0};  // its client session
std::atomic<uint32_t> g_live{0};          // the live client session (client Pre); 0: none
std::atomic<uint64_t> g_faulted{0};       // a session whose write faulted (ended FAULT at the next locked call)
std::atomic<uint64_t> g_session_applied{0};

// The binding (the layout) and the lazy installer.
std::atomic<bool> g_bound{false};
std::atomic<uint32_t> g_result{0}, g_normal{0}, g_material{0}, g_valid{0};
std::atomic<uint64_t> g_applied{0}, g_skipped{0}, g_faults{0}, g_installs{0};
std::mutex g_install_mu;
std::atomic<Installer> g_installer{nullptr};
std::atomic<bool> g_install_failed{false};
int64_t g_last_attempt_ns = 0;  // under g_install_mu
std::atomic<const char*> g_why{kUnbound};
std::atomic<uint64_t> g_generation{1};

void changed() { g_generation.fetch_add(1, std::memory_order_acq_rel); }

// Ends the active session with `reason` (g_mu held).
void end_locked(uint32_t reason) {
    if (g_cur.state != KILN_BUILD_CURSOR_STATE_ACTIVE) return;
    g_active.store(0, std::memory_order_release);
    store_target(Target{});
    g_cur.state = KILN_BUILD_CURSOR_STATE_ENDED;
    g_cur.end_reason = reason;
    g_cur.has_target = false;
}

// A write that faulted ends its session here (g_mu held): the producer cannot take the mutex.
void settle_fault_locked() {
    const uint64_t f = g_faulted.load(std::memory_order_acquire);
    if (f && g_cur.state == KILN_BUILD_CURSOR_STATE_ACTIVE && g_cur.id == f) end_locked(KILN_BUILD_CURSOR_END_FAULT);
}

bool own_active_locked(KilnOwner owner, uint64_t session) {
    return g_cur.state == KILN_BUILD_CURSOR_STATE_ACTIVE && g_cur.id == session && g_cur.owner == owner;
}

enum class Ready { Bound, Pending, Off };
Ready install_once() {
    const uint64_t seen = g_installs.load(std::memory_order_acquire);
    std::lock_guard install(g_install_mu);
    if (g_bound.load(std::memory_order_acquire)) return Ready::Bound;
    const Installer fn = g_installer.load(std::memory_order_acquire);
    if (!fn) return Ready::Off;
    if (g_installs.load(std::memory_order_relaxed) != seen) return Ready::Pending;  // refused while this one waited
    const int64_t now = g_clock.load(std::memory_order_relaxed)();
    if (seen && now - g_last_attempt_ns < kInstallRetryNs) return Ready::Pending;
    const uint64_t attempt = seen + 1;
    Layout layout{};
    const char* why = nullptr;
    Install result = Install::Failed;
    try {  // a mod's thread: nothing the install throws leaves begin
        result = fn(&layout, &why);
    } catch (...) {
        why = kInstallThrew;
    }
    g_last_attempt_ns = g_clock.load(std::memory_order_relaxed)();
    g_installs.store(attempt, std::memory_order_release);
    if (result == Install::Bound && layout.result && layout.result < kMaxFrameOffset) {
        bind(layout);
        return Ready::Bound;
    }
    if (result == Install::Bound) why = kBadLayout;
    else if (result == Install::Again && attempt < kInstallAttempts) return Ready::Pending;
    g_install_failed.store(true, std::memory_order_release);
    g_why.store(why ? why : kInstallFailed, std::memory_order_release);
    g_installer.store(nullptr, std::memory_order_release);
    changed();
    return Ready::Off;
}

template <typename T> bool read(const Memory& m, uintptr_t at, T& value) {
    return m.copy && m.copy(m.ctx, reinterpret_cast<uintptr_t>(&value), reinterpret_cast<const void*>(at), sizeof value);
}

bool write(const Memory& m, uintptr_t at, const void* src, size_t n) { return m.copy && m.copy(m.ctx, at, src, n); }

bool valid_voxel_geom(const VoxelGridGeom& g) {
    if (!std::isfinite(g.cell_size) || !(g.cell_size > 0.01 && g.cell_size < 64.0)) return false;
    for (int a = 0; a < 3; ++a) {
        if (!std::isfinite(g.origin[a])) return false;
        if (g.cells_max[a] <= 0 || g.cells_max[a] > kMaxGridCells) return false;
    }
    return true;
}

bool world_to_cell(const double p[3], const VoxelGridGeom& g, int32_t out[3]) {
    for (int a = 0; a < 3; ++a) {
        const double f = std::floor((p[a] - g.origin[a]) / g.cell_size);
        if (!std::isfinite(f) || f < 0.0 || f >= static_cast<double>(g.cells_max[a])) return false;
        out[a] = static_cast<int32_t>(f);
    }
    return true;
}

// A segment shorter than one cell crosses at most one face per axis. Step simultaneous
// crossings together so merely touching an edge does not sample either adjacent column.
struct Probe {
    int32_t cells[4][3]{};
    int count = 0;
};

Probe trace_cells(const VoxelGridGeom& g, const double pos[3], const double n[3], double distance) {
    Probe probe;
    int32_t cell[3];
    double crossing[3];
    for (int a = 0; a < 3; ++a) {
        const double p = (pos[a] - g.origin[a]) / g.cell_size;
        if (!(p >= -1 && p < g.cells_max[a] + 1)) return {};
        cell[a] = static_cast<int32_t>(std::floor(p));
        const double step = n[a] * distance;
        crossing[a] = step == 0 ? 2 : (cell[a] + (step > 0 ? 1 : 0) - p) / step;
    }
    for (int i = 0; i < 4; ++i) {
        if (cell[0] >= 0 && cell[0] < g.cells_max[0] && cell[1] >= 0 && cell[1] < g.cells_max[1] &&
            cell[2] >= 0 && cell[2] < g.cells_max[2])
            std::memcpy(probe.cells[probe.count++], cell, sizeof cell);
        const double next = std::fmin(crossing[0], std::fmin(crossing[1], crossing[2]));
        if (next > 1) break;
        for (int a = 0; a < 3; ++a) {
            if (crossing[a] != next) continue;
            cell[a] += n[a] * distance > 0 ? 1 : -1;
            crossing[a] = 2;
        }
    }
    return probe;
}

bool is_building_cell(uint16_t v) {
    const uint8_t mat = static_cast<uint8_t>(v & 0xffu);
    const uint8_t fill = static_cast<uint8_t>(v >> 8);
    return mat >= kFirstBuildingMaterial && fill > 0;
}

bool is_terrain_cell(uint16_t v) {
    const uint8_t mat = static_cast<uint8_t>(v & 0xffu);
    const uint8_t fill = static_cast<uint8_t>(v >> 8);
    return mat >= 1 && mat < kFirstBuildingMaterial && fill >= kMinTerrainFill;
}

bool is_occupied_cell(uint16_t v) { return is_terrain_cell(v) || is_building_cell(v); }

}  // namespace

const char* make_layout(uint64_t result, uint64_t valid, uint64_t normal, uint64_t valid_at, uint64_t material_at,
                        Layout* out) {
    if (!out) return "no layout to fill";
    if (result == 0 || result >= kMaxFrameOffset) return "sigdb client/cursorq.result is outside client_cursor's frame";
    if (valid_at != result + valid)
        return "sigdb client/cursorq.valid_at is not client/cursorq.result + client/cursorq.valid: client_cursor and "
               "the transform builder do not read the same result";
    if (material_at <= result) return "sigdb client/cursorq.material_at is not inside the result";
    const uint64_t material = material_at - result;
    // the normal, the material and the set byte follow the 24-byte position in that order, without overlapping
    if (normal < kPositionBytes || material < normal + 3 * sizeof(float) || valid <= material ||
        valid >= kMaxResultBytes)
        return "sigdb's cursor query result fields overlap or lie outside the result";
    out->result = static_cast<uint32_t>(result);
    out->normal = static_cast<uint32_t>(normal);
    out->material = static_cast<uint32_t>(material);
    out->valid = static_cast<uint32_t>(valid);
    return nullptr;
}

bool target_ok(const KilnBuildCursorTarget& t, int64_t fixed[3], float normal[3]) {
    if (t.flags & ~uint32_t{KILN_BUILD_CURSOR_TARGET_SET | KILN_BUILD_CURSOR_TARGET_MATERIAL}) return false;
    if (!(t.flags & KILN_BUILD_CURSOR_TARGET_SET)) return t.flags == 0 && t.reserved == 0;
    if ((t.flags & KILN_BUILD_CURSOR_TARGET_MATERIAL) ? t.reserved > UINT8_MAX : t.reserved != 0) return false;
    for (int i = 0; i < 3; ++i) {
        const double p = t.position[i];
        if (!std::isfinite(p) || !(std::fabs(p) < kMaxMetres)) return false;
        // Scaling by 2^32 is exact. The nearest in-range double is still 1024 fixed units from either limit.
        fixed[i] = static_cast<int64_t>(std::llround(p * kFixedOne));
    }
    double len2 = 0;
    for (int i = 0; i < 3; ++i) {
        if (!std::isfinite(t.normal[i])) return false;
        len2 += double{t.normal[i]} * t.normal[i];
    }
    const double len = std::sqrt(len2);
    if (std::fabs(len - 1.0) > kNormalSlack) return false;
    for (int i = 0; i < 3; ++i) normal[i] = static_cast<float>(t.normal[i] / len);
    return true;
}

KilnResult begin(const Env& env, KilnOwner owner, uint64_t* out_session) {
    if (!owner || !out_session) return KILN_ERR_INVALID_ARGUMENT;
    *out_session = 0;
    if (!env.owner_alive) return KILN_ERR_REVOKED;
    const char* why = nullptr;
    bool installed = false;
    if (!env.client_side || !env.hooks || !usable(&why, &installed)) return KILN_ERR_UNAVAILABLE;
    if (!env.live_session) return KILN_BUILD_CURSOR_ERR_STALE;
    if (install_once() != Ready::Bound) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_mu);
    settle_fault_locked();
    if (g_cur.state == KILN_BUILD_CURSOR_STATE_ACTIVE) return KILN_BUILD_CURSOR_ERR_BUSY;
    Session s;
    s.id = ++g_next_id;
    s.owner = owner;
    s.client_session = env.live_session;
    s.state = KILN_BUILD_CURSOR_STATE_ACTIVE;
    g_cur = s;
    g_session_applied.store(0, std::memory_order_relaxed);
    Target t{};
    t.session = s.id;
    store_target(t);
    g_active_world.store(env.live_session, std::memory_order_release);
    g_active.store(s.id, std::memory_order_release);
    *out_session = s.id;
    return KILN_OK;
}

KilnResult set(const Env& env, KilnOwner owner, uint64_t session, const KilnBuildCursorTarget* target) {
    if (!owner) return KILN_ERR_INVALID_ARGUMENT;
    Target t{};
    t.session = session;
    if (target) {
        if (target->size < sizeof(KilnBuildCursorTarget)) return KILN_ERR_INVALID_ARGUMENT;
        const auto request = *target;
        if (!target_ok(request, t.fixed, t.normal)) return KILN_ERR_INVALID_ARGUMENT;
        t.flags = request.flags;
        t.material = request.reserved;
    }
    if (!env.owner_alive) return KILN_ERR_REVOKED;
    if (!env.client_side || !env.hooks) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_mu);
    settle_fault_locked();
    if (!own_active_locked(owner, session)) return KILN_BUILD_CURSOR_ERR_STALE;
    if (t.flags && env.live_session != g_cur.client_session) return KILN_BUILD_CURSOR_ERR_STALE;
    store_target(t);
    g_cur.has_target = (t.flags & KILN_BUILD_CURSOR_TARGET_SET) != 0;
    return KILN_OK;
}

KilnResult end(KilnOwner owner, uint64_t session, uint32_t reason) {
    if (!owner) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mu);
    settle_fault_locked();
    if (!own_active_locked(owner, session)) return KILN_BUILD_CURSOR_ERR_STALE;
    end_locked(reason == KILN_BUILD_CURSOR_END_GAME_MENU || reason == KILN_BUILD_CURSOR_END_DEATH
                   ? reason
                   : static_cast<uint32_t>(KILN_BUILD_CURSOR_END_CLOSED));
    return KILN_OK;
}

KilnResult status(KilnOwner owner, uint64_t session, KilnBuildCursorStatus* out) {
    if (!owner || !out || out->size < sizeof(KilnBuildCursorStatus)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    std::lock_guard lock(g_mu);
    settle_fault_locked();
    if (!session || g_cur.id != session || g_cur.owner != owner) return KILN_OK;  // UNKNOWN
    out->state = g_cur.state;
    out->end_reason = g_cur.end_reason;
    out->client_session = g_cur.client_session;
    out->has_target = g_cur.has_target ? 1 : 0;
    out->applied = g_session_applied.load(std::memory_order_acquire);
    return KILN_OK;
}

void bind(const Layout& layout) {
    g_result.store(layout.result, std::memory_order_relaxed);
    g_normal.store(layout.normal, std::memory_order_relaxed);
    g_material.store(layout.material, std::memory_order_relaxed);
    g_valid.store(layout.valid, std::memory_order_relaxed);
    if (!g_bound.exchange(layout.result != 0, std::memory_order_acq_rel) && layout.result) changed();
}

bool sample_terrain_material(const int64_t fixed[3], const float normal[3], uint32_t session, const Voxels& voxels,
                             uint8_t* out_material) {
    if (out_material) *out_material = 0;
    if (!fixed || !normal || !session || !voxels.geometry || !voxels.read_box) return false;
    VoxelGridGeom g{};
    if (!voxels.geometry(voxels.ctx, session, &g) || !valid_voxel_geom(g)) return false;

    double pos[3], n[3];
    double nlen2 = 0;
    for (int a = 0; a < 3; ++a) {
        pos[a] = static_cast<double>(fixed[a]) / kFixedOne;
        n[a] = normal[a];
        if (!std::isfinite(pos[a]) || !std::isfinite(n[a])) return false;
        nlen2 += n[a] * n[a];
    }
    const double nlen = std::sqrt(nlen2);
    if (!std::isfinite(nlen) || !(nlen > 0.5)) return false;
    for (int a = 0; a < 3; ++a) n[a] /= nlen;

    const double s = g.cell_size;
    // The surface itself (at target or 1 cm inward) must lie inside the voxel grid.
    int32_t surface[3];
    const bool inside = world_to_cell(pos, g, surface);
    const double inset[3] = {pos[0] - s * n[0] / 50, pos[1] - s * n[1] / 50, pos[2] - s * n[2] / 50};
    if (!inside && !world_to_cell(inset, g, surface)) return false;
    const Probe inward = trace_cells(g, pos, n, -0.75);
    const Probe outward = inside ? trace_cells(g, pos, n, 0.5) : Probe{};
    // Only a full target cell can be under a rising surface layer. Look for air beyond that layer.
    const double sky[3] = {pos[0] + 1.5 * s * n[0], pos[1] + 1.5 * s * n[1], pos[2] + 1.5 * s * n[2]};
    int32_t sky_cell[3]{};
    const bool sky_in_grid = outward.count > 1 && world_to_cell(sky, g, sky_cell);
    const bool above_top = sky[1] >= g.origin[1] + g.cells_max[1] * s &&
                           sky[0] >= g.origin[0] && sky[0] < g.origin[0] + g.cells_max[0] * s &&
                           sky[2] >= g.origin[2] && sky[2] < g.origin[2] + g.cells_max[2] * s;

    int32_t bmin[3] = {INT32_MAX, INT32_MAX, INT32_MAX};
    int32_t bmax[3] = {INT32_MIN, INT32_MIN, INT32_MIN};
    auto include = [&](const int32_t c[3]) {
        for (int a = 0; a < 3; ++a) {
            if (c[a] < bmin[a]) bmin[a] = c[a];
            if (c[a] > bmax[a]) bmax[a] = c[a];
        }
    };
    for (int i = 0; i < inward.count; ++i) include(inward.cells[i]);
    for (int i = 1; i < outward.count; ++i) include(outward.cells[i]);
    if (sky_in_grid) include(sky_cell);

    uint32_t dims[3]{};
    size_t count = 1;
    for (int a = 0; a < 3; ++a) {
        if (bmin[a] > bmax[a]) return false;
        const int64_t span = static_cast<int64_t>(bmax[a]) - bmin[a] + 1;
        if (span <= 0 || span > static_cast<int64_t>(kMaxSampleCells)) return false;
        dims[a] = static_cast<uint32_t>(span);
        if (count > kMaxSampleCells / dims[a]) return false;
        count *= dims[a];
    }

    uint16_t buf[kMaxSampleCells]{};
    if (!voxels.read_box(voxels.ctx, session, bmin, dims, buf, count)) return false;

    auto cell_at = [&](const int32_t c[3]) -> uint16_t {
        const size_t x = static_cast<size_t>(c[0] - bmin[0]);
        const size_t y = static_cast<size_t>(c[1] - bmin[1]);
        const size_t z = static_cast<size_t>(c[2] - bmin[2]);
        return buf[(z * dims[1] + y) * dims[0] + x];
    };

    for (int i = 0; i < inward.count; ++i) {
        const uint16_t v = cell_at(inward.cells[i]);
        if (is_building_cell(v)) return false;
        if (is_terrain_cell(v)) {
            uint16_t chosen = v;
            // If the target point itself sits inside a full solid cell, check one step outward for a thin top
            // surface layer (with open air beyond it) so a gently rising soil bed reports its top soil.
            if (i == 0 && static_cast<uint8_t>(v >> 8) == kFullFill && outward.count > 1) {
                const bool sky_above = above_top || (sky_in_grid && !is_occupied_cell(cell_at(sky_cell)));
                for (int j = 1; j < outward.count; ++j) {
                    const uint16_t above = cell_at(outward.cells[j]);
                    if (is_building_cell(above)) return false;
                    if (!is_terrain_cell(above)) break;
                    if (sky_above) chosen = above;
                }
            }
            if (out_material) *out_material = static_cast<uint8_t>(chosen & 0xffu);
            return true;
        }
    }
    return false;
}

void apply(uintptr_t frame, const Memory& m, const Voxels* voxels) {
    if (!frame || !g_bound.load(std::memory_order_acquire)) return;
    const uint64_t id = g_active.load(std::memory_order_acquire);
    if (!id || g_faulted.load(std::memory_order_acquire) == id) return;
    const uint32_t live = g_live.load(std::memory_order_acquire);
    if (!live || live != g_active_world.load(std::memory_order_acquire)) return;
    Target t{};
    bool got = false;
    for (int attempt = 0; attempt < 3 && !got; ++attempt) got = load_target(&t);
    if (!got) {
        g_skipped.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    if (t.session != id || !(t.flags & KILN_BUILD_CURSOR_TARGET_SET)) return;
    const uintptr_t r = frame + g_result.load(std::memory_order_relaxed);
    const uintptr_t valid_at = r + g_valid.load(std::memory_order_relaxed);
    // Only the game's current, valid hit can supply an implicit material at an exact position match. Read its
    // validity before looking at the position, since the other bytes behind a miss need not be initialised.
    // For a moved target without an explicit material, sample the live client voxel world for terrain material.
    bool keep_material = false;
    uint8_t material = static_cast<uint8_t>(t.material);
    if (!(t.flags & KILN_BUILD_CURSOR_TARGET_MATERIAL)) {
        uint8_t hit = 0;
        int64_t point[3];
        keep_material = read(m, valid_at, hit) && hit == 1 && read(m, r, point) &&
                        std::memcmp(point, t.fixed, sizeof point) == 0;
        if (!keep_material && voxels) {
            uint8_t sampled = 0;
            if (sample_terrain_material(t.fixed, t.normal, live, *voxels, &sampled)) material = sampled;
        }
    }
    const auto active = [=] {
        return g_active.load(std::memory_order_acquire) == id && g_live.load(std::memory_order_acquire) == live;
    };
    if (!active()) return;
    const auto fault = [id] {
        g_faulted.store(id, std::memory_order_release);
        g_faults.fetch_add(1, std::memory_order_relaxed);
    };
    // A real hit already has valid=1. Never leave its soil attached to a new position after a failed copy.
    const uint8_t valid = 1, invalid = 0;
    if (!write(m, valid_at, &invalid, 1)) return fault();
    if (!write(m, r, t.fixed, sizeof t.fixed) ||
        !write(m, r + g_normal.load(std::memory_order_relaxed), t.normal, sizeof t.normal) ||
        (!keep_material && !write(m, r + g_material.load(std::memory_order_relaxed), &material, 1))) return fault();
    if (!active()) return;
    if (!write(m, valid_at, &valid, 1)) return fault();
    g_applied.fetch_add(1, std::memory_order_relaxed);
    g_session_applied.fetch_add(1, std::memory_order_relaxed);
}

void session_live(uint32_t session) {
    g_live.store(session, std::memory_order_release);
    const uint64_t id = g_active.load(std::memory_order_acquire);
    if (!id || g_active_world.load(std::memory_order_acquire) == session) return;
    std::lock_guard lock(g_mu);
    if (g_cur.state == KILN_BUILD_CURSOR_STATE_ACTIVE && g_cur.client_session != session)
        end_locked(KILN_BUILD_CURSOR_END_WORLD);
}

void session_ended(uint32_t session) {
    uint32_t live = session;
    g_live.compare_exchange_strong(live, 0, std::memory_order_acq_rel);
    std::lock_guard lock(g_mu);
    if (g_cur.state == KILN_BUILD_CURSOR_STATE_ACTIVE && g_cur.client_session <= session)
        end_locked(KILN_BUILD_CURSOR_END_WORLD);
}

void owner_gone(KilnOwner owner) {
    if (!owner) return;
    std::lock_guard lock(g_mu);
    if (g_cur.state == KILN_BUILD_CURSOR_STATE_ACTIVE && g_cur.owner == owner) end_locked(KILN_BUILD_CURSOR_END_UNLOADED);
}

void set_installer(Installer install) {
    std::lock_guard install_lock(g_install_mu);
    g_installer.store(install, std::memory_order_release);
    g_install_failed.store(false, std::memory_order_release);
    changed();
}

void unbound_reason(const char* why) {
    g_why.store(why ? why : kUnbound, std::memory_order_release);
    changed();
}

bool usable(const char** why, bool* installed) {
    const bool bound = g_bound.load(std::memory_order_acquire);
    if (installed) *installed = bound;
    if (bound || g_installer.load(std::memory_order_acquire)) {
        if (why) *why = nullptr;
        return true;
    }
    if (why) *why = g_why.load(std::memory_order_acquire);
    return false;
}

bool install_failed() { return g_install_failed.load(std::memory_order_acquire); }
uint64_t generation() { return g_generation.load(std::memory_order_acquire); }

Stats stats() {
    return {g_applied.load(std::memory_order_relaxed), g_skipped.load(std::memory_order_relaxed),
            g_faults.load(std::memory_order_relaxed), g_installs.load(std::memory_order_relaxed)};
}

void set_clock_for_tests(int64_t (*ns)()) { g_clock.store(ns ? ns : &steady_ns, std::memory_order_relaxed); }

void hold_write_for_tests(bool held) {
    g_held_for_tests.store(held, std::memory_order_relaxed);
    if (!held && (g_tseq.load(std::memory_order_acquire) & 1)) g_tseq.fetch_add(1, std::memory_order_release);
}

void reset_for_tests() {
    std::lock_guard install_lock(g_install_mu);
    std::lock_guard lock(g_mu);
    g_cur = Session{};
    g_next_id = 0;
    g_active.store(0);
    g_active_world.store(0);
    g_live.store(0);
    g_faulted.store(0);
    g_session_applied.store(0);
    g_held_for_tests.store(false);
    g_tseq.store(0);
    for (auto& w : g_twords) w.store(0);
    g_bound.store(false);
    g_result.store(0);
    g_normal.store(0);
    g_material.store(0);
    g_valid.store(0);
    g_applied.store(0);
    g_skipped.store(0);
    g_faults.store(0);
    g_installs.store(0);
    g_installer.store(nullptr);
    g_install_failed.store(false);
    g_last_attempt_ns = 0;
    g_why.store(kUnbound);
    g_clock.store(&steady_ns);
    changed();
}

}  // namespace kiln::build_cursor

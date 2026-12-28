// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.build's engine layouts behind the build and terrain actions)
// kiln.build internals. Engine facts come from sigdb/symbols/server.d/build.json; docs/re/build.md has the evidence.
#pragma once
#include <array>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <iosfwd>
#include <mutex>
#include <string>
#include <string_view>
#include <vector>

#include "../gameplay/include/kiln_zone_box.h"
#include "kept_chunks.h"
#include "kiln_api.h"
#include "services/kiln_build.h"
#include "services/kiln_gameplay.h"
#include "services/kiln_spawn.h"
#include "services/kiln_world.h"

namespace kb {

extern const KilnApi* g_api;
extern KilnOwner g_owner;

void logf(int level, const char* fmt, ...);
#define KB_E(...) ::kb::logf(KILN_LOG_ERROR, __VA_ARGS__)
#define KB_W(...) ::kb::logf(KILN_LOG_WARN, __VA_ARGS__)
#define KB_I(...) ::kb::logf(KILN_LOG_INFO, __VA_ARGS__)
#define KB_D(...) ::kb::logf(KILN_LOG_DEBUG, __VA_ARGS__)

inline KilnStr kstr(std::string_view s) { return KilnStr{s.data(), s.size()}; }
inline std::string_view sv(KilnStr s) { return s.ptr ? std::string_view(s.ptr, s.len) : std::string_view(); }

uint32_t fnv1a(std::string_view s, uint32_t h = 0x811c9dc5u);
inline uint32_t ecs_hash(std::string_view name) { return fnv1a(name, fnv1a("keen::ecs::")); }
inline double fixed_to_m(int64_t v) { return static_cast<double>(v) / 4294967296.0; }
int64_t m_to_fixed(double m);

// ---- engine layout (resolved at boot) ----
struct Layout {
    int64_t grid_iface = -1;       // ecs::VoxelGrid + this = {wrapper, read, region, origin, ready, occupied, slot4}
    int64_t wrapper_world = -1;    // wrapper + this = VoxelWorld
    int64_t level = -1;            // edit level (6)
    int64_t world_lock = -1, world_init = -1, world_global_task = -1, world_resources = -1, world_store = -1;
    int64_t world_origin = -1, world_levels = -1, level_stride = 40;
    int64_t store_unavailable = -1, store_layer = -1, store_lock = -1;
    int64_t item_material_ref = -1, item_material_id = -1, item_placed_entity = -1;
    int64_t bzs_bases = -1, zone_stride = 72, zone_entity = -1, zone_abandoned = -1;  // BuildZoneSystem base zones
    // build.placement (0.2.0-dev.32.17): the no-build query's answer bits and the zone kinds the build cursor checks
    int64_t nobuild_strict = -1, nobuild_lenient = -1, no_build_kinds = -1;
    float base_size = 0;           // level-0 cell size (32 m); cell size = base_size / 2^level
};
extern Layout L;

struct Fns {
    // ecs::VoxelGrid interface slot addresses (verified against game_functions resolved addresses)
    uintptr_t grid_read = 0, grid_ready = 0;
};
extern Fns fn;

struct Features {
    bool read = false, write = false, items = false, props = false, zones = false, persist = false, placement = false;
};
extern Features F;

struct Stats {
    std::atomic<uint64_t> reads{0}, writes{0}, cells_read{0}, cells_written{0}, blocks_written{0}, props_placed{0},
        props_removed{0}, refused{0};
};
extern Stats S;

// other services (on_ready; may be null)
extern const KilnSpawnApi* g_spawn;
extern const KilnWorldApi* g_world;
extern const KilnZoneBoxApi* g_zone_box;  // kiln.gameplay's box check; null = RespectZones edits are refused

uintptr_t server_world();
bool tick_thread();
bool world_running();  // the save finished loading (kiln.spawn's Run state, or after the first Pre when it is absent)
void set_detail(const char* fmt, ...);
void detail_copy(char* out, size_t n);

// ---- voxels (voxel.cpp; tick thread) ----
constexpr uint32_t kBlock = 8;
constexpr uint64_t kMaxCells = 1ull << 22;
struct VoxelWorld {
    uintptr_t world = 0;     // server world this was resolved for
    uintptr_t grid = 0, wrapper = 0, voxels = 0;
    uintptr_t read = 0, ready = 0;
    double cell = 0.5;
    double origin[3] = {0, 0, 0};
    uint32_t tile[2] = {0, 0}, tiles[2] = {0, 0};
    bool ok = false;
};
void block_world_closed(); // discard session-owned terrain damage; fault latches remain
void vox_world_closed();  // world teardown: invalidate pointers even when an ECS address is reused
const VoxelWorld* vox();  // resolves (once per server world); nullptr when unavailable
KilnResult vox_grid(KilnBuildGrid* out);
// true when every streaming tile under the box is loaded; with `request`, touches the missing ones (loads them)
bool vox_ready_box(const VoxelWorld& v, const int32_t origin[3], const uint32_t dims[3], bool request = false);
KilnResult vox_read(const int32_t origin[3], const uint32_t dims[3], KilnVoxel* out, size_t capacity);
// Writes `cells` (dims, x fastest; mask optional). Fills *result.
KilnResult vox_write(const KilnBuildWrite* w, KilnBuildResult* result, uint32_t zone_action);
// Prepared whole blocks (write_blocks.cpp, since 0.2.0-dev.32.18; kiln_build.h "Prepared block writes"). Fills *result.
KilnResult vox_write_blocks(const KilnBuildBlockWrite* w, KilnBuildBlockResult* result, uint32_t zone_action);
bool box_ok(const int32_t origin[3], const uint32_t dims[3], uint64_t* count);

// world <-> cell helpers
inline int32_t cell_of(const VoxelWorld& v, int axis, double m) {
    return static_cast<int32_t>(std::floor((m - v.origin[axis]) / v.cell));
}
inline double cell_lo(const VoxelWorld& v, int axis, int32_t c) { return v.origin[axis] + c * v.cell; }

// checks shared by voxel and prop edits (policy.cpp)
// RespectZones (policy.cpp): the zone that denies `action` to `actor` somewhere in the box (touching it is not inside),
// 0 = allowed, ~0u = it cannot be checked (detail set).
uint32_t zone_denies_box(KilnEntity actor, KilnVec3 lo, KilnVec3 hi, uint32_t action);
bool touches_base(KilnVec3 lo, KilnVec3 hi, KilnEntity* altar);
// The first of `boxes` ({lo, hi} metres) that touches a player base, reading the base list once (write_blocks);
// boxes.size() when none does. An unreadable base list refuses as touches_base does: 0 (detail set).
size_t first_touching_base(const std::vector<std::array<KilnVec3, 2>>& boxes, KilnEntity* altar);
KilnResult bases_list(KilnBuildBase* out, size_t capacity, size_t* count);
KilnResult zone_query(KilnBuildZoneQuery* q);  // the game's placement-zone checks (build.placement)

// ---- shapes (shapes.cpp; tick thread) ----
KilnResult shape_box(const KilnBuildShape* s, int32_t origin[3], uint32_t dims[3]);
KilnResult shape_run(const KilnBuildShape* s, KilnBuildResult* result);

// ---- props (props.cpp; tick thread) ----
void props_resolve();
void props_scale_caps();  // the kiln.caps row build.prop_scale (on_ready, then Pre until decided)
KilnResult prop_place(const KilnBuildProp* p, KilnEntity* out);
KilnResult prop_remove(KilnEntity e);
KilnResult props_in_box(KilnVec3 min, KilnVec3 max, uint32_t filter, KilnBuildPropInfo* out, size_t capacity,
                        size_t* count);
KilnResult prop_info(KilnEntity e, KilnBuildPropInfo* out);
uint32_t item_material(uint32_t item);
KilnResult item_template(uint32_t item, KilnGuid* out);

// ---- Kiln save regions (regions.cpp) ----
bool regions_install();  // kiln_plugin_main: hook the game's save-region builder
void voxel_save_install(bool world_site);
void voxel_save_reset() noexcept;         // clears plan (all threads) AND session compaction cache
void voxel_save_reset_plan() noexcept;    // clears per-pass plan only (keeps session cache across autosaves)
void voxel_save_world_closed() noexcept;  // clears plan (all threads) and session compaction cache on world stop (thread-safe)
void voxel_save_begin(const void* list, const void* zones) noexcept;
// ---- dynamic uncapped Solid VoxelStore expansion (voxel_store_dynamic.cpp) ----
void voxel_store_dynamic_install();  // kiln_plugin_main: hook Solid/Fog VoxelStore create/destroy/budget before any world loads
KilnResult voxel_store_stats_snapshot(KilnBuildVoxelStoreStats* out);  // any thread
// The Fog store whose TlsfAllocator is at alloc grows when it fills (0.2.0-dev.33.17); any thread.
bool voxel_store_dynamic_grows_fog(void* alloc) noexcept;
// ---- Shroud-removal jobs past the fog VoxelWorld's 16-slot queue (fog_jobs.cpp, docs/re/build.md §19) ----
void fog_jobs_install();               // kiln_plugin_main: hook FogJobPush, VoxelWorldUpdate, VoxelWorldDestroy
void fog_jobs_world_closed() noexcept; // world stop: forget every kept job
// The lab debug channel (debug.cpp; tick thread): the fog world, its queue and its store, and the solid store; the
// FogVoxelMapping table at +levels_off (the fog id levels the lift's mask is made of: +0x60 on 27410447 / 27410843,
// docs/re/build.md §19); a lift job of one's own: a cube of `side` metres around (x, y, z) clearing the ids of levels
// 1..max_level, pushed through the game's FogJobPush (Kiln's own observer sees it).
void fog_debug_store();
void fog_debug_levels(int64_t levels_off);
void fog_debug_push(double x, double y, double z, double side, int max_level, int64_t levels_off);
// ---- the water simulation's heap grows when it fills (water_store_dynamic.cpp, docs/re/world.md "The water store") ----
void water_store_dynamic_install();  // kiln_plugin_main, after voxel_store_dynamic_install: hook WaterHeapCreate/WaterUsedBudget
// The lab debug channel's water commands (waterstore, waterwatch, waterballast, waterfill; tick thread); false: not one of them.
bool water_store_debug(const std::string& cmd, std::istringstream& in);
// ---- room for more animated bodies when a mod or a limits value asks (body_store.cpp, docs/re/build.md §20) ----
void body_store_install() noexcept;  // kiln_plugin_main: registers kiln.bodies; hooks nothing until something asks
bool body_store_debug(const std::string& cmd, std::istringstream& in);  // the lab debug channel's bodystore, bodyballast
// ---- sleeping water the game would never wake again (water_wake.cpp, docs/re/world.md "Waking a sleeping chunk") ----
void water_wake_install() noexcept;  // kiln_plugin_main: hook WaterMaintenance
void water_wake_debug();             // the lab debug channel's waterstore (tick thread)
void terrain_budget_reset();
bool terrain_budget_reserve(uint32_t read, uint32_t write);
void terrain_budget_charge(double ms);
bool regions_save_running(); // a confirmed load of the current world, never a count of process steps
bool regions_lifecycle_safe(); // installed world-stop observer AND a functioning core destroy hook
void regions_ready();    // on_ready
void regions_keep(const int32_t origin[3], const uint32_t dims[3]);      // tick: chunks of a committed write
void regions_keep_blocks(const std::vector<std::array<int32_t, 3>>& origins, uint32_t edge);  // write_blocks: once a call
size_t regions_release(const int32_t origin[3], const uint32_t dims[3]);  // chunks inside the box, forgotten
void regions_flush();    // Pre: write regions.json when it changed
void regions_status(uint64_t* chunks, uint64_t* saves, uint64_t* boxes);
std::vector<KeptChunk> regions_kept_chunks();  // since 0.2.0-dev.33.2: a copy of the kept chunks, ascending (x, y, z)
std::string regions_world();        // the running world's GUID text from kiln.saves ("" while unknown); any thread
bool regions_saves_written(uint64_t* written);  // kiln.saves' count of world files written this session

// ---- transient edits (transient.cpp, transient_journal.cpp): KILN_BUILD_F_TRANSIENT cells are put back at the next start ----
// A transient write of the block-aligned box wo/wd, BEFORE it commits: `old`/`cur` are its cells before and after,
// `addressed` the cells it sets. KILN_OK when the change is on disk; otherwise the write must not commit (detail set).
KilnResult transient_note_before(const int32_t wo[3], const uint32_t wd[3], const KilnVoxel* old, const KilnVoxel* cur,
                                 const uint8_t* addressed);
// A kept write (any write without the flag) of the box, BEFORE it commits: the journaled cells it sets leave the journal,
// on disk first. KILN_OK when done (or nothing journaled is touched); otherwise the write must not commit (detail set).
KilnResult transient_kept_before(const int32_t wo[3], const uint32_t wd[3], const uint8_t* addressed);
// A commit fault restores the previous journal states of the blocks the caller identifies as uncommitted.
void transient_write_failed(const std::vector<std::array<int32_t, 3>>& uncommitted);
// The same two for whole blocks (write_blocks, since 0.2.0-dev.32.18): each array holds kBlock^3 cells per block,
// block after block, x fastest. All block changes are staged together before the journal writes them.
KilnResult transient_note_before_blocks(const std::vector<std::array<int32_t, 3>>& blocks, const KilnVoxel* old,
                                        const KilnVoxel* cur, const uint8_t* addressed);
KilnResult transient_kept_before_blocks(const std::vector<std::array<int32_t, 3>>& blocks, const uint8_t* addressed);
void transient_world_closed();  // unbind even without a server tick between hosted sessions
void transient_pre(uint64_t step);  // Pre: bind to the world, put back an earlier session's cells, compact
void transient_before_save();       // the game builds its save-region list: compact the journal
// Commits one 8x8x8 block (cells x fastest) through the engine's store commit; false when the writer faulted.
bool vox_commit_block(const VoxelWorld& v, const int32_t borg[3], KilnVoxel* cells);

// ---- self-test (selftest.cpp; labs: <kiln>/data/kiln.build/selftest) ----
void selftest_init();
void selftest_pre(uint64_t step);

// ---- SEH guards (seh.cpp; no C++ objects with destructors in these frames) ----
struct ReadRequest {
    uint16_t* data;
    uint64_t count;
    uint32_t dims[3];
    uint32_t level;
    int32_t origin[3];
    uint32_t pad;
};
static_assert(sizeof(ReadRequest) == 48, "engine voxel read request");
struct CellSpan {
    uint16_t* data;
    uint64_t count;
};
bool seh_copy(void* dst, const void* src, size_t n);

}  // namespace kb

// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.queries water: the game's in-water test (a read, since 0.2.0-dev.32.14) and its Add, Remove and ClearBox (the water writes, since 0.2.0-dev.32.17), all called between the server's updates on their own thread)
// gate: raw-function reads non-function .rdata constant queries/WaterCellSize via api->symbol
// kiln.queries water (services/kiln_queries.h "water", since 0.2.0-dev.32.14): whether a point is under the server's
// water and how far the water reaches above it. The sites are Town Portals 2.0.4's (GreeneyeDS / Greeneye0, MIT;
// src/portal_water.cpp; sigdb/symbols/server.d/queries-water.json): the GameServer's update, which reads the
// WaterSimulationServer resource first (the server's pointer to it is queries/water.server_sim), and the game's
// in-water test on that resource. Town Portals asks the test right after the update, on the update's thread; so does
// this: the update is hooked only to learn the server and its thread (an observer: arguments, result and flow are the
// game's), and a question is answered on the tick thread only when that is the update's thread, between two updates.
// Otherwise the answer is "OtherThread": nothing here reads water while the game may be changing it.
// Water writes (kiln_queries.h "water writes", since 0.2.0-dev.32.17; sigdb/symbols/server.d/water-write.json): the
// game's own Add, Remove and ClearBox on the same resource, under the same gate (the update's thread, between two
// updates; else KILN_ERR_WRONG_THREAD), for Kiln.Build's water edits. Kiln puts no cap on a radius, an amount or a box
// and counts no reads or writes a step (since 0.2.0-dev.32.17: a large request is the game's work). What stays is
// safety: the thread gate, a box clamped to the simulation's area first (ClearBox clamps each side once only), every
// game call under SEH, the game's answers mapped to a status, and a fault or an answer Kiln does not know turning the
// writes off for the process (docs/re/world.md "Water writes"; docs/kiln/services/queries.md "Water writes").
#include <windows.h>

#include <atomic>
#include <bit>
#include <vector>
#include <cstdio>
#include <cstring>

#include "game_functions/queries.g.h"
#include "internal.h"
#include "seh.h"
#include "water_core.h"

namespace kq {
namespace {

namespace gf = kiln::gate::functions;

#define KQW_STR(s) KilnStr{s, sizeof(s) - 1}
constexpr char kWaterFeature[] = "queries.water";
constexpr char kWriteFeature[] = "queries.water_write";
constexpr char kLakesFeature[] = "queries.water_lakes";
constexpr uint8_t kKeepLakeDispenserType = 2;      // kiln-game-value: sigdb @queries/WaterDispenserTick.fields matches the type comparison (3C 02)
constexpr uint64_t kMaxSanityLakes = 65536;        // kiln-game-value: not a game value: SEH walk bound against corrupt counts
constexpr uint64_t kMaxSanityDispensers = 1u << 20;  // kiln-game-value: not a game value: SEH walk bound against corrupt counts

// the update site all three features rest on (queries/WaterServerUpdate, queries/water.server_sim)
int64_t g_sim_offset = -1;
std::atomic<void*> g_server{nullptr};  // the GameServer whose update ran last; cleared when the server world stops
std::atomic<unsigned long> g_update_thread{0};
thread_local bool t_in_update = false;
std::atomic<bool> g_told_thread{false};

// the reader
const char* g_off_why = nullptr;     // why it is off from the start (boot, on_ready)
std::atomic<bool> g_on{false};       // latched off: never back on in this process

// shared water simulation area (used by both water_write and water_lakes)
uintptr_t g_cell_at = 0;
int64_t g_origin = -1, g_origin_z = -1, g_size = -1, g_size_z = -1, g_add_added = -1;
float g_cell = 0;

// the writes
const char* g_write_off_why = nullptr;
std::atomic<bool> g_write_on{false};  // latched off: never back on in this process

// runtime lakes (since 0.2.0-dev.33.7)
WaterLakeOffsets g_lakes{};
const char* g_lakes_off_why = nullptr;
uint32_t g_lakes_off_reason = KILN_CAP_REASON_POLICY;
std::atomic<bool> g_lakes_on{false};  // latched off: never back on in this process

void report(const char* feature, uint32_t state, uint32_t reason, const char* why) {
    if (!g_caps || !g_caps->report) return;
    g_caps->report(g_owner, KilnStr{feature, std::strlen(feature)}, state, reason, KilnStr{why, std::strlen(why)});
}

void water_off(const char* why) {
    if (!g_on.exchange(false)) return;
    logf(KILN_LOG_ERROR, "queries: %s: %s is off for this process", why, kWaterFeature);
    report(kWaterFeature, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
}

void write_off(const char* why) {
    if (!g_write_on.exchange(false)) return;
    logf(KILN_LOG_ERROR, "queries: %s: %s is off for this process", why, kWriteFeature);
    report(kWriteFeature, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
}

void lakes_off(const char* why) {
    if (!g_lakes_on.exchange(false)) return;
    logf(KILN_LOG_ERROR, "queries: %s: %s is off for this process", why, kLakesFeature);
    report(kLakesFeature, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
}

// The GameServer's update: noted before and cleared after the game's own.
void on_update_before(gf::queries::waterServerUpdate::BeforeEvent& ev) {
    g_update_thread.store(GetCurrentThreadId(), std::memory_order_relaxed);
    g_server.store(ev.server, std::memory_order_release);
    t_in_update = true;
}

void on_update_after(gf::queries::waterServerUpdate::AfterEvent&) { t_in_update = false; }

KilnResult refuse(KilnQueryWaterResult* out, KilnStr reason) {
    out->ok = 0;
    out->reason = reason;
    return KILN_OK;
}

// ---- the gate, the reader's and the writes' ------------------------------------------------------------------------

enum class Gate { Open, NotTick, InsideProgram, NotReady, OtherThread, Faulted };

// The tick thread, and not mid-step: inside a world program or the update itself the world is changing. Safety: the game
// reads and writes its water only on its update's thread, so a call anywhere else could race it.
Gate gate_thread() {
    if (!g_api->on_tick_thread()) return Gate::NotTick;
    if (in_program() || t_in_update) return Gate::InsideProgram;
    return Gate::Open;
}

// A server world whose update ran, on this very thread (so between two of its updates), and its water resource.
Gate gate_world(const Clock& c, void** resource) {
    void* server = g_server.load(std::memory_order_acquire);
    if (!world_ready(c) || !server) return Gate::NotReady;
    const unsigned long here = GetCurrentThreadId(), there = g_update_thread.load(std::memory_order_relaxed);
    if (here != there) {
        if (!g_told_thread.exchange(true))
            logf(KILN_LOG_WARN, "queries: the game updates its water on thread %lu, the tick thread is %lu: water reads and writes answer OtherThread", there, here);
        return Gate::OtherThread;
    }
    if (!seh_copy(reinterpret_cast<uintptr_t>(server) + static_cast<uintptr_t>(g_sim_offset), resource, sizeof *resource)) return Gate::Faulted;
    return *resource ? Gate::Open : Gate::NotReady;
}

// The update site: the update's hook and the server's pointer to the simulation. False: *why says what is missing.
bool resolve_update_site(const char** why) {
    if (!gf::queries::waterServerUpdate::is_resolved()) {
        *why = "the server update's symbol is missing";
    } else if (g_api->constant(KQW_STR("queries/water.server_sim"), &g_sim_offset) != KILN_OK || g_sim_offset <= 0 ||
               g_sim_offset > 0xffff) {  // kiln-game-value: not a game value: a bound on sigdb's queries/water.server_sim (a disp32 the update reads), Town Portals 2.0.4's sanity range
        *why = "constant queries/water.server_sim is missing or not an offset into the server";
    } else {
        return true;
    }
    return false;
}

// An offset sigdb captured from an instruction that reads the simulation (a disp8/disp32): positive and small.
bool sim_offset(const char* name, int64_t* out) {
    return g_api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK && *out > 0 &&
           *out <= 0xfffff;  // kiln-game-value: not a game value: a sanity bound on sigdb captures of disp32 offsets into the water simulation
}

bool resolve_area_site(const char** why) {
    if (g_api->symbol(KQW_STR("queries/WaterCellSize"), &g_cell_at) != KILN_OK || !g_cell_at) {
        *why = "symbol queries/WaterCellSize is missing";
        return false;
    }
    int64_t* const offsets[] = {&g_origin, &g_origin_z, &g_size, &g_size_z};
    const char* const names[] = {"queries/water.origin", "queries/water.origin_z", "queries/water.size", "queries/water.size_z"};
    for (size_t i = 0; i < sizeof offsets / sizeof *offsets; ++i)
        if (!sim_offset(names[i], offsets[i])) {
            *why = "a water area constant is missing or not an offset";
            return false;
        }
    return true;
}

// ---- the writes ----------------------------------------------------------------------------------------------------

KilnResult write_status(KilnQueryWaterWriteResult* out, uint32_t status) {
    out->status = status;
    out->ok = status == KILN_QUERY_WATER_WRITE_DONE;
    const char* why = water_write_reason(status);
    out->reason = KilnStr{why, std::strlen(why)};
    return KILN_OK;
}

// A game call faulted or answered what Kiln does not know: the water may have changed in part. This call says FAULT,
// every later one is KILN_ERR_UNAVAILABLE. Safety: every game call here goes through seh.cpp's guards (a fault is caught,
// never a crash of Kiln's own code), and this is where each guarded fault ends.
KilnResult write_fault(KilnQueryWaterWriteResult* out, KilnOwner owner, const char* what, unsigned long code) {
    char why[128];
    std::snprintf(why, sizeof why, "%s (0x%08lx)", what, code);
    logf(KILN_LOG_ERROR, "queries: a water write for owner %llu: %s", static_cast<unsigned long long>(owner), why);
    write_off(why);
    out->units = 0;
    return write_status(out, KILN_QUERY_WATER_WRITE_FAULT);
}

bool begin_write(KilnQueryWaterWriteResult* out) {
    if (!out || out->size < sizeof(KilnQueryWaterWriteResult)) return false;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof(KilnQueryWaterWriteResult));
    out->size = size;
    out->reason = KilnStr{"", 0};
    return true;
}

// The gate for a write. KILN_OK with *handle set: go on. KILN_OK with *handle NULL: out holds a refusal (NOT_READY).
// Anything else is the call's result. No calls are counted: every write the gate lets through goes to the game.
KilnResult open_write(KilnOwner owner, KilnQueryWaterWriteResult* out, void** handle) {
    *handle = nullptr;
    switch (gate_thread()) {
        case Gate::NotTick: return KILN_ERR_WRONG_THREAD;
        case Gate::InsideProgram: return out->reason = KQW_STR(kInsideProgram), KILN_ERR_WRONG_THREAD;
        default: break;
    }
    if (!g_write_on.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;
    const Clock c = now();
    void* resource = nullptr;
    switch (gate_world(c, &resource)) {
        case Gate::NotReady: return write_status(out, KILN_QUERY_WATER_WRITE_NOT_READY);
        case Gate::OtherThread: return out->reason = KQW_STR("OtherThread"), KILN_ERR_WRONG_THREAD;
        case Gate::Faulted: return write_fault(out, owner, "reading the server's water simulation faulted", 0);
        default: break;
    }
    *handle = resource;
    return KILN_OK;
}

bool valid_sim_ptr(uintptr_t p) {
    return p >= 0x10000 && p <= UINTPTR_MAX - 0x100010 && (p % alignof(uintptr_t)) == 0;  // kiln-game-value: not a game value: prevent pointer wrap for sim_offset captures
}

// The simulation's area as InArea, its test and ClearBox read it. False: a read faulted or pointer invalid.
bool read_area_sim(uintptr_t sim, WaterArea* area) {
    if (!valid_sim_ptr(sim)) return false;
    int32_t origin[2] = {};  // each pair read as the game's own movsd reads it: x, then y
    uint32_t size[2] = {};
    if (!seh_copy(sim + static_cast<uintptr_t>(g_origin), origin, sizeof origin) ||
        !seh_copy(sim + static_cast<uintptr_t>(g_origin_z), &area->origin[2], sizeof area->origin[2]) ||
        !seh_copy(sim + static_cast<uintptr_t>(g_size), size, sizeof size) ||
        !seh_copy(sim + static_cast<uintptr_t>(g_size_z), &area->size[2], sizeof area->size[2]))
        return false;
    area->origin[0] = origin[0], area->origin[1] = origin[1];
    area->size[0] = size[0], area->size[1] = size[1];
    area->cell = g_cell;
    return true;
}

bool read_area(void* handle, WaterArea* area) {
    uintptr_t sim = 0;
    if (!seh_copy(reinterpret_cast<uintptr_t>(handle), &sim, sizeof sim) || !sim) return false;
    return read_area_sim(sim, area);
}

// InArea for an Add or a Remove: 1 inside, 0 outside, -1 faulted (*code).
int in_area(void* handle, const int64_t* position, unsigned long* code) {
    const auto res = gf::queries::waterInArea::call(g_owner, handle, position);
    if (!res.ok()) {
        *code = res.status == KILN_GF_ERR_FAULTED ? 0xC0000005ul : static_cast<unsigned long>(res.status);
        return -1;
    }
    return res.value != 0 ? 1 : 0;
}

// ---- runtime lakes (since 0.2.0-dev.33.7) --------------------------------------------------------------------------

bool read_lake_record(uintptr_t lake_ptr, const WaterArea& area, KilnQueryWaterLake* out, bool* live) {
    *live = false;
    if (lake_ptr < 0x10000 || lake_ptr > UINTPTR_MAX - 96 || lake_ptr % alignof(uintptr_t)) return false;
    uint8_t deleted = 0;
    uint64_t extent = 0;
    uint32_t columns = 0;
    if (!seh_copy(lake_ptr + static_cast<uintptr_t>(g_lakes.deleted), &deleted, sizeof deleted) ||
        !seh_copy(lake_ptr + static_cast<uintptr_t>(g_lakes.extent), &extent, sizeof extent) ||
        !seh_copy(lake_ptr + static_cast<uintptr_t>(g_lakes.columns), &columns, sizeof columns))
        return false;
    if (deleted > 1) return false;
    if (deleted != 0 || (extent & 0xffffffffu) == 0 || (extent >> 32) == 0 || columns == 0) return true;

    uint32_t min_xz[2] = {}, max_xz[2] = {};
    uint32_t avg_surface = 0, keep_height = 0;
    uint16_t max_y = 0, min_y = 0, id = 0;
    uint8_t keep = 0;
    if (!seh_copy(lake_ptr, min_xz, sizeof min_xz) ||
        !seh_copy(lake_ptr + static_cast<uintptr_t>(g_lakes.max_cell), max_xz, sizeof max_xz) ||
        !seh_copy(lake_ptr + static_cast<uintptr_t>(g_lakes.avg_surface), &avg_surface, sizeof avg_surface) ||
        !seh_copy(lake_ptr + static_cast<uintptr_t>(g_lakes.max_y), &max_y, sizeof max_y) ||
        !seh_copy(lake_ptr + static_cast<uintptr_t>(g_lakes.min_y), &min_y, sizeof min_y) ||
        !seh_copy(lake_ptr + static_cast<uintptr_t>(g_lakes.id), &id, sizeof id) ||
        !seh_copy(lake_ptr + static_cast<uintptr_t>(g_lakes.keep), &keep, sizeof keep) ||
        !seh_copy(lake_ptr + static_cast<uintptr_t>(g_lakes.keep_height), &keep_height, sizeof keep_height))
        return false;
    if (id == 0) return true;
    if (keep > 1 || min_xz[0] >= max_xz[0] || min_xz[1] >= max_xz[1] || min_y > max_y ||
        max_xz[0] > area.size[0] || max_xz[1] > area.size[2] || max_y >= area.size[1]) return false;

    KilnQueryWaterLake rec{};
    rec.size = sizeof rec;
    rec.id = id;
    rec.column_count = columns;
    rec.keep_level = keep ? 1u : 0u;
    rec.average_surface_units = avg_surface;
    rec.keep_height_units = keep_height;
    rec.average_surface_y = water_lake_units_to_y(area, avg_surface);
    rec.keep_height_y = water_lake_units_to_y(area, keep_height);
    water_lake_fill_bounds(area, min_xz[0], min_xz[1], max_xz[0], max_xz[1], min_y, max_y, &rec);
    *out = rec;
    *live = true;
    return true;
}

// Prepare every affected field before the first store. Only naturally aligned scalars from validated records
// are touched. A late write/readback fault attempts to restore the original bytes and disables this feature.
struct LakeEdit {
    struct Field {
        uintptr_t address;
        size_t size;
        uint64_t before, after;
    };
    std::vector<Field> fields;
    template<class T> bool stage(uintptr_t address, T value) {
        static_assert(sizeof(T) <= sizeof(uint64_t));
        Field f{address, sizeof(T), 0, value};
        if (address % alignof(T) || !seh_copy(address, &f.before, f.size)) return false;
        if (f.before != f.after) fields.push_back(f);
        return true;
    }
    bool commit() {
        size_t n = 0;
        for (const Field& f : fields) {
            uint64_t check = 0;
            if (!seh_copy(f.address, &check, f.size) || check != f.before ||
                !seh_write(f.address, &f.after, f.size)) {
                rollback(n);
                return false;
            }
            ++n;
            if (!seh_copy(f.address, &check, f.size) || check != f.after) {
                rollback(n);
                return false;
            }
        }
        return true;
    }
    void rollback(size_t n) {
        while (n) {
            const Field& f = fields[--n];
            if (!seh_write(f.address, &f.before, f.size))
                logf(KILN_LOG_ERROR, "queries: restoring a lake setting failed, simulation may be partially changed");
        }
    }
};

bool stage_lake_dispensers(LakeEdit& edit, uintptr_t sim, uintptr_t lake_ptr, bool keep_level, uint32_t target_units) {
    uintptr_t bits_ptr = 0, values_ptr = 0;
    uint64_t cap = 0;
    if (!seh_copy(sim + static_cast<uintptr_t>(g_lakes.disp_bits), &bits_ptr, sizeof bits_ptr) ||
        !seh_copy(sim + static_cast<uintptr_t>(g_lakes.disp_cap), &cap, sizeof cap) ||
        !seh_copy(sim + static_cast<uintptr_t>(g_lakes.disp_values), &values_ptr, sizeof values_ptr))
        return false;
    if (cap == 0) return true;
    if (cap > kMaxSanityDispensers || bits_ptr < 0x10000 || values_ptr < 0x10000) return false;
    const uint64_t words = (cap + 63u) / 64u;
    const uintptr_t stride = static_cast<uintptr_t>(g_lakes.disp_stride);
    if (bits_ptr > UINTPTR_MAX - words * sizeof(uint64_t) || bits_ptr % 8 ||
        values_ptr > UINTPTR_MAX - cap * stride || values_ptr % alignof(uintptr_t)) return false;
    for (uint64_t w = 0; w < words; ++w) {
        uint64_t word = 0;
        if (!seh_copy(bits_ptr + static_cast<uintptr_t>(w * sizeof(uint64_t)), &word, sizeof word)) return false;
        while (word != 0) {
            const auto bit = std::countr_zero(word);
            word &= word - 1u;
            const uint64_t idx = w * 64u + bit;
            if (idx >= cap) break;
            const uintptr_t entry = values_ptr + static_cast<uintptr_t>(idx) * stride;
            uint8_t type = 0, disabled = 0;
            uintptr_t linked = 0;
            if (!seh_copy(entry + static_cast<uintptr_t>(g_lakes.disp_type), &type, sizeof type) ||
                !seh_copy(entry + static_cast<uintptr_t>(g_lakes.disp_lake), &linked, sizeof linked))
                return false;
            if (type != kKeepLakeDispenserType || linked != lake_ptr) continue;
            if (!seh_copy(entry + static_cast<uintptr_t>(g_lakes.disp_disabled), &disabled, sizeof disabled) ||
                disabled > 1)
                return false;
            if (keep_level) {
                // Only update enabled keep-level dispensers; never force-enable one disabled by the game or a prior release.
                if (disabled == 0 && !edit.stage(entry + static_cast<uintptr_t>(g_lakes.disp_volume), target_units))
                    return false;
            } else {
                // Pause and unlink disp->lake before clearing lake->keep: the game's lake-unlink routine skips
                // dispenser scanning when keep == 0, so leaving disp->lake set would dangle once the lake is freed.
                if (!edit.stage(entry + static_cast<uintptr_t>(g_lakes.disp_disabled), uint8_t{1}) ||
                    !edit.stage(entry + static_cast<uintptr_t>(g_lakes.disp_lake), uintptr_t{0}))
                    return false;
            }
        }
    }
    return true;
}

// Confirm no water worker job is queued, active, or holding the job-queue lock, and lake_busy is clear.
// Double-checked across a full fence in reverse transition order; false means SEH fault or corrupt busy byte.
bool water_sim_idle(uintptr_t sim, uintptr_t queue, bool* idle) {
    *idle = false;
    uint8_t busy = 0;
    uint32_t lock = 0, active = 0;
    uint64_t queued = 0;
    if (!seh_copy(sim + static_cast<uintptr_t>(g_lakes.busy), &busy, sizeof busy) || busy > 1 ||
        !seh_copy(queue + static_cast<uintptr_t>(g_lakes.job_lock), &lock, sizeof lock) ||
        !seh_copy(queue + static_cast<uintptr_t>(g_lakes.job_queued), &queued, sizeof queued) ||
        !seh_copy(queue + static_cast<uintptr_t>(g_lakes.job_active), &active, sizeof active))
        return false;
    if (busy != 0 || lock != 0 || queued != 0 || active != 0) return true;
    std::atomic_thread_fence(std::memory_order_seq_cst);
    if (!seh_copy(queue + static_cast<uintptr_t>(g_lakes.job_active), &active, sizeof active) ||
        !seh_copy(queue + static_cast<uintptr_t>(g_lakes.job_queued), &queued, sizeof queued) ||
        !seh_copy(queue + static_cast<uintptr_t>(g_lakes.job_lock), &lock, sizeof lock) ||
        !seh_copy(sim + static_cast<uintptr_t>(g_lakes.busy), &busy, sizeof busy) || busy > 1)
        return false;
    *idle = (busy == 0 && lock == 0 && queued == 0 && active == 0);
    return true;
}

struct LakeTable {
    WaterArea area{};
    uintptr_t sim = 0, queue = 0, data = 0;
    uint64_t count = 0;
};

template<class Result>
KilnResult lake_status(Result* out, uint32_t status) {
    out->status = status;
    out->ok = status == KILN_QUERY_WATER_LAKE_DONE;
    const char* why = water_lake_reason(status);
    out->reason = KilnStr{why, std::strlen(why)};
    return KILN_OK;
}

template<class Result>
KilnResult lake_fault(Result* out, const char* what) {
    lakes_off(what);
    return lake_status(out, KILN_QUERY_WATER_LAKE_FAULT);
}

// An empty table is success. Any queued/active water worker batch or an interrupted lake calculation is a temporary refusal.
template<class Result, class Visit>
KilnResult with_lakes(KilnOwner owner, Result* out, bool writing, Visit visit) {
    switch (gate_thread()) {
        case Gate::NotTick: return KILN_ERR_WRONG_THREAD;
        case Gate::InsideProgram: return out->reason = KQW_STR(kInsideProgram), KILN_ERR_WRONG_THREAD;
        default: break;
    }
    if (!g_lakes_on.load(std::memory_order_acquire) || kiln_caps_held(g_caps, KQW_STR(kLakesFeature)))
        return KILN_ERR_UNAVAILABLE;
    void* handle = nullptr;
    switch (gate_world(now(), &handle)) {
        case Gate::NotReady: return lake_status(out, KILN_QUERY_WATER_LAKE_NOT_READY);
        case Gate::OtherThread: return out->reason = KQW_STR("OtherThread"), KILN_ERR_WRONG_THREAD;
        case Gate::Faulted: return lake_fault(out, "reading the server water handle faulted");
        default: break;
    }
    if (!frame_charge(owner, 1)) return lake_status(out, KILN_QUERY_WATER_LAKE_BUDGET);
    LakeTable table;
    if (!seh_copy(reinterpret_cast<uintptr_t>(handle), &table.sim, sizeof table.sim))
        return lake_fault(out, "reading the water simulation handle faulted");
    if (!table.sim) return lake_status(out, KILN_QUERY_WATER_LAKE_NOT_READY);
    if (!read_area_sim(table.sim, &table.area)) return lake_fault(out, "reading the water area faulted");
    if (!water_area_ok(table.area)) return lake_status(out, KILN_QUERY_WATER_LAKE_NOT_READY);
    uintptr_t jobs = 0, queue = 0, state = 0;
    if (!seh_copy(table.sim + static_cast<uintptr_t>(g_lakes.sim_jobs), &jobs, sizeof jobs))
        return lake_fault(out, "reading the water job runner faulted");
    if (!jobs) return lake_status(out, KILN_QUERY_WATER_LAKE_NOT_READY);
    if (!valid_sim_ptr(jobs) || !seh_copy(jobs + static_cast<uintptr_t>(g_lakes.jobs_queue), &queue, sizeof queue))
        return lake_fault(out, "reading the water job queue faulted");
    if (!queue) return lake_status(out, KILN_QUERY_WATER_LAKE_NOT_READY);
    if (!valid_sim_ptr(queue)) return lake_fault(out, "reading the water job queue faulted");
    table.queue = queue;
    uint8_t resume = 0;
    bool idle = false;
    if (!water_sim_idle(table.sim, table.queue, &idle) ||
        !seh_copy(table.sim + static_cast<uintptr_t>(g_lakes.resume), &resume, sizeof resume) || resume > 1)
        return lake_fault(out, "reading the water simulation state faulted");
    if (!idle || (writing && resume)) return lake_status(out, KILN_QUERY_WATER_LAKE_BUSY);
    if (!seh_copy(table.sim + static_cast<uintptr_t>(g_lakes.sim_state), &state, sizeof state))
        return lake_fault(out, "reading lake state faulted");
    if (!state) return lake_status(out, KILN_QUERY_WATER_LAKE_NOT_READY);
    if (!valid_sim_ptr(state) ||
        !seh_copy(state + static_cast<uintptr_t>(g_lakes.lakes_data), &table.data, sizeof table.data) ||
        !seh_copy(state + static_cast<uintptr_t>(g_lakes.lakes_count), &table.count, sizeof table.count) ||
        table.count > kMaxSanityLakes || (table.count && (table.data < 0x10000 ||
        table.data > UINTPTR_MAX - table.count * sizeof(uintptr_t) || table.data % alignof(uintptr_t))))
        return lake_fault(out, "reading the water simulation's lake table faulted");
    return visit(table);
}

bool lake_at_index(const LakeTable& table, uint64_t index, uintptr_t& ptr, KilnQueryWaterLake& lake) {
    if (!seh_copy(table.data + index * sizeof(ptr), &ptr, sizeof ptr)) return false;
    bool live = false;
    if (ptr && !read_lake_record(ptr, table.area, &lake, &live)) return false;
    if (!live) ptr = 0;
    return true;
}

}  // namespace

void water_resolve() {
    g_off_why = nullptr;
    g_on.store(false, std::memory_order_release);
    const char* site = nullptr;
    if (!g_api->feature || !g_api->feature(KQW_STR(kWaterFeature))) {
        g_off_why = "the feature did not resolve on this game build";
    } else if (!resolve_update_site(&site)) {
        g_off_why = "a symbol or constant of queries.water is missing";
    } else if (!gf::queries::waterInside::is_resolved()) {
        g_off_why = "a symbol of queries.water is missing";
    }
    if (g_off_why) logf(KILN_LOG_WARN, "queries: %s: water is unavailable", g_off_why);

    g_write_off_why = nullptr;
    g_write_on.store(false, std::memory_order_release);
    g_cell_at = 0;
    if (!g_api->feature || !g_api->feature(KQW_STR(kWriteFeature))) {
        g_write_off_why = "the feature did not resolve on this game build";
    } else if (!resolve_update_site(&site)) {
        g_write_off_why = site;
    } else if (!gf::queries::waterAdd::is_resolved() || !gf::queries::waterRemove::is_resolved() ||
               !gf::queries::waterClearBox::is_resolved() || !gf::queries::waterInArea::is_resolved()) {
        g_write_off_why = "a symbol of queries.water_write is missing";
    } else if (!resolve_area_site(&site)) {
        g_write_off_why = site;
    } else if (!sim_offset("queries/water.add_added", &g_add_added)) {
        g_write_off_why = "a constant of queries.water_write is missing or not an offset";
    } else if (static_cast<uint64_t>(g_add_added) + sizeof(int32_t) > kWaterAddResultBytes) {
        // Add's Result: the error byte first and the units added at add_added, inside the scratch Kiln hands it
        g_write_off_why = "constant queries/water.add_added is not inside Add's result";
    }
    if (g_write_off_why) logf(KILN_LOG_WARN, "queries: %s: water writes are unavailable", g_write_off_why);

    g_lakes = WaterLakeOffsets{};
    g_lakes_off_why = nullptr;
    g_lakes_off_reason = KILN_CAP_REASON_POLICY;
    g_lakes_on.store(false, std::memory_order_release);
    if (!g_api->feature || !g_api->feature(KQW_STR(kLakesFeature))) {
        g_lakes_off_why = "the feature did not resolve on this game build";
        g_lakes_off_reason = KILN_CAP_REASON_SYMBOL_MISSING;
    } else if (!g_api->feature(KQW_STR("qualified/queries.water_lakes"))) {
        g_lakes_off_why = "the lake layout is not qualified on this build";
        g_lakes_off_reason = KILN_CAP_REASON_POLICY;
    } else if (!resolve_update_site(&site)) {
        g_lakes_off_why = site;
        g_lakes_off_reason = KILN_CAP_REASON_SYMBOL_MISSING;
    } else if (!resolve_area_site(&site)) {
        g_lakes_off_why = site;
        g_lakes_off_reason = KILN_CAP_REASON_SYMBOL_MISSING;
    } else {
        struct Capture {
            const char* name;
            int64_t* dst;
        };
        const Capture caps[] = {
            {"queries/water.lake_busy", &g_lakes.busy},
            {"queries/water.lake_resume", &g_lakes.resume},
            {"queries/water.sim_jobs", &g_lakes.sim_jobs},
            {"queries/water.jobs_queue", &g_lakes.jobs_queue},
            {"queries/water.job_lock", &g_lakes.job_lock},
            {"queries/water.job_queued", &g_lakes.job_queued},
            {"queries/water.job_active", &g_lakes.job_active},
            {"queries/water.lake_sim_state", &g_lakes.sim_state},
            {"queries/water.lakes_data", &g_lakes.lakes_data},
            {"queries/water.lakes_count", &g_lakes.lakes_count},
            {"queries/water.lake_max_cell", &g_lakes.max_cell},
            {"queries/water.lake_columns", &g_lakes.columns},
            {"queries/water.lake_extent", &g_lakes.extent},
            {"queries/water.lake_delta", &g_lakes.delta},
            {"queries/water.lake_avg_surface", &g_lakes.avg_surface},
            {"queries/water.lake_max_y", &g_lakes.max_y},
            {"queries/water.lake_min_y", &g_lakes.min_y},
            {"queries/water.lake_id", &g_lakes.id},
            {"queries/water.lake_deleted", &g_lakes.deleted},
            {"queries/water.lake_keep", &g_lakes.keep},
            {"queries/water.lake_keep_height", &g_lakes.keep_height},
            {"queries/water.disp_bits", &g_lakes.disp_bits},
            {"queries/water.disp_cap", &g_lakes.disp_cap},
            {"queries/water.disp_values", &g_lakes.disp_values},
            {"queries/water.disp_stride", &g_lakes.disp_stride},
            {"queries/water.disp_type", &g_lakes.disp_type},
            {"queries/water.disp_volume", &g_lakes.disp_volume},
            {"queries/water.disp_lake", &g_lakes.disp_lake},
            {"queries/water.disp_disabled", &g_lakes.disp_disabled},
        };
        for (const auto& c : caps) {
            if (!sim_offset(c.name, c.dst)) {
                g_lakes_off_why = "a constant of queries.water_lakes is missing or not an offset";
                g_lakes_off_reason = KILN_CAP_REASON_SYMBOL_MISSING;
                break;
            }
        }
        if (!g_lakes_off_why && !water_lake_offsets_ok(g_lakes)) {
            g_lakes_off_why = "a constant of queries.water_lakes is out of range";
            g_lakes_off_reason = KILN_CAP_REASON_SYMBOL_MISSING;
        }
    }
    if (g_lakes_off_why) logf(KILN_LOG_WARN, "queries: %s: water lakes are unavailable", g_lakes_off_why);
}

// on_ready: the update's hook (an observer) goes in when any water feature resolved; until it has run in a world, a
// question is "WorldNotReady" and writes/lakes answer NOT_READY.
void water_ready() {
    if (g_lakes_off_why && g_api->feature && g_api->feature(KQW_STR(kLakesFeature)))
        report(kLakesFeature, KILN_CAP_UNAVAILABLE, g_lakes_off_reason, g_lakes_off_why);
    if (g_off_why && g_write_off_why && g_lakes_off_why) return;
    gf::Subscription after_sub =
        gf::queries::waterServerUpdate::after(g_owner, &on_update_after, 0, 0, "queries/WaterServerUpdate.after");
    gf::Subscription before_sub =
        after_sub ? gf::queries::waterServerUpdate::before(g_owner, &on_update_before, 0, 0, "queries/WaterServerUpdate")
                  : gf::Subscription{};
    if (!after_sub || !before_sub) {
        const KilnResult rc = !after_sub ? after_sub.status() : before_sub.status();
        after_sub.reset();
        const char* why = "the server update's hook did not go in";
        logf(KILN_LOG_ERROR, "queries: queries/WaterServerUpdate: refused (%d); water is unavailable", static_cast<int>(rc));
        if (!g_off_why) report(kWaterFeature, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why), g_off_why = why;
        if (!g_write_off_why) report(kWriteFeature, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why), g_write_off_why = why;
        if (!g_lakes_off_why) report(kLakesFeature, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why), g_lakes_off_why = why;
        return;
    }
    (void)after_sub.detach();
    (void)before_sub.detach();
    if (!g_off_why) {
        g_on.store(true, std::memory_order_release);
        logf(KILN_LOG_INFO, "queries: water on (the server's simulation at +0x%llx; read between its updates, on their thread)",
             static_cast<unsigned long long>(g_sim_offset));
    }
    if (g_write_off_why && g_lakes_off_why) return;
    // the cell's size in metres: the float the game's own area test and ClearBox load (queries/WaterCellSize)
    WaterArea probe{{0, 0, 0}, {1, 1, 1}, 0};
    if (!seh_copy(g_cell_at, &probe.cell, sizeof probe.cell) || !water_area_ok(probe)) {
        const char* why = "the water's cell size (queries/WaterCellSize) is not readable or not a size";
        if (!g_write_off_why) {
            g_write_off_why = why;
            logf(KILN_LOG_ERROR, "queries: %s: water writes are unavailable", why);
            report(kWriteFeature, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
        }
        if (!g_lakes_off_why) {
            g_lakes_off_why = why;
            logf(KILN_LOG_ERROR, "queries: %s: water lakes are unavailable", why);
            report(kLakesFeature, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
        }
        return;
    }
    g_cell = probe.cell;
    if (!g_write_off_why) {
        g_write_on.store(true, std::memory_order_release);
        logf(KILN_LOG_INFO, "queries: water writes on (Add, Remove, ClearBox between the server's updates; cell %.3f m)",
             static_cast<double>(g_cell));
    }
    if (!g_lakes_off_why) {
        g_lakes_on.store(true, std::memory_order_release);
        logf(KILN_LOG_INFO, "queries: water lakes on (sim_state +0x%llx, lakes +0x%llx/+0x%llx, keep +0x%llx/+0x%llx; cell %.3f m)",
             static_cast<unsigned long long>(g_lakes.sim_state), static_cast<unsigned long long>(g_lakes.lakes_data),
             static_cast<unsigned long long>(g_lakes.lakes_count), static_cast<unsigned long long>(g_lakes.keep),
             static_cast<unsigned long long>(g_lakes.keep_height), static_cast<double>(g_cell));
    }
}

void water_world_closed() { g_server.store(nullptr, std::memory_order_release); }

KilnResult KILN_CALL t_water(KilnOwner owner, const KilnQueryWaterRequest* req, KilnQueryWaterResult* out) {
    if (!out || out->size < sizeof(KilnQueryWaterResult)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof(KilnQueryWaterResult));
    out->size = size;
    out->reason = KilnStr{"", 0};
    if (!valid_water_request(req) || !water_coord(req->at.y + req->max_rise)) return KILN_ERR_INVALID_ARGUMENT;
    switch (gate_thread()) {
        case Gate::NotTick: return KILN_ERR_WRONG_THREAD;
        case Gate::InsideProgram: return out->reason = KQW_STR(kInsideProgram), KILN_ERR_WRONG_THREAD;
        default: break;
    }
    if (!g_on.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;
    const Clock c = now();
    void* resource = nullptr;
    switch (gate_world(c, &resource)) {
        case Gate::NotReady: return refuse(out, KQW_STR("WorldNotReady"));
        case Gate::OtherThread: return refuse(out, KQW_STR("OtherThread"));
        case Gate::Faulted: water_off("reading the server's water simulation faulted"); return KILN_ERR_UNAVAILABLE;
        default: break;
    }
    if (!frame_charge(owner, 1)) return refuse(out, KQW_STR("FrameBudget"));
    const int64_t x = water_fixed(req->at.x), z = water_fixed(req->at.z);
    unsigned long code = 0;
    const WaterLevel level = water_level(req->max_rise, [&](double rise) -> int {
        const int64_t position[3] = {x, water_fixed(req->at.y + rise), z};
        const auto res = gf::queries::waterInside::call(g_owner, resource, position);
        if (!res.ok()) {
            code = res.status == KILN_GF_ERR_FAULTED ? 0xC0000005ul : static_cast<unsigned long>(res.status);
            return -1;
        }
        return res.value != 0 ? 1 : 0;
    });
    if (level.fault) {
        char why[96];
        std::snprintf(why, sizeof why, "the game's in-water test faulted (0x%08lx)", code);
        water_off(why);
        return KILN_ERR_UNAVAILABLE;
    }
    out->ok = 1;
    out->wet = level.wet;
    out->surface = level.surface;
    out->depth = level.depth;
    out->probes = level.probes;
    return KILN_OK;
}

KilnResult KILN_CALL t_water_add(KilnOwner owner, const KilnQueryWaterWriteRequest* req, KilnQueryWaterWriteResult* out) {
    if (!begin_write(out) || !valid_water_write(req, true)) return KILN_ERR_INVALID_ARGUMENT;
    void* handle = nullptr;
    if (const KilnResult rc = open_write(owner, out, &handle); rc != KILN_OK || !handle) return rc;
    alignas(16) const int64_t position[3] = {water_fixed(req->at.x), water_fixed(req->at.y), water_fixed(req->at.z)};
    unsigned long code = 0;
    const int inside = in_area(handle, position, &code);
    if (inside < 0) return write_fault(out, owner, "the game's water area test faulted", code);
    if (!inside) return write_status(out, KILN_QUERY_WATER_WRITE_OUTSIDE);
    alignas(16) unsigned char result[kWaterAddResultBytes] = {};
    if (const auto res = gf::queries::waterAdd::call(g_owner, result, handle, position, req->units, static_cast<float>(req->radius),
                                                     (req->flags & KILN_QUERY_WATER_F_SPHERE) ? uint8_t{1} : uint8_t{0});
        !res.ok())
        return write_fault(out, owner, "the game's water Add faulted",
                           res.status == KILN_GF_ERR_FAULTED ? 0xC0000005ul : static_cast<unsigned long>(res.status));
    int32_t added = 0;
    std::memcpy(&added, result + g_add_added, sizeof added);
    const uint32_t status = water_add_status(result[0]);
    if (status == KILN_QUERY_WATER_WRITE_FAULT || added < 0)
        return write_fault(out, owner, "the game's water Add answered what Kiln does not know (error, added)", static_cast<unsigned long>(result[0]));
    out->units = static_cast<uint32_t>(added);
    return write_status(out, status);
}

KilnResult KILN_CALL t_water_remove(KilnOwner owner, const KilnQueryWaterWriteRequest* req, KilnQueryWaterWriteResult* out) {
    if (!begin_write(out) || !valid_water_write(req, false)) return KILN_ERR_INVALID_ARGUMENT;
    void* handle = nullptr;
    if (const KilnResult rc = open_write(owner, out, &handle); rc != KILN_OK || !handle) return rc;
    alignas(16) const int64_t position[3] = {water_fixed(req->at.x), water_fixed(req->at.y), water_fixed(req->at.z)};
    unsigned long code = 0;
    const int inside = in_area(handle, position, &code);
    if (inside < 0) return write_fault(out, owner, "the game's water area test faulted", code);
    if (!inside) return write_status(out, KILN_QUERY_WATER_WRITE_OUTSIDE);
    const auto res = gf::queries::waterRemove::call(g_owner, handle, position, req->units, static_cast<float>(req->radius));
    if (!res.ok())
        return write_fault(out, owner, "the game's water Remove faulted",
                           res.status == KILN_GF_ERR_FAULTED ? 0xC0000005ul : static_cast<unsigned long>(res.status));
    out->units = res.value;
    return write_status(out, KILN_QUERY_WATER_WRITE_DONE);
}

KilnResult KILN_CALL t_water_clear_box(KilnOwner owner, const KilnQueryWaterBoxRequest* req, KilnQueryWaterWriteResult* out) {
    if (!begin_write(out) || !valid_water_box(req)) return KILN_ERR_INVALID_ARGUMENT;
    void* handle = nullptr;
    if (const KilnResult rc = open_write(owner, out, &handle); rc != KILN_OK || !handle) return rc;
    WaterArea area{};
    if (!read_area(handle, &area)) return write_fault(out, owner, "reading the water simulation's area faulted", 0);
    if (!water_area_ok(area)) return write_status(out, KILN_QUERY_WATER_WRITE_NOT_READY);  // no area yet
    WaterClamp clamp{};
    if (!water_clamp_box(area, req->min, req->max, &clamp)) return write_status(out, KILN_QUERY_WATER_WRITE_OUTSIDE);
    if (const auto res = gf::queries::waterClearBox::call(g_owner, handle, clamp.box); !res.ok())
        return write_fault(out, owner, "the game's water ClearBox faulted",
                           res.status == KILN_GF_ERR_FAULTED ? 0xC0000005ul : static_cast<unsigned long>(res.status));
    out->min = clamp.min;
    out->max = clamp.max;
    return write_status(out, KILN_QUERY_WATER_WRITE_DONE);
}

KilnResult KILN_CALL t_water_lakes(KilnOwner owner, KilnQueryWaterLake* out, uint32_t capacity, KilnQueryWaterLakesResult* result) {
    if (!result || result->size < sizeof(KilnQueryWaterLakesResult)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = result->size;
    std::memset(result, 0, sizeof(KilnQueryWaterLakesResult));
    result->size = size;
    result->reason = KilnStr{"", 0};
    if (capacity > 0 && !out) return KILN_ERR_INVALID_ARGUMENT;
    return with_lakes(owner, result, false, [&](const LakeTable& table) {
        uint32_t written = 0, total = 0;
        for (uint64_t i = 0; i < table.count; ++i) {
            uintptr_t ptr = 0;
            KilnQueryWaterLake lake{};
            if (!lake_at_index(table, i, ptr, lake)) return lake_fault(result, "reading a lake record faulted");
            if (!ptr) continue;
            if (written < capacity) out[written++] = lake;
            ++total;
        }
        bool idle = false;
        if (!water_sim_idle(table.sim, table.queue, &idle))
            return lake_fault(result, "rechecking the water simulation state faulted");
        if (!idle) return lake_status(result, KILN_QUERY_WATER_LAKE_BUSY);
        result->written = written;
        result->total = total;
        return lake_status(result, KILN_QUERY_WATER_LAKE_DONE);
    });
}

KilnResult KILN_CALL t_water_lake_set(KilnOwner owner, const KilnQueryWaterLakeSetRequest* req, KilnQueryWaterLakeSetResult* out) {
    if (!out || out->size < sizeof(KilnQueryWaterLakeSetResult)) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    *out = {};
    out->size = size;
    out->reason = KilnStr{"", 0};
    if (!valid_water_lake_set(req)) return KILN_ERR_INVALID_ARGUMENT;
    return with_lakes(owner, out, true, [&](const LakeTable& table) -> KilnResult {
        const bool keep = (req->flags & KILN_QUERY_WATER_LAKE_F_KEEP) != 0;
        uint32_t target = 0;
        if (keep && !water_lake_y_to_units(table.area, req->surface_y, &target)) return KILN_ERR_INVALID_ARGUMENT;
        uintptr_t match = 0;
        for (uint64_t i = 0; i < table.count; ++i) {
            uintptr_t ptr = 0;
            KilnQueryWaterLake lake{};
            if (!lake_at_index(table, i, ptr, lake)) return lake_fault(out, "reading a lake record faulted");
            if (!ptr || lake.id != req->id) continue;
            if (match) return lake_status(out, KILN_QUERY_WATER_LAKE_AMBIGUOUS);
            match = ptr;
        }
        if (!match) return lake_status(out, KILN_QUERY_WATER_LAKE_NOT_FOUND);
        LakeEdit edit;
        try {
            if (keep) {
                uint16_t top = 0, bottom = 0;
                if (!seh_copy(match + g_lakes.max_y, &top, sizeof top) ||
                    !seh_copy(match + g_lakes.min_y, &bottom, sizeof bottom))
                    return lake_fault(out, "reading lake bounds faulted");
                if (target <= static_cast<uint32_t>(bottom) * KILN_QUERY_WATER_UNITS_PER_CELL)
                    return KILN_ERR_INVALID_ARGUMENT;
                const uint16_t next_top = water_lake_raised_max_y(top, target);
                if (static_cast<uint32_t>(next_top) + 1 >= table.area.size[1] ||
                    next_top >= static_cast<uint16_t>(UINT16_MAX - 1u))
                    return KILN_ERR_INVALID_ARGUMENT;
                if (!edit.stage(match + g_lakes.keep_height, target) || !edit.stage(match + g_lakes.delta, uint64_t{0}) ||
                    !edit.stage(match + g_lakes.max_y, next_top)) return lake_fault(out, "preparing a lake height faulted");
            }
            if (!stage_lake_dispensers(edit, table.sim, match, keep, target) ||
                !edit.stage(match + g_lakes.keep, static_cast<uint8_t>(keep)))
                return lake_fault(out, "preparing linked water dispensers faulted");
        } catch (const std::bad_alloc&) {
            return lake_fault(out, "allocating the lake edit failed");
        }
        uint8_t resume = 0;
        bool idle = false;
        if (!water_sim_idle(table.sim, table.queue, &idle) ||
            !seh_copy(table.sim + static_cast<uintptr_t>(g_lakes.resume), &resume, sizeof resume) || resume > 1)
            return lake_fault(out, "rechecking the water simulation state faulted");
        if (!idle || resume != 0) return lake_status(out, KILN_QUERY_WATER_LAKE_BUSY);
        if (!edit.commit()) return lake_fault(out, "applying a lake edit faulted");
        KilnQueryWaterLake updated{};
        bool live = false;
        if (!read_lake_record(match, table.area, &updated, &live) || !live || updated.id != req->id ||
            updated.keep_level != static_cast<uint32_t>(keep) || (keep && updated.keep_height_units != target)) {
            edit.rollback(edit.fields.size());
            return lake_fault(out, "verifying the updated lake faulted");
        }
        out->lake = updated;
        return lake_status(out, KILN_QUERY_WATER_LAKE_DONE);
    });
}

}  // namespace kq

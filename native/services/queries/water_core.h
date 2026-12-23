// SPDX-License-Identifier: MIT
// kiln.queries water without the game (water.cpp asks the game; tests/water_test.cpp runs this on the host): the
// request's checks and the level search over an in-water test. The search is Town Portals 2.0.4's LevelAt (GreeneyeDS /
// Greeneye0, MIT; src/portal_water.cpp): 0.25 m steps up, then eight halvings (four originally). Kiln counts no tests or writes a step
// (since 0.2.0-dev.32.17): the checks here are only what the game's own types and Kiln's own memory need.
#pragma once
#include <cfloat>
#include <cmath>
#include <cstddef>
#include <cstdint>

#include "services/kiln_queries.h"

namespace kq {

constexpr double kWaterStep = 0.25;  // metres a step up (Town Portals 2.0.4)
constexpr int kWaterHalvings = 8;    // the last step halved eight times: 1/1024 m (~1 mm, half a 1/256-cell unit)

// Safety, not a cap: NaN and infinity are refused, and a coordinate must fit the game's 32.32 fixed point (an int64 with
// 32 fraction bits, water_fixed): past 2^31 m the conversion would overflow the int64.
inline bool water_coord(double v) { return std::isfinite(v) && std::fabs(v) < 2147483647.0; }

inline bool valid_water_request(const KilnQueryWaterRequest* r) {
    return r && r->size >= sizeof(KilnQueryWaterRequest) && r->reserved == 0 && water_coord(r->at.x) && water_coord(r->at.y) &&
           water_coord(r->at.z) && std::isfinite(r->max_rise) && r->max_rise >= 0 && water_coord(r->at.y + r->max_rise);
}

inline int64_t water_fixed(double metres) { return static_cast<int64_t>(std::llround(metres * 4294967296.0)); }

struct WaterLevel {
    bool wet = false, surface = false, fault = false;
    double depth = 0;
    uint32_t probes = 0;
};

// `probe(rise)`: whether the point `rise` metres above `at` is under water (1), not (0), or the test faulted (-1).
template <class Probe>
WaterLevel water_level(double max_rise, Probe&& probe) {
    WaterLevel r;
    auto ask = [&](double rise) {
        if (r.probes != UINT32_MAX) ++r.probes; // diagnostic wire count, not a limit on the search
        const int v = probe(rise);
        if (v < 0) r.fault = true;
        return v > 0;
    };
    if (!ask(0) || r.fault) return r;
    r.wet = true;
    if (!(max_rise > 0)) return r;
    double wet = 0, dry = -1;
    while (wet < max_rise) {
        const double next = std::fmin(wet + kWaterStep, max_rise);
        const bool under = ask(next);
        if (r.fault) return r;
        if (!under) {
            dry = next;
            break;
        }
        wet = next;
    }
    if (dry < 0) {
        r.depth = max_rise;  // the water goes on above the reach
        return r;
    }
    for (int i = 0; i < kWaterHalvings; ++i) {
        const double mid = 0.5 * (wet + dry);
        const bool under = ask(mid);
        if (r.fault) return r;
        (under ? wet : dry) = mid;
    }
    r.surface = true;
    r.depth = wet;
    return r;
}

// ---- water writes (since 0.2.0-dev.32.17) ----------------------------------------------------------------------------

// The scratch water_add hands the game's Add for its Result (the error byte first, the units added at sigdb's
// queries/water.add_added): larger than what Add writes on every known build.
constexpr size_t kWaterAddResultBytes = 64;  // kiln-game-value: not a game value: Kiln's own scratch size, checked against sigdb queries/water.add_added at start

// water_add (add) or water_remove: the numbers the game is given. No cap on the radius or the amount (a large one is the
// game's work; its own out-of-memory answer is NO_MEMORY). Safety only: the radius must have a float value (the game
// takes an f32, and converting a double past FLT_MAX to float is undefined), and Add's units must fit the i32 its Result
// reports them in (Kiln reads a negative count there as an answer it does not know). Units at least one, the sphere
// flag Add's only.
inline bool valid_water_write(const KilnQueryWaterWriteRequest* r, bool add) {
    return r && r->size >= sizeof(KilnQueryWaterWriteRequest) && r->reserved == 0 &&
           (r->flags & ~(add ? KILN_QUERY_WATER_F_SPHERE : 0u)) == 0 && water_coord(r->at.x) && water_coord(r->at.y) &&
           water_coord(r->at.z) && std::isfinite(r->radius) && r->radius > 0 && r->radius <= FLT_MAX && r->units >= 1 &&
           (!add || r->units <= static_cast<uint32_t>(INT32_MAX));
}

// No cap on the box's size: water_clamp_box clamps it to the simulation's area before the game sees it. Safety only:
// finite coordinates in the game's range, min <= max.
inline bool valid_water_box(const KilnQueryWaterBoxRequest* r) {
    if (!r || r->size < sizeof(KilnQueryWaterBoxRequest) || r->reserved != 0) return false;
    const double lo[3] = {r->min.x, r->min.y, r->min.z}, hi[3] = {r->max.x, r->max.y, r->max.z};
    for (int i = 0; i < 3; ++i)
        if (!water_coord(lo[i]) || !water_coord(hi[i]) || lo[i] > hi[i]) return false;
    return true;
}

// The simulation's area as the game's own code reads it (InArea, its area test, ClearBox): an origin and a size in cells
// (sigdb queries/water.origin, origin_z, size, size_z) and the cell's size in metres (queries/WaterCellSize). A point is
// inside when 0 <= world + origin * cell < size * cell on each axis.
struct WaterArea {
    int32_t origin[3];
    uint32_t size[3];
    float cell;
};

inline bool water_area_ok(const WaterArea& a) {
    return std::isfinite(a.cell) && a.cell > 0 && a.size[0] > 0 && a.size[1] > 0 && a.size[2] > 0;
}

// What ClearBox is given: {min xyz, 0, max xyz, 0} in world metres, 16-byte aligned (it reads them with movaps), and the
// same box in doubles for the caller.
struct WaterClamp {
    alignas(16) float box[8];
    KilnVec3 min, max;
};

// The box clamped to the area (safety, not a cap: it stays for any box size). ClearBox clamps each side once only (the
// min up to the area's start, the max down to its end) and walks the cells between with an unsigned count, so a box
// wholly past one side would walk about 4 billion columns, out of the area's range: such a box (no overlap with the
// area) is refused here, and so is one that the game's own float sums would still see inverted after the clamp (a
// sliver at an edge). False: the box and the area do not meet.
inline bool water_clamp_box(const WaterArea& a, const KilnVec3& min, const KilnVec3& max, WaterClamp* out) {
    if (!water_area_ok(a)) return false;
    const double lo[3] = {min.x, min.y, min.z}, hi[3] = {max.x, max.y, max.z};
    double cmin[3], cmax[3];
    for (int i = 0; i < 3; ++i) {
        const double start = -static_cast<double>(a.origin[i]) * a.cell;
        const double end = (static_cast<double>(a.size[i]) - a.origin[i]) * a.cell;
        const double l = std::fmax(lo[i], start), h = std::fmin(hi[i], end);
        if (!(l <= h)) return false;
        const float fl = static_cast<float>(l), fh = static_cast<float>(h);
        // the game's sums, one float operation a statement (no fused multiply-add)
        const float offset = static_cast<float>(a.origin[i]) * a.cell;
        float rl = fl;
        rl = rl + offset;
        float rh = fh;
        rh = rh + offset;
        const float span = static_cast<float>(a.size[i]) * a.cell;
        if (rl <= 0.0f) rl = 0.0f;
        if (span <= rh) rh = span;
        if (!(rl <= rh)) return false;
        out->box[i] = fl;
        out->box[4 + i] = fh;
        cmin[i] = fl;
        cmax[i] = fh;
    }
    out->box[3] = out->box[7] = 0.0f;
    out->min = KilnVec3{cmin[0], cmin[1], cmin[2]};
    out->max = KilnVec3{cmax[0], cmax[1], cmax[2]};
    return true;
}

// Add's Result.error (AddCore, decompiled on server 27054986 and wired on four builds): 0 done (added may be 0), 2 out
// of memory, 3 the chunk is not active (the game asked for it) or the simulation is not running. Any other code is no
// answer Kiln knows: FAULT, and writes go off (fail closed). Safety: this mapping is what keeps the game's own
// out-of-memory answer (a very large radius) a status instead of a guess.
inline uint32_t water_add_status(uint8_t error) {
    switch (error) {
        case 0: return KILN_QUERY_WATER_WRITE_DONE;
        case 2: return KILN_QUERY_WATER_WRITE_NO_MEMORY;
        case 3: return KILN_QUERY_WATER_WRITE_NOT_LOADED;
        default: return KILN_QUERY_WATER_WRITE_FAULT;
    }
}

inline const char* water_write_reason(uint32_t status) {
    switch (status) {
        case KILN_QUERY_WATER_WRITE_DONE: return "";
        case KILN_QUERY_WATER_WRITE_OUTSIDE: return "Outside";
        case KILN_QUERY_WATER_WRITE_NOT_LOADED: return "NotLoaded";
        case KILN_QUERY_WATER_WRITE_NO_MEMORY: return "OutOfMemory";
        case KILN_QUERY_WATER_WRITE_NOT_READY: return "WorldNotReady";
        default: return "Faulted";
    }
}

// ---- water lakes (since 0.2.0-dev.33.7; queries.water_lakes) ---------------------------------------------------------

struct WaterLakeOffsets {
    int64_t sim_state = -1;
    int64_t lakes_data = -1, lakes_count = -1;
    int64_t max_cell = -1, columns = -1, extent = -1, delta = -1;
    int64_t avg_surface = -1, max_y = -1, min_y = -1, id = -1;
    int64_t deleted = -1, keep = -1, keep_height = -1;
    int64_t disp_bits = -1, disp_cap = -1, disp_values = -1, disp_stride = -1;
    int64_t disp_type = -1, disp_volume = -1, disp_lake = -1, disp_disabled = -1;
    int64_t busy = -1, resume = -1;
    int64_t sim_jobs = -1, jobs_queue = -1;
    int64_t job_lock = -1, job_queued = -1, job_active = -1;
};

inline bool water_lake_offsets_ok(const WaterLakeOffsets& o) {
    auto in_range = [](int64_t v, int64_t hi) { return v > 0 && v <= hi; };
    auto disjoint = [](int64_t a, int64_t sa, int64_t b, int64_t sb) { return a + sa <= b || b + sb <= a; };
    // The vector is data / count. Lake allocation size is pinned in WaterRegisterLake.
    // Require naturally aligned, distinct fields in their measured order, including the implicit XZ pair at 0,
    // and leave full scalar width headroom inside the 0x100000 pointer-wrap guard.
    const auto aligned = [](int64_t n, int64_t align) { return n % align == 0; };
    constexpr int64_t kSimGuard = 0x100000;  // kiln-game-value: not a game value: pointer-wrap headroom for sim_offset captures
    return in_range(o.sim_state, kSimGuard - 8) && aligned(o.sim_state, 8) &&
           in_range(o.lakes_data, kSimGuard - 16) && aligned(o.lakes_data, 8) && o.lakes_count == o.lakes_data + 8 &&
           in_range(o.busy, kSimGuard - 1) && in_range(o.resume, kSimGuard - 1) && o.busy != o.resume &&
           in_range(o.sim_jobs, kSimGuard - 8) && aligned(o.sim_jobs, 8) && o.sim_jobs != o.sim_state &&
           in_range(o.jobs_queue, kSimGuard - 8) && aligned(o.jobs_queue, 8) &&
           in_range(o.job_lock, kSimGuard - 4) && aligned(o.job_lock, 4) &&
           in_range(o.job_queued, kSimGuard - 8) && aligned(o.job_queued, 8) &&
           in_range(o.job_active, kSimGuard - 4) && aligned(o.job_active, 4) &&
           disjoint(o.job_lock, 4, o.job_queued, 8) && disjoint(o.job_lock, 4, o.job_active, 4) &&
           disjoint(o.job_queued, 8, o.job_active, 4) &&
           in_range(o.disp_bits, kSimGuard - 16) && aligned(o.disp_bits, 8) && o.disp_cap == o.disp_bits + 8 &&
           in_range(o.disp_values, kSimGuard - 8) && aligned(o.disp_values, 8) && o.disp_cap + 8 <= o.disp_values &&
           o.max_cell >= 8 && o.keep_height <= 96 - 4 && o.max_cell <= 96 && o.columns <= 96 &&
           o.extent <= 96 && o.delta <= 96 && o.avg_surface <= 96 && o.max_y <= 96 && o.min_y <= 96 &&
           o.id <= 96 && o.deleted <= 96 && o.keep <= 96 &&
           o.max_cell + 8 <= o.columns && o.columns + 4 <= o.extent && o.extent + 8 <= o.delta &&
           o.delta + 8 <= o.avg_surface && o.avg_surface + 4 <= o.max_y && o.max_y + 2 <= o.min_y &&
           o.min_y + 2 <= o.id && o.id + 2 <= o.deleted && o.deleted < o.keep && o.keep < o.keep_height &&
           aligned(o.max_cell, 4) && aligned(o.columns, 4) && aligned(o.extent, 8) && aligned(o.delta, 8) &&
           aligned(o.avg_surface, 4) && aligned(o.max_y, 2) && aligned(o.min_y, 2) && aligned(o.id, 2) &&
           aligned(o.keep_height, 4) && in_range(o.disp_stride, 0x1000) && aligned(o.disp_stride, 8) &&
           in_range(o.disp_type, o.disp_stride - 1) && in_range(o.disp_volume, o.disp_stride - 4) &&
           in_range(o.disp_lake, o.disp_stride - 8) && in_range(o.disp_disabled, o.disp_stride - 1) &&
           o.disp_type < o.disp_volume && o.disp_volume + 4 <= o.disp_lake && o.disp_lake + 8 <= o.disp_disabled &&
           aligned(o.disp_volume, 4) && aligned(o.disp_lake, 8);
}

inline bool valid_water_lake_set(const KilnQueryWaterLakeSetRequest* r) {
    if (!r || r->size < sizeof(KilnQueryWaterLakeSetRequest) || r->reserved != 0) return false;
    if (r->id == 0 || r->id > UINT16_MAX) return false;
    if ((r->flags & ~KILN_QUERY_WATER_LAKE_F_KEEP) != 0) return false;
    if ((r->flags & KILN_QUERY_WATER_LAKE_F_KEEP) != 0 && !water_coord(r->surface_y)) return false;
    return true;
}

inline double water_lake_units_to_y(const WaterArea& a, uint32_t units) {
    return (static_cast<double>(units) / static_cast<double>(KILN_QUERY_WATER_UNITS_PER_CELL) -
            static_cast<double>(a.origin[1])) *
           static_cast<double>(a.cell);
}

// Convert a world-metre surface height to 1/256-cell simulation units within the live simulation's Y span.
// Bounded by live area.size[1] and uint16_t maxY + 2 safety (WaterLakeCalc passes maxY + 1 to LakeCalcSample, which
// increments that 16-bit coordinate once more).
inline bool water_lake_y_to_units(const WaterArea& a, double surface_y, uint32_t* out_units) {
    if (!out_units || !water_area_ok(a) || !std::isfinite(surface_y)) return false;
    const uint32_t max_cells = a.size[1] < static_cast<uint32_t>(UINT16_MAX) ? a.size[1] : static_cast<uint32_t>(UINT16_MAX - 1u);
    const uint64_t max_units = static_cast<uint64_t>(max_cells) * KILN_QUERY_WATER_UNITS_PER_CELL;
    const double cells = surface_y / static_cast<double>(a.cell) + static_cast<double>(a.origin[1]);
    const double raw = cells * static_cast<double>(KILN_QUERY_WATER_UNITS_PER_CELL);
    if (!std::isfinite(raw) || raw < 0.0 || raw > static_cast<double>(max_units)) return false;
    const int64_t rounded = std::llround(raw);
    if (rounded < 0 || static_cast<uint64_t>(rounded) > max_units) return false;
    *out_units = static_cast<uint32_t>(rounded);
    return true;
}

// Raised maxY ceiling when raising a lake's target height: highest occupied cell (inclusive), staying strictly below
// UINT16_MAX - 1 so WaterLakeCalc's maxY + 1 and LakeCalcSample's 16-bit increment (maxY + 2) never wrap.
inline uint16_t water_lake_raised_max_y(uint16_t current_max_y, uint32_t target_units) {
    const uint64_t top_cell =
        target_units == 0 ? 0u : static_cast<uint64_t>(target_units - 1u) / KILN_QUERY_WATER_UNITS_PER_CELL;
    constexpr uint64_t kMaxSafeTop = static_cast<uint64_t>(UINT16_MAX - 2u);
    const uint16_t clamped = top_cell >= kMaxSafeTop ? static_cast<uint16_t>(kMaxSafeTop) : static_cast<uint16_t>(top_cell);
    return clamped > current_max_y ? clamped : current_max_y;
}

inline void water_lake_fill_bounds(const WaterArea& a, uint32_t min_x, uint32_t min_z, uint32_t max_x, uint32_t max_z,
                                   uint16_t min_y, uint16_t max_y, KilnQueryWaterLake* out) {
    const double c = static_cast<double>(a.cell);
    out->min = KilnVec3{(static_cast<double>(min_x) - a.origin[0]) * c, (static_cast<double>(min_y) - a.origin[1]) * c,
                        (static_cast<double>(min_z) - a.origin[2]) * c};
    out->max = KilnVec3{(static_cast<double>(max_x) - a.origin[0]) * c,
                        (static_cast<double>(static_cast<uint32_t>(max_y) + 1u) - a.origin[1]) * c,
                        (static_cast<double>(max_z) - a.origin[2]) * c};
}

inline const char* water_lake_reason(uint32_t status) {
    switch (status) {
        case KILN_QUERY_WATER_LAKE_DONE: return "";
        case KILN_QUERY_WATER_LAKE_NOT_FOUND: return "NotFound";
        case KILN_QUERY_WATER_LAKE_NOT_READY: return "WorldNotReady";
        case KILN_QUERY_WATER_LAKE_BUDGET: return "FrameBudget";
        case KILN_QUERY_WATER_LAKE_BUSY: return "WaterBusy";
        case KILN_QUERY_WATER_LAKE_AMBIGUOUS: return "AmbiguousLake";
        default: return "Faulted";
    }
}

}  // namespace kq

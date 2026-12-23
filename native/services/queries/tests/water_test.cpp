// SPDX-License-Identifier: MIT
// kiln.queries water's logic on the host (water_core.h): the request's checks, the level search over a fake water
// surface (0.25 m steps and eight halvings) and a fault mid-search.
// Water writes (since 0.2.0-dev.32.17): the requests' checks (no cap on the radius, the units or the box: only what the
// game's types need), the box clamped to the simulation's area checked against the game's own clamp (ClearBox,
// decompiled), and Add's answers mapped.
#include <cfloat>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <initializer_list>
#include <string>

#include "../water_core.h"

static int g_fail = 0;
#define CHECK(c)                                                                  \
    do {                                                                          \
        if (!(c)) {                                                               \
            std::fprintf(stderr, "%s:%d: CHECK(%s)\n", __FILE__, __LINE__, #c);   \
            ++g_fail;                                                             \
        }                                                                         \
    } while (0)

namespace {

KilnQueryWaterRequest req(double y, double rise) {
    KilnQueryWaterRequest r{};
    r.size = sizeof r;
    r.at = KilnVec3{100, y, 200};
    r.max_rise = rise;
    return r;
}

void requests() {
    auto r = req(10, 4);
    CHECK(kq::valid_water_request(&r));
    CHECK(!kq::valid_water_request(nullptr));
    auto b = r;
    b.size = 32;
    CHECK(!kq::valid_water_request(&b));
    b = r, b.reserved = 1;
    CHECK(!kq::valid_water_request(&b));
    b = r, b.max_rise = -0.1;
    CHECK(!kq::valid_water_request(&b));
    b = r, b.max_rise = 32;
    CHECK(kq::valid_water_request(&b));
    b = r, b.max_rise = 3e9;
    CHECK(!kq::valid_water_request(&b));
    b = r, b.max_rise = NAN;
    CHECK(!kq::valid_water_request(&b));
    b = r, b.at.x = INFINITY;
    CHECK(!kq::valid_water_request(&b));
    b = r, b.at.z = -3e9;
    CHECK(!kq::valid_water_request(&b));
    b = r, b.max_rise = 0;
    CHECK(kq::valid_water_request(&b));
    CHECK(kq::water_fixed(1.5) == (int64_t(3) << 31) && kq::water_fixed(-2.0) == -(int64_t(2) << 32));
}

// The surface `s` metres above `at`: a rise under it is wet.
auto surface(double s, int* calls = nullptr) {
    return [s, calls](double rise) -> int {
        if (calls) ++*calls;
        return rise < s ? 1 : 0;
    };
}

// The most in-water tests one search can take: `at`, the steps up to max_rise, the halvings. (The result's `probes`; no
// longer a budget's admission since 0.2.0-dev.32.17.)
uint32_t worst_probes(double max_rise) {
    if (!(max_rise > 0)) return 1;
    return 1 + static_cast<uint32_t>(std::ceil(max_rise / kq::kWaterStep)) + kq::kWaterHalvings;
}

void levels() {
    CHECK(worst_probes(0) == 1 && worst_probes(1) == 1 + 4 + kq::kWaterHalvings &&
          worst_probes(KILN_QUERY_WATER_MAX_RISE) == 1 + 64 + kq::kWaterHalvings);
    // dry at `at`
    auto l = kq::water_level(4, surface(-1));
    CHECK(!l.wet && !l.surface && l.depth == 0 && l.probes == 1 && !l.fault);
    // wet, no rise asked: one test
    l = kq::water_level(0, surface(2));
    CHECK(l.wet && !l.surface && l.depth == 0 && l.probes == 1);
    // a surface 1.3 m up: steps to 1.25 wet, 1.5 dry, then eight halvings of [1.25, 1.5]
    l = kq::water_level(4, surface(1.3));
    CHECK(l.wet && l.surface && !l.fault);
    CHECK(l.depth <= 1.3 && 1.3 - l.depth < 0.25 / (1 << kq::kWaterHalvings) + 1e-9);
    CHECK(l.probes == 1 + 6 + kq::kWaterHalvings);
    // deeper than the reach: depth = max_rise, no surface
    l = kq::water_level(2, surface(10));
    CHECK(l.wet && !l.surface && l.depth == 2 && l.probes == 1 + 8);
    // a reach that is no whole number of steps: the last step stops at max_rise
    l = kq::water_level(0.6, surface(0.55));
    CHECK(l.wet && l.surface && l.depth <= 0.55 && 0.55 - l.depth < 0.1 / (1 << kq::kWaterHalvings) + 1e-9);
    CHECK(l.probes <= worst_probes(0.6));
    // the worst case is what worst_probes says
    for (double s : {0.01, 0.24, 0.26, 3.33, 15.99, 16.0, 40.0}) {
        int calls = 0;
        l = kq::water_level(KILN_QUERY_WATER_MAX_RISE, surface(s, &calls));
        CHECK(int(l.probes) == calls && l.probes <= worst_probes(KILN_QUERY_WATER_MAX_RISE));
    }
    // a fault: the search stops at once
    int n = 0;
    l = kq::water_level(4, [&](double) { return ++n == 3 ? -1 : 1; });
    CHECK(l.fault && l.probes == 3);
    l = kq::water_level(4, [](double) { return -1; });
    CHECK(l.fault && !l.wet && l.probes == 1);
}

// Mirrors the game's queries/WaterInside (server 27410843 0x8c8f40 / 0x8b90f0): 32.32 fixed-point world coordinate
// shifted by origin_y * 0.5 m, converted to float32 metres relative to the simulation area, cell_y = floor(rel_y * 2),
// and strict compare (cell_units / 256.0f) * 0.5f > rel_y - cell_y * 0.5f.
template <class CellUnits>
int game_water_inside(int32_t origin_y, double world_y, CellUnits&& cell_units) {
    const int64_t pos_y = kq::water_fixed(world_y);
    const int64_t orig_y = static_cast<int64_t>(static_cast<float>(origin_y) * 0.5f * 4294967296.0f);
    const float rel_y = static_cast<float>(pos_y + orig_y) * (1.0f / 4294967296.0f);
    if (!(rel_y >= 0.0f)) return 0;
    const int32_t cell_y = static_cast<int32_t>(rel_y * 2.0f);
    const uint32_t units = cell_units(cell_y);
    const float water_h = (static_cast<float>(units) * (1.0f / 256.0f)) * 0.5f;
    const float offset = rel_y - static_cast<float>(cell_y) * 0.5f;
    return water_h > offset ? 1 : 0;
}

template <class CellUnits>
int sample_cell_units(int32_t origin_y, int32_t cell_y, CellUnits&& cell_units, uint32_t* probes = nullptr) {
    constexpr double kCell = 0.5;
    constexpr double kUnit = kCell / KILN_QUERY_WATER_UNITS_PER_CELL;
    const double base_y = static_cast<double>(cell_y - origin_y) * kCell;
    const auto level = kq::water_level(kCell - kUnit, [&](double rise) {
        return game_water_inside(origin_y, base_y + 0.5 * kUnit + rise, cell_units);
    });
    if (probes) *probes = level.probes;
    if (!level.wet) return 0;
    if (!level.surface) return static_cast<int>(KILN_QUERY_WATER_UNITS_PER_CELL);
    const long rounded = std::lround(level.depth / kUnit + 0.75);
    return rounded < 1 ? 1 : (rounded > 256 ? 256 : static_cast<int>(rounded));
}

void cell_round_trip() {
    // Every unit count 0..256 in a single cell reads back exact across negative, low, and high world coordinates
    // (including cell_y = 1733 / 2047 where rel_y float32 ULP is 1/16 of a unit).
    const int32_t origins[] = {0, 300, -20};
    const int32_t heights[] = {0, 100, 1024, 1733, 2047};
    for (int32_t origin_y : origins) {
        for (int32_t cell_y : heights) {
            for (int u = 0; u <= 256; ++u) {
                uint32_t probes = 0;
                const int got = sample_cell_units(
                    origin_y, cell_y, [&](int32_t cy) -> uint32_t { return cy == cell_y ? static_cast<uint32_t>(u) : 0u; },
                    &probes);
                CHECK(got == u);
                if (u == 0) CHECK(probes == 1);
                if (u == 256) CHECK(probes == 3);
            }
        }
    }

    // Stacked cells: full lower cell(s) under every possible top amount 0..256, and non-full falling layers under wet
    // cells above (never bleeding across cell boundaries).
    for (int u = 0; u <= 256; ++u) {
        auto two = [&](int32_t cy) -> uint32_t {
            if (cy == 1733) return 256u;
            if (cy == 1734) return static_cast<uint32_t>(u);
            return 0u;
        };
        CHECK(sample_cell_units(0, 1733, two) == 256);
        CHECK(sample_cell_units(0, 1734, two) == u);
    }
    auto falling = [](int32_t cy) -> uint32_t {
        if (cy == 1733) return 200u;
        if (cy == 1734) return 40u;
        if (cy == 1735) return 10u;
        return 0u;
    };
    CHECK(sample_cell_units(0, 1733, falling) == 200);
    CHECK(sample_cell_units(0, 1734, falling) == 40);
    CHECK(sample_cell_units(0, 1735, falling) == 10);

    // Ten rounds of reading and pouring back what was read never drift for 1..256 (single or stacked).
    for (int u = 1; u <= 256; ++u) {
        int cur = u;
        for (int round = 0; round < 10; ++round)
            cur = sample_cell_units(0, 1733, [&](int32_t cy) -> uint32_t { return cy == 1733 ? static_cast<uint32_t>(cur) : 0u; });
        CHECK(cur == u);
        int top = u;
        for (int round = 0; round < 10; ++round) {
            auto stacked = [&](int32_t cy) -> uint32_t {
                if (cy == 1733) return 256u;
                if (cy == 1734) return static_cast<uint32_t>(top);
                return 0u;
            };
            CHECK(sample_cell_units(0, 1733, stacked) == 256);
            top = sample_cell_units(0, 1734, stacked);
        }
        CHECK(top == u);
    }
}

// ---- water writes (since 0.2.0-dev.32.17) ----------------------------------------------------------------------------

KilnQueryWaterWriteRequest wreq(double radius, uint32_t units, uint32_t flags = 0) {
    KilnQueryWaterWriteRequest r{};
    r.size = sizeof r;
    r.flags = flags;
    r.at = KilnVec3{100, 20, 200};
    r.radius = radius;
    r.units = units;
    return r;
}

void write_requests() {
    static_assert(sizeof(KilnQueryWaterWriteRequest) == 48 && sizeof(KilnQueryWaterBoxRequest) == 56 &&
                  sizeof(KilnQueryWaterWriteResult) == 80);
    auto r = wreq(0.25, 256);
    CHECK(kq::valid_water_write(&r, true) && kq::valid_water_write(&r, false));
    CHECK(!kq::valid_water_write(nullptr, true));
    auto b = r;
    b.size = 40;
    CHECK(!kq::valid_water_write(&b, true));
    b = r, b.reserved = 1;
    CHECK(!kq::valid_water_write(&b, true));
    // the radius: above 0, no cap (the old 8 m one is gone: a large radius is the game's work); only a float value
    for (double big : {8.001, 64.0, 1000.0, 1e6, static_cast<double>(FLT_MAX)}) {
        b = r, b.radius = big;
        CHECK(kq::valid_water_write(&b, true) && kq::valid_water_write(&b, false));
    }
    b = r, b.radius = static_cast<double>(FLT_MAX) * 2;  // no float value: converting it to the game's f32 is undefined
    CHECK(!kq::valid_water_write(&b, true) && !kq::valid_water_write(&b, false));
    b = r, b.radius = INFINITY;
    CHECK(!kq::valid_water_write(&b, true));
    b = r, b.radius = 0;
    CHECK(!kq::valid_water_write(&b, true));
    b = r, b.radius = -1;
    CHECK(!kq::valid_water_write(&b, false));
    b = r, b.radius = NAN;
    CHECK(!kq::valid_water_write(&b, true));
    // the units: at least 1, no cap (the old 262,144 one is gone); Add's fit the i32 the game reports them in
    b = r, b.units = 0;
    CHECK(!kq::valid_water_write(&b, true));
    b = r, b.units = 262145;
    CHECK(kq::valid_water_write(&b, true) && kq::valid_water_write(&b, false));
    b = r, b.units = static_cast<uint32_t>(INT32_MAX);
    CHECK(kq::valid_water_write(&b, true) && kq::valid_water_write(&b, false));
    b = r, b.units = static_cast<uint32_t>(INT32_MAX) + 1u;
    CHECK(!kq::valid_water_write(&b, true) && kq::valid_water_write(&b, false));
    b = r, b.units = UINT32_MAX;
    CHECK(kq::valid_water_write(&b, false));
    // the sphere flag is Add's only; no other flag
    b = r, b.flags = KILN_QUERY_WATER_F_SPHERE;
    CHECK(kq::valid_water_write(&b, true) && !kq::valid_water_write(&b, false));
    b = r, b.flags = 2;
    CHECK(!kq::valid_water_write(&b, true));
    // the point
    b = r, b.at.y = INFINITY;
    CHECK(!kq::valid_water_write(&b, true));
    b = r, b.at.x = 3e9;
    CHECK(!kq::valid_water_write(&b, true));
}

KilnQueryWaterBoxRequest breq(KilnVec3 min, KilnVec3 max) {
    KilnQueryWaterBoxRequest r{};
    r.size = sizeof r;
    r.min = min;
    r.max = max;
    return r;
}

void box_requests() {
    auto r = breq({0, 0, 0}, {10, 30, 10});
    CHECK(kq::valid_water_box(&r));
    CHECK(!kq::valid_water_box(nullptr));
    auto b = r;
    b.size = 48;
    CHECK(!kq::valid_water_box(&b));
    b = r, b.reserved = 2;
    CHECK(!kq::valid_water_box(&b));
    b = breq({5, 0, 0}, {4, 1, 1});  // min above max
    CHECK(!kq::valid_water_box(&b));
    b = breq({0, 5, 0}, {1, 4, 1});
    CHECK(!kq::valid_water_box(&b));
    b = breq({0, 0, 5}, {1, 1, 4});
    CHECK(!kq::valid_water_box(&b));
    b = breq({1, 1, 1}, {1, 1, 1});  // a point is a box
    CHECK(kq::valid_water_box(&b));
    // any size (the old 128 m cap on X and Z is gone): the clamp to the area keeps the game's walk inside it
    b = breq({0, -5000, 0}, {128.5, 5000, 1});
    CHECK(kq::valid_water_box(&b));
    b = breq({0, 0, 0}, {1, 1, 128.5});
    CHECK(kq::valid_water_box(&b));
    b = breq({-2e9, -2e9, -2e9}, {2e9, 2e9, 2e9});  // the whole coordinate range
    CHECK(kq::valid_water_box(&b));
    b = breq({0, NAN, 0}, {1, 1, 1});
    CHECK(!kq::valid_water_box(&b));
    b = breq({0, 0, 0}, {1, 1, INFINITY});
    CHECK(!kq::valid_water_box(&b));
}

// The game's ClearBox (server 27054986 0x8f1a20 and its core 0x8f10e0, decompiled): the box made relative to the area
// in floats, each side clamped once (min up to 0, max down to size * cell), then cells floor(min / cell) up to
// ceil(max / cell) walked with an unsigned count. False when the clamped box is inverted or a count would wrap.
bool game_walk_ok(const kq::WaterArea& a, const float box[8]) {
    for (int i = 0; i < 3; ++i) {
        const float o = static_cast<float>(a.origin[i]) * a.cell;
        float lo = box[i];
        lo = lo + o;
        float hi = box[4 + i];
        hi = hi + o;
        const float s = static_cast<float>(a.size[i]) * a.cell;
        if (lo <= 0.0f) lo = 0.0f;
        if (s <= hi) hi = s;
        if (lo > hi) return false;  // the clamped box inverted: what the count is made from
        const double first = std::floor(static_cast<double>(lo) / a.cell), last = std::ceil(static_cast<double>(hi) / a.cell);
        if (last < first) return false;
    }
    return true;
}

void clamps() {
    // origin (40, -20, 60) cells, size (200, 100, 300) cells of 0.5 m: world x -20..80, y 10..60, z -30..120
    const kq::WaterArea a{{40, -20, 60}, {200, 100, 300}, 0.5f};
    CHECK(kq::water_area_ok(a));
    kq::WaterClamp c{};
    // inside: unchanged
    CHECK(kq::water_clamp_box(a, {0, 20, 0}, {10, 30, 10}, &c));
    CHECK(c.min.x == 0 && c.min.y == 20 && c.min.z == 0 && c.max.x == 10 && c.max.y == 30 && c.max.z == 10);
    CHECK(c.box[0] == 0 && c.box[1] == 20 && c.box[2] == 0 && c.box[3] == 0 && c.box[4] == 10 && c.box[5] == 30 &&
          c.box[6] == 10 && c.box[7] == 0);
    CHECK((reinterpret_cast<uintptr_t>(c.box) & 15) == 0);  // ClearBox reads it with movaps
    // across every side: clamped to the area
    CHECK(kq::water_clamp_box(a, {-50, 0, -40}, {10, 70, 130}, &c));
    CHECK(c.min.x == -20 && c.min.y == 10 && c.min.z == -30 && c.max.x == 10 && c.max.y == 60 && c.max.z == 120);
    CHECK(game_walk_ok(a, c.box));
    // wholly past one side: outside (the game's own clamp would wrap its count here)
    CHECK(!kq::water_clamp_box(a, {90, 20, 0}, {100, 30, 10}, &c));
    CHECK(!kq::water_clamp_box(a, {0, 20, -100}, {10, 30, -40}, &c));
    CHECK(!kq::water_clamp_box(a, {0, 61, 0}, {10, 70, 10}, &c));
    CHECK(!kq::water_clamp_box(a, {0, -5, 0}, {10, 9.5, 10}, &c));
    // touching the far side: a box of no width there, still no wrap
    CHECK(kq::water_clamp_box(a, {80, 20, 0}, {90, 30, 10}, &c));
    CHECK(c.min.x == 80 && c.max.x == 80 && game_walk_ok(a, c.box));
    // far coordinates
    CHECK(kq::water_clamp_box(a, {-1e9, -1e9, -1e9}, {1e9, 1e9, 1e9}, &c));
    CHECK(c.min.x == -20 && c.max.z == 120 && game_walk_ok(a, c.box));
    // a sweep of boxes near every edge, in a large area where floats round: whatever the clamp accepts, the game walks
    // with a count that does not wrap
    const kq::WaterArea big{{-10239, 300, 20479}, {20480, 2048, 20480}, 0.5f};
    CHECK(kq::water_area_ok(big));
    int accepted = 0, refused = 0;
    for (int i = 0; i < 3; ++i)
        for (double edge : {-big.origin[i] * 0.5, (big.size[i] - big.origin[i]) * 0.5})
            for (double d = -0.75; d <= 0.75; d += 0.0625)
                for (double w : {0.0, 0.0001, 0.3, 2.0}) {
                    KilnVec3 lo{10, 300, -5000}, hi{11, 301, -4999};
                    (&lo.x)[i] = edge + d;
                    (&hi.x)[i] = edge + d + w;
                    if (kq::water_clamp_box(big, lo, hi, &c)) {
                        ++accepted;
                        CHECK(game_walk_ok(big, c.box));
                        CHECK(c.min.x <= c.max.x && c.min.y <= c.max.y && c.min.z <= c.max.z);
                    } else {
                        ++refused;
                    }
                }
    CHECK(accepted > 0 && refused > 0);
    // a cell size whose products round (no build has one; the guard holds for any): slivers a hair inside an edge,
    // where the game's float sums can put the clamped min past the max
    int slivers = 0;
    for (float cell : {0.3f, 0.1f, 0.7f, 0.33f})
        for (int32_t o : {-10239, 12345, 20479, -77})
            for (uint32_t size : {20480u, 1000u, 7777u}) {
                const kq::WaterArea odd{{o, o, o}, {size, size, size}, cell};
                const double start = -static_cast<double>(o) * cell, end = (static_cast<double>(size) - o) * cell;
                for (double edge : {start, end})
                    for (double d = -0.01; d <= 0.01; d += 0.00037)
                        if (kq::water_clamp_box(odd, {edge + d, start + 1, start + 1}, {edge + d + 1e-6, start + 2, start + 2}, &c)) {
                            ++slivers;
                            CHECK(game_walk_ok(odd, c.box));
                        }
            }
    CHECK(slivers > 0);
    // an area that cannot be one: off
    CHECK(!kq::water_area_ok({{0, 0, 0}, {0, 10, 10}, 0.5f}));
    CHECK(!kq::water_area_ok({{0, 0, 0}, {10, 10, 10}, 0.0f}));
    CHECK(!kq::water_area_ok({{0, 0, 0}, {10, 10, 10}, NAN}));
    CHECK(!kq::water_area_ok({{0, 0, 0}, {10, 10, 10}, -0.5f}));
}

void add_answers() {
    CHECK(kq::water_add_status(0) == KILN_QUERY_WATER_WRITE_DONE);
    CHECK(kq::water_add_status(2) == KILN_QUERY_WATER_WRITE_NO_MEMORY);
    CHECK(kq::water_add_status(3) == KILN_QUERY_WATER_WRITE_NOT_LOADED);
    // a code the game did not answer on any known build: a fault (writes go off), never a guess
    CHECK(kq::water_add_status(1) == KILN_QUERY_WATER_WRITE_FAULT);
    CHECK(kq::water_add_status(4) == KILN_QUERY_WATER_WRITE_FAULT);
    CHECK(kq::water_add_status(255) == KILN_QUERY_WATER_WRITE_FAULT);
    CHECK(kq::water_write_reason(KILN_QUERY_WATER_WRITE_DONE)[0] == 0);
    CHECK(std::string(kq::water_write_reason(KILN_QUERY_WATER_WRITE_OUTSIDE)) == "Outside");
    CHECK(std::string(kq::water_write_reason(KILN_QUERY_WATER_WRITE_NOT_LOADED)) == "NotLoaded");
    CHECK(std::string(kq::water_write_reason(KILN_QUERY_WATER_WRITE_NO_MEMORY)) == "OutOfMemory");
    CHECK(std::string(kq::water_write_reason(KILN_QUERY_WATER_WRITE_NOT_READY)) == "WorldNotReady");
    // BUDGET (5) is reserved and never answered: no reason string of its own
    CHECK(std::string(kq::water_write_reason(KILN_QUERY_WATER_WRITE_BUDGET)) == "Faulted");
    CHECK(std::string(kq::water_write_reason(KILN_QUERY_WATER_WRITE_FAULT)) == "Faulted");
}

void lakes() {
    static_assert(sizeof(KilnQueryWaterLake) == 88 && sizeof(KilnQueryWaterLakesResult) == 40 &&
                  sizeof(KilnQueryWaterLakeSetRequest) == 24 && sizeof(KilnQueryWaterLakeSetResult) == 120);
    kq::WaterLakeOffsets ok{0x40, 0x1460, 0x1468, 0x08, 0x10, 0x18, 0x20, 0x34, 0x38, 0x3a, 0x3c, 0x3f, 0x40, 0x44,
                            0x618, 0x620, 0x640, 0x38, 0x10, 0x14, 0x28, 0x30, 0x650, 0x651,
                            0x08, 0x08, 0x148, 0x1a0, 0x1c0};
    CHECK(kq::water_lake_offsets_ok(ok));
    auto bad_off = ok;
    bad_off.disp_stride = 0x30;  // smaller than minimum dispenser entry
    CHECK(!kq::water_lake_offsets_ok(bad_off));
    bad_off = ok;
    bad_off.disp_lake = 0x34;  // 8-byte pointer past stride
    CHECK(!kq::water_lake_offsets_ok(bad_off));
    bad_off = ok;
    bad_off.keep_height = 0;
    CHECK(!kq::water_lake_offsets_ok(bad_off));

    bad_off = ok, bad_off.keep_height = 0x60; // outside the allocation
    CHECK(!kq::water_lake_offsets_ok(bad_off));
    bad_off = ok, bad_off.keep_height = bad_off.avg_surface; // overlapping captures
    CHECK(!kq::water_lake_offsets_ok(bad_off));
    bad_off = ok, bad_off.disp_disabled = bad_off.disp_type;
    CHECK(!kq::water_lake_offsets_ok(bad_off));
    // Red-to-green regressions: 8-byte extent alignment, pointer-wrap headroom, and job-queue offset validation
    bad_off = ok, bad_off.extent = 0x14;
    CHECK(!kq::water_lake_offsets_ok(bad_off));
    bad_off = ok, bad_off.disp_values = 0xffff8;  // sim + offset + 8 == 0x100000 (allowed)
    CHECK(kq::water_lake_offsets_ok(bad_off));
    bad_off = ok, bad_off.disp_values = 0xffffc;  // not 8-byte aligned and past 0x100000 - 8
    CHECK(!kq::water_lake_offsets_ok(bad_off));
    bad_off = ok, bad_off.lakes_data = 0xffff8, bad_off.lakes_count = 0x100000;  // past 0x100000 - 8 guard
    CHECK(!kq::water_lake_offsets_ok(bad_off));
    bad_off = ok, bad_off.job_queued = 0x1a4;  // not 8-byte aligned
    CHECK(!kq::water_lake_offsets_ok(bad_off));
    bad_off = ok, bad_off.job_active = ok.job_lock;  // overlaps job_lock
    CHECK(!kq::water_lake_offsets_ok(bad_off));
    bad_off = ok, bad_off.job_lock = 0xffffe;  // misaligned and past 0x100000 - 4
    CHECK(!kq::water_lake_offsets_ok(bad_off));
    bad_off = ok, bad_off.sim_jobs = ok.sim_state;  // collides with sim_state
    CHECK(!kq::water_lake_offsets_ok(bad_off));

    KilnQueryWaterLakeSetRequest req{};
    req.size = sizeof req;
    req.id = 7;
    req.flags = KILN_QUERY_WATER_LAKE_F_KEEP;
    req.surface_y = 25.25;
    CHECK(kq::valid_water_lake_set(&req));
    CHECK(!kq::valid_water_lake_set(nullptr));
    auto br = req;
    br.size = 16;
    CHECK(!kq::valid_water_lake_set(&br));
    br = req, br.reserved = 1;
    CHECK(!kq::valid_water_lake_set(&br));
    br = req, br.id = 0;
    CHECK(!kq::valid_water_lake_set(&br));
    br = req, br.id = 65536;  // game stores u16 lakeId
    CHECK(!kq::valid_water_lake_set(&br));
    br = req, br.flags = 2;
    CHECK(!kq::valid_water_lake_set(&br));
    br = req, br.surface_y = NAN;
    CHECK(!kq::valid_water_lake_set(&br));
    br = req, br.flags = 0, br.surface_y = NAN;  // release ignores surface_y
    CHECK(kq::valid_water_lake_set(&br));

    // Area: origin (40, -20, 60), size (200, 100, 300), cell 0.5 m -> world X [-20, 80), Y [10, 60), Z [-30, 120)
    const kq::WaterArea a{{40, -20, 60}, {200, 100, 300}, 0.5f};
    uint32_t units = 0;
    CHECK(kq::water_lake_y_to_units(a, 10.0, &units) && units == 0);
    CHECK(kq::water_lake_units_to_y(a, 0) == 10.0);
    CHECK(kq::water_lake_y_to_units(a, 25.25, &units) && units == static_cast<uint32_t>((25.25 / 0.5 - 20.0) * 256.0));
    CHECK(std::fabs(kq::water_lake_units_to_y(a, units) - 25.25) < 1e-9);
    CHECK(kq::water_lake_y_to_units(a, 60.0, &units) && units == 100u * 256u);  // top of cell 99
    CHECK(!kq::water_lake_y_to_units(a, 9.99, &units));   // below simulation Y floor
    CHECK(!kq::water_lake_y_to_units(a, 60.01, &units));  // above simulation Y ceiling
    CHECK(!kq::water_lake_y_to_units(a, NAN, &units));
    CHECK(!kq::water_lake_y_to_units(a, 25.0, nullptr));

    // maxY raising: highest occupied cell (inclusive), never lowering, never reaching UINT16_MAX
    CHECK(kq::water_lake_raised_max_y(10, 0) == 10);
    CHECK(kq::water_lake_raised_max_y(10, 256 * 11) == 10);      // top of cell 10 -> stays 10
    CHECK(kq::water_lake_raised_max_y(10, 256 * 11 + 1) == 11);  // enters cell 11 -> rises to 11
    CHECK(kq::water_lake_raised_max_y(20, 256 * 5) == 20);       // lowering keeps existing maxY
    CHECK(kq::water_lake_raised_max_y(10, 100u * 256u) == 99);   // top of grid stays inside [0, size[1])
    // LakeCalcSample increments (maxY + 1) in 16-bit (maxY + 2 <= UINT16_MAX) -> maxY ceiling is UINT16_MAX - 2
    CHECK(kq::water_lake_raised_max_y(10, UINT32_MAX) == UINT16_MAX - 2u);

    KilnQueryWaterLake rec{};
    kq::water_lake_fill_bounds(a, 50, 70, 60, 80, 10, 15, &rec);
    // X: (50-40)*0.5=5 .. (60-40)*0.5=10, Y: (10+20)*0.5=15 .. (16+20)*0.5=18, Z: (70-60)*0.5=5 .. (80-60)*0.5=10
    CHECK(rec.min.x == 5.0 && rec.min.y == 15.0 && rec.min.z == 5.0);
    CHECK(rec.max.x == 10.0 && rec.max.y == 18.0 && rec.max.z == 10.0);

    CHECK(kq::water_lake_reason(KILN_QUERY_WATER_LAKE_DONE)[0] == 0);
    CHECK(std::string(kq::water_lake_reason(KILN_QUERY_WATER_LAKE_NOT_FOUND)) == "NotFound");
    CHECK(std::string(kq::water_lake_reason(KILN_QUERY_WATER_LAKE_NOT_READY)) == "WorldNotReady");
    CHECK(std::string(kq::water_lake_reason(KILN_QUERY_WATER_LAKE_BUDGET)) == "FrameBudget");
    CHECK(std::string(kq::water_lake_reason(KILN_QUERY_WATER_LAKE_FAULT)) == "Faulted");
}

}  // namespace

int main() {
    requests();
    levels();
    cell_round_trip();
    write_requests();
    box_requests();
    clamps();
    add_answers();
    lakes();
    if (g_fail) {
        std::fprintf(stderr, "water_test: %d failed\n", g_fail);
        return 1;
    }
    std::printf("water_test: ok\n");
    return 0;
}

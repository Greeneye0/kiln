// SPDX-License-Identifier: MIT
// Host tests of kiln.queries (run.sh). Each CHECK names what it proves; a failure prints the line and exits 1.
#include <array>
#include <cstdio>
#include <cstdlib>
#include <map>
#include <string>
#include <vector>

#include "../queries.cpp"
#include "services/game_functions_core.h"

// Both production service translation units are linked; only the game-memory and game-call leaves are fake.
#include "../path_core.h"
#include "../water_core.h"

static int g_checks = 0;
#define CHECK(x)                                                              \
    do {                                                                      \
        ++g_checks;                                                           \
        if (!(x)) {                                                           \
            std::fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #x); \
            std::exit(1);                                                     \
        }                                                                     \
    } while (0)

using namespace kq;

// ---- fake game memory for the grid reader ----
static std::map<uintptr_t, std::vector<unsigned char>> g_mem;
static int g_reads = 0;
static uintptr_t g_fault_at = 0;
static bool fake_read(uintptr_t a, void* out, size_t n) {
    ++g_reads;
    if (a == g_fault_at) return false;
    for (auto& [base, bytes] : g_mem)
        if (a >= base && a + n <= base + bytes.size()) {
            std::memcpy(out, bytes.data() + (a - base), n);
            return true;
        }
    return false;
}
static uintptr_t g_write_fault_at = 0;
static bool fake_write(uintptr_t a, const void* in, size_t n) {
    if (a == g_write_fault_at) return false;
    for (auto& [base, bytes] : g_mem)
        if (a >= base && a + n <= base + bytes.size()) {
            std::memcpy(bytes.data() + (a - base), in, n);
            return true;
        }
    return false;
}
template <class T> static void poke(uintptr_t base, size_t off, T v) { std::memcpy(g_mem[base].data() + off, &v, sizeof v); }

static const GridLayout kLayout{0x1bf8, 0x1c00, 0x3870, 0x70, 0x10, 0x14, 0x18};
static const uintptr_t kGrid = 0x100000, kRealms = 0x200000, kRayGrid = 0x400000;

// the water's cell size, a float in the exe's read-only data (sigdb queries/WaterCellSize; since 0.2.0-dev.32.17)
static const uintptr_t kCell = 0xb00000;
static float cell_value = 0.5f;
static bool cell_present = true;

static void world(uint64_t realm_count, float ox, float oy, float oz, uint32_t shift, uint32_t ch, uint32_t cv) {
    g_mem.clear();
    if (cell_present) {
        g_mem[kCell].resize(sizeof cell_value);
        std::memcpy(g_mem[kCell].data(), &cell_value, sizeof cell_value);
    }
    g_mem[kGrid].assign(0x2000, 0);
    g_mem[kRealms].assign(0x3870 * 3, 0);
    g_mem[kRayGrid].assign(0x100, 0);
    poke<uintptr_t>(kGrid, 0x1bf8, kRealms);
    poke<uint64_t>(kGrid, 0x1c00, realm_count);
    poke<uintptr_t>(kRealms, 0, kRayGrid);
    poke<float>(kRayGrid, 0x70, ox);
    poke<float>(kRayGrid, 0x74, oy);
    poke<float>(kRayGrid, 0x78, oz);
    poke<uint32_t>(kRayGrid, 0x10, shift);
    poke<uint32_t>(kRayGrid, 0x14, ch);
    poke<uint32_t>(kRayGrid, 0x18, cv);
}

static void test_grid() {
    RealmBox b;
    world(2, -100.0f, 0.0f, -100.0f, 4, 8, 4);  // X,Z: [-100, 28); Y: [0, 64)
    CHECK(read_realm_box(kGrid, 0, kLayout, fake_read, &b) == GridRead::Ok);
    CHECK(b.origin[0] == -100.0f && b.shift == 4 && b.count_h == 8 && b.count_v == 4);
    // lower bound inclusive, upper exclusive, on each axis
    const float in[3] = {0, 10, 0};
    CHECK(box_contains(b, in));
    for (int axis = 0; axis < 3; ++axis) {
        const float lo = axis == 1 ? 0.0f : -100.0f, hi = axis == 1 ? 64.0f : 28.0f;
        float p[3] = {0, 10, 0};
        p[axis] = lo;
        CHECK(box_contains(b, p));
        p[axis] = std::nextafter(lo, -1e9f);
        CHECK(!box_contains(b, p));
        p[axis] = hi - 0.5f;
        CHECK(box_contains(b, p));
        p[axis] = hi;
        CHECK(!box_contains(b, p));
        p[axis] = hi + 1000.0f;
        CHECK(!box_contains(b, p));
        p[axis] = std::nanf("");
        CHECK(!box_contains(b, p));
        p[axis] = 3e9f;  // would overflow the game's int conversion
        CHECK(!box_contains(b, p));
    }
    // the test is the game's, on p - origin as a float: the last float below the face is already on it once the origin is taken off
    const float edge[3] = {std::nextafter(28.0f, -1e9f), 10, 0};
    CHECK(edge[0] < 28.0f && edge[0] - -100.0f == 128.0f && !box_contains(b, edge));
    // a double just below the upper face that rounds onto it as a float is outside: the test is on the floats
    CHECK(27.9999999999 < 28.0 && static_cast<float>(27.9999999999) == 28.0f);
    const float rounded[3] = {static_cast<float>(27.9999999999), 10, 0};
    CHECK(!box_contains(b, rounded));

    CHECK(read_realm_box(kGrid, 1, kLayout, fake_read, &b) == GridRead::NoGrid);    // in range, no grid yet
    CHECK(read_realm_box(kGrid, 2, kLayout, fake_read, &b) == GridRead::BadRealm);  // not below the live count
    CHECK(read_realm_box(0, 0, kLayout, fake_read, &b) == GridRead::NoGrid);
    world(0, 0, 0, 0, 4, 8, 4);
    CHECK(read_realm_box(kGrid, 0, kLayout, fake_read, &b) == GridRead::NoGrid);
    world(257, 0, 0, 0, 4, 8, 4);
    CHECK(read_realm_box(kGrid, 0, kLayout, fake_read, &b) == GridRead::BadMetadata);
    world(1, 0, 0, 0, 31, 8, 4);
    CHECK(read_realm_box(kGrid, 0, kLayout, fake_read, &b) == GridRead::BadMetadata);
    world(1, 0, 0, 0, 4, 0, 4);
    CHECK(read_realm_box(kGrid, 0, kLayout, fake_read, &b) == GridRead::BadMetadata);
    world(1, 0, 0, 0, 4, 8, 0);
    CHECK(read_realm_box(kGrid, 0, kLayout, fake_read, &b) == GridRead::BadMetadata);
    world(1, std::nanf(""), 0, 0, 4, 8, 4);
    CHECK(read_realm_box(kGrid, 0, kLayout, fake_read, &b) == GridRead::BadMetadata);
    world(1, 0, 0, 0, 4, 8, 4);
    g_fault_at = kRayGrid + 0x70;
    CHECK(read_realm_box(kGrid, 0, kLayout, fake_read, &b) == GridRead::Fault);
    g_fault_at = 0;
    CHECK(sane_layout(kLayout));
    GridLayout bad = kLayout;
    bad.realm_stride = 0;
    CHECK(!sane_layout(bad));
    bad = kLayout;
    bad.origin = -1;
    CHECK(!sane_layout(bad));
}

static void test_ray_numbers() {
    RayFloats r;
    const double a[3] = {3845.25, 935, 1480.25}, b[3] = {3845.25, 735, 1480.25};
    CHECK(narrow_ray(a, b, &r));
    CHECK(r.length == 200.0f && r.from[3] == 0.0f && r.to[3] == 0.0f);
    CHECK((reinterpret_cast<uintptr_t>(r.from) & 15) == 0 && (reinterpret_cast<uintptr_t>(r.to) & 15) == 0);
    CHECK(min_ray_length() == 1e-20f);
    CHECK(!narrow_ray(a, a, &r));  // no length
    // distinct doubles, one point as floats: refused, never "a loaded miss"
    const double c[3] = {1000, 0, 0}, d[3] = {1000.000001, 0, 0};
    CHECK(c[0] != d[0] && static_cast<float>(c[0]) == static_cast<float>(d[0]));
    CHECK(!narrow_ray(c, d, &r));
    const double e[3] = {0, 0, 0}, f256[3] = {256, 0, 0}, over[3] = {256.001, 0, 0};
    CHECK(narrow_ray(e, f256, &r));
    CHECK(!narrow_ray(e, over, &r));
    const double nan[3] = {0, std::nan(""), 0}, inf[3] = {HUGE_VAL, 0, 0}, huge[3] = {1e300, 0, 0}, huge2[3] = {1e300, 1, 0};
    CHECK(!narrow_ray(e, nan, &r));
    CHECK(!narrow_ray(inf, e, &r));
    CHECK(!narrow_ray(huge, huge2, &r));  // finite doubles that are not finite floats
    // both directions
    CHECK(narrow_ray(b, a, &r) && r.length == 200.0f);
}

static void hit(unsigned char* h, bool available, bool hitf, bool outside, float x = 1, float y = 2, float z = 3) {
    std::memset(h, 0, kHitBytes);
    const float p[3] = {x, y, z};
    std::memcpy(h, p, 12);
    const uint32_t mat = 0x2f2607aa;
    const uint16_t vox = 0x6c01;
    std::memcpy(h + 0x0c, &mat, 4);
    std::memcpy(h + 0x10, &vox, 2);
    h[0x12] = available, h[0x13] = hitf, h[0x14] = outside;
}

static void test_ray_mapping() {
    unsigned char h[kHitBytes];
    RayHit out{};
    hit(h, true, true, false);
    CHECK(read_hit(h, &out) == RayOutcome::Hit && out.material == 0x2f2607aa && out.voxel == 0x6c01 && out.position[1] == 2.0f);
    hit(h, true, false, false);
    CHECK(read_hit(h, &out) == RayOutcome::Clear);
    // not loaded is never clear and never a hit, whatever the hit flag says
    hit(h, false, false, false);
    CHECK(read_hit(h, &out) == RayOutcome::NotLoaded);
    hit(h, false, true, false);
    CHECK(read_hit(h, &out) == RayOutcome::NotLoaded);
    // the last cell was outside the grid: the game says "available, no hit", and it is not clear
    hit(h, true, false, true);
    CHECK(read_hit(h, &out) == RayOutcome::OutOfGrid);
    hit(h, true, true, true);
    CHECK(read_hit(h, &out) == RayOutcome::OutOfGrid);
    hit(h, true, true, false, 1, std::nanf(""), 3);
    CHECK(read_hit(h, &out) == RayOutcome::InvalidHit);
}

static void test_budget() {
    Budget b;
    CHECK(b.limits().max_rays == 64 && b.limits().max_microseconds == 500);
    CHECK(b.admit(1, 10) == Admit::WorldNotReady);  // no world was seen
    b.world_started(1, 10);
    CHECK(!b.ready(1, 10));                          // before the first published Pre of the session
    CHECK(b.admit(1, 10) == Admit::WorldNotReady && b.calls() == 0);
    CHECK(b.ready(1, 11));
    CHECK(!b.ready(2, 11) && !b.ready(0, 11));
    // Pre, Post and a task posted before the next Pre share step 11's bucket
    for (int i = 0; i < 64; ++i) CHECK(b.admit(1, 11) == Admit::Ok);
    CHECK(b.admit(1, 11) == Admit::BudgetExceeded);  // the 65th
    CHECK(b.calls() == 64);
    // check answers what admit would, counting nothing (Codex R4-01: ray_voxels_by asks it before the frame budget)
    CHECK(b.check(1, 11) == Admit::BudgetExceeded && b.check(1, 12) == Admit::Ok && b.check(2, 12) == Admit::WorldNotReady && b.calls() == 64);
    CHECK(b.admit(1, 12) == Admit::Ok && b.calls() == 1);  // the next published step
    // time: a 700 us call into an empty bucket completes; the next is refused; the one after the step is not
    CHECK(b.admit(1, 13) == Admit::Ok);
    b.charge(700'000);
    CHECK(b.admit(1, 13) == Admit::BudgetExceeded && b.calls() == 1);
    CHECK(b.admit(1, 14) == Admit::Ok);
    b.charge(499'999);
    CHECK(b.admit(1, 14) == Admit::Ok);  // 499.999 us used: still under
    b.charge(1);
    CHECK(b.admit(1, 14) == Admit::BudgetExceeded);
    // the world goes: nothing until the next one's first published step, and that one starts empty
    b.world_stopping();
    CHECK(b.admit(1, 15) == Admit::WorldNotReady);
    b.world_started(2, 15);
    CHECK(b.admit(2, 15) == Admit::WorldNotReady);
    CHECK(b.admit(1, 16) == Admit::WorldNotReady);  // the old session's number
    CHECK(b.admit(2, 16) == Admit::Ok && b.calls() == 1 && b.elapsed_ns() == 0);
    b.set_limits({2, 500});
    CHECK(b.admit(2, 17) == Admit::Ok && b.admit(2, 17) == Admit::Ok && b.admit(2, 17) == Admit::BudgetExceeded);
}

// What each owner got from a step's bucket (ray_usage): rays, refusals and time per owner, kept when the bucket moves on.
static void test_budget_usage() {
    Budget b;
    b.set_limits({3, 500});
    CHECK(b.usage(1, 11).step == 0);  // no world
    b.world_started(1, 10);
    CHECK(b.usage(1, 11).step == 0);  // the world's first step has no finished step of its own
    // step 11: owner 7 casts two (100 and 50 ns), Kiln's own (owner 0) one, then 7 is refused twice and 9 once
    CHECK(b.admit(1, 11, 7) == Admit::Ok);
    b.charge(100);
    CHECK(b.admit(1, 11, 0) == Admit::Ok);
    b.charge(30);
    CHECK(b.admit(1, 11, 7) == Admit::Ok);
    b.charge(50);
    CHECK(b.admit(1, 11, 7) == Admit::BudgetExceeded);
    b.refuse(11, 7);
    CHECK(b.check(1, 11) == Admit::BudgetExceeded);  // ray_voxels_by asks check first; the refusal is noted the same way
    b.refuse(11, 7);
    b.refuse(11, 9);
    CHECK(b.usage(1, 11).step == 0);  // still the world's first step: nothing finished yet

    // step 12, before its first ray: step 11 is finished and read from the open bucket
    Usage u = b.usage(1, 12);
    CHECK(u.step == 11 && u.rays == 3 && u.refused == 3 && u.ns == 180);
    CHECK(u.owners.size() == 3);
    CHECK(u.owners[0].owner == 7 && u.owners[0].rays == 2 && u.owners[0].refused == 2 && u.owners[0].ns == 150);
    CHECK(u.owners[1].owner == 0 && u.owners[1].rays == 1 && u.owners[1].refused == 0 && u.owners[1].ns == 30);
    CHECK(u.owners[2].owner == 9 && u.owners[2].rays == 0 && u.owners[2].refused == 1 && u.owners[2].ns == 0);

    // a ray in step 12 opens its bucket: step 11 is still the answer, kept from the bucket before
    CHECK(b.admit(1, 12, 9) == Admit::Ok);
    b.charge(5);
    u = b.usage(1, 12);
    CHECK(u.step == 11 && u.rays == 3 && u.owners.size() == 3 && u.owners[2].refused == 1);
    // step 13: step 12 is finished (only owner 9's ray)
    u = b.usage(1, 13);
    CHECK(u.step == 12 && u.rays == 1 && u.refused == 0 && u.ns == 5 && u.owners.size() == 1 && u.owners[0].owner == 9);
    // a step no ray asked in has its number and nothing else, once later steps pass it
    u = b.usage(1, 14);
    CHECK(u.step == 13 && u.rays == 0 && u.owners.empty());
    CHECK(b.admit(1, 15, 7) == Admit::Ok);
    u = b.usage(1, 16);
    CHECK(u.step == 15 && u.owners.size() == 1 && u.owners[0].owner == 7 && u.owners[0].rays == 1);
    // the time of a call is charged to the owner of that call only
    CHECK(b.admit(1, 16, 9) == Admit::Ok);
    b.charge(70);
    CHECK(b.admit(1, 16, 7) == Admit::Ok);
    b.charge(20);
    u = b.usage(1, 17);
    CHECK(u.ns == 90 && u.owners[0].owner == 9 && u.owners[0].ns == 70 && u.owners[1].owner == 7 && u.owners[1].ns == 20);
    // the world goes: nothing to read; the next world starts with nothing of the old one
    b.world_stopping();
    CHECK(b.usage(1, 17).step == 0);
    b.world_started(2, 20);
    CHECK(b.usage(2, 22).step == 21 && b.usage(2, 22).owners.empty() && b.usage(2, 22).rays == 0);
    CHECK(b.usage(1, 22).step == 0);  // the old session's number
}

static void test_config() {
    std::string w;
    Limits l = parse_limits(R"({"format":1,"maxRaysPerStep":128,"maxRayMicrosecondsPerStep":2000})", &w);
    CHECK(l.max_rays == 128 && l.max_microseconds == 2000 && w.empty());
    l = parse_limits(R"({"format":1})", &w);
    CHECK(l.max_rays == 64 && l.max_microseconds == 500 && w.empty());
    l = parse_limits(R"({"format":1,"maxRaysPerStep":4096,"maxRayMicrosecondsPerStep":1})", &w);
    CHECK(l.max_rays == 4096 && l.max_microseconds == 1 && w.empty());
    // wrong in one known part: the whole default pair, not half of the file
    for (const char* bad : {R"({"format":1,"maxRaysPerStep":128,"maxRayMicrosecondsPerStep":0})", R"({"format":1,"maxRaysPerStep":4097,"maxRayMicrosecondsPerStep":2000})",
                            R"({"format":2,"maxRaysPerStep":128})", R"({"maxRaysPerStep":128})", R"({"format":1,"maxRaysPerStep":"128"})", R"({"format":1,"maxRaysPerStep":12.5})",
                            R"({"format":1,"maxRaysPerStep":-3})", R"({"format":1,"maxRayMicrosecondsPerStep":10001,"maxRaysPerStep":128})", "[1]", "{ not json", ""}) {
        w.clear();
        l = parse_limits(bad, &w);
        CHECK(l.max_rays == 64 && l.max_microseconds == 500 && !w.empty());
    }
    w.clear();
    l = parse_limits(R"({"format":1,"maxRaysPerStep":32,"colour":"red"})", &w);
    CHECK(l.max_rays == 32 && l.max_microseconds == 500 && w.find("colour") != std::string::npos);
    w.clear();
    l = parse_limits("{\"format\":1, // a comment\n \"maxRaysPerStep\":16}", &w);
    CHECK(l.max_rays == 16 && w.empty());
}

static void test_entities() {
    const std::vector<Origin> all = {{5, 3, 0, 0}, {4, 0, 3, 0}, {9, 0, 0, 0}, {7, -1, -1, -1}, {8, 3.0000001, 0, 0}, {6, 0, 0, std::nan("")}, {0, 0, 0, 0}};
    Shape s;
    s.radius = 3;
    // closed sphere: exactly on it is inside; ties by id; nearest first; negative coordinates; a NaN origin and id 0 are skipped
    CHECK((origins_inside(all, s, 0) == std::vector<uint32_t>{9, 7, 4, 5}));
    CHECK((origins_inside(all, s, 9) == std::vector<uint32_t>{7, 4, 5}));
    s.radius = 0;
    CHECK((origins_inside(all, s, 0) == std::vector<uint32_t>{9}));
    Shape box;
    box.box = true;
    box.half[0] = 3, box.half[1] = 1, box.half[2] = 1;
    CHECK((origins_inside(all, box, 0) == std::vector<uint32_t>{9, 7, 5}));  // 4 is above the box, 8 just past its face
    box.center[0] = -1, box.center[1] = -1, box.center[2] = -1;
    box.half[0] = box.half[1] = box.half[2] = 0;
    CHECK((origins_inside(all, box, 0) == std::vector<uint32_t>{7}));
    CHECK(valid_shape(s) && valid_shape(box));
    // Finite public inputs must not turn an outside origin into a hit through inf <= inf.
    Shape huge;
    huge.center[0] = 1e200;
    huge.radius = 1e199;
    CHECK(origins_inside({{1, 0, 0, 0}}, huge, 0).empty());
    huge.center[0] = 0;
    huge.radius = 1e200;
    CHECK((origins_inside({{1, 2e200, 0, 0}, {2, 1e200, 0, 0}}, huge, 0) == std::vector<uint32_t>{2}));
    // Squaring tiny distances must not underflow into a zero-radius overlap either.
    huge.radius = 0;
    CHECK(origins_inside({{1, 1e-200, 0, 0}}, huge, 0).empty());
    s.radius = -1;
    CHECK(!valid_shape(s));
    s.radius = std::nan("");
    CHECK(!valid_shape(s));
    box.half[1] = -0.5;
    CHECK(!valid_shape(box));
    box.half[1] = 0;
    box.center[2] = HUGE_VAL;
    CHECK(!valid_shape(box));
}

// ---- the service itself, with fake memory and a fake guarded game call ----
static uint32_t service_session = 1;
static uint64_t service_step = 10;
static bool service_tick = true, game_fault = false, game_reenter = false;
static int game_calls = 0, ray_reports = 0;
static std::string ray_report_text;
static std::map<std::string, uint32_t> reported_rows;
static std::map<std::string, uint32_t> reported_reasons;
static bool placement_exclusions_reported = false;
static uint32_t placement_exclusions_state = 0;
// kiln.internal.world.lifetime as kiln.queries sees it: published or not, covering or not, the enrolled ids
static KilnWorldLifetimeInternalApi fake_lifetime{};
static bool lifetime_published = false, lifetime_covering = false;
static std::map<KilnEntity, uint32_t> lifetime_enrolled;
static uint32_t ray_report_state = KILN_CAP_AVAILABLE;
static std::string service_feature_off;
static std::string start_feature_off;  // the feature off from kiln_plugin_main on (service_start)
static bool path_feature_enabled = false;
static std::map<std::string, int64_t> path_constants;
static KilnResult find_result = KILN_OK, position_result = KILN_OK;
static const uintptr_t kMinimum = 0x500000;
static KilnWorldApi service_world{};
// water (since 0.2.0-dev.32.14): its server-pointer constant only when a test sets it; kiln.gate.functions for its update hook
static int64_t water_sim = -1;
static std::unique_ptr<kiln::gate::GameFunctionsCore> g_gf;
static std::vector<kiln::gate::functions::ScopedFake> g_fakes;
static bool water_hook_installed = false;
static uintptr_t water_hook_target = 0;
static int water_update_calls = 0, water_calls = 0;
static double water_surface = 0;
static bool water_fault = false, water_reenter = false;
static uintptr_t water_resource_seen = 0;
// water writes (since 0.2.0-dev.32.17): their symbols and constants only when a test sets them; the game's Add, Remove,
// ClearBox and InArea faked over a flat area
static std::map<std::string, uintptr_t> write_symbols;
static std::map<std::string, int64_t> write_constants;
static int in_area_calls = 0, add_calls = 0, remove_calls = 0, clear_calls = 0;
static bool in_area_answer = true, write_fault = false, write_in_update = false;
static uint8_t add_error = 0;
static int32_t add_added = 0;
static uint32_t remove_answer = 0;
static int64_t last_position[3] = {};
static uint32_t last_units = 0;
static float last_radius = 0, last_box[8] = {};
static uint8_t last_sphere = 0;
static KilnCapsApi service_caps{};
static KilnApi service_api{};
static KilnBuildApi service_build{};
static kq::VolumeResult collider_result{};
static bool collider_resident = false, lose_residency = false;

// what a water write (or InArea) was given (since 0.2.0-dev.32.17)
static void write_seen(void* resource, const int64_t* position) {
    CHECK(reinterpret_cast<uintptr_t>(resource) == 0x900000);
    if (position) {
        CHECK((reinterpret_cast<uintptr_t>(position) & 15) == 0);
        std::memcpy(last_position, position, sizeof last_position);
    }
}
static ColliderCollectResult collider_collect_result{true, false, true, nullptr, {}};
static int collider_collect_calls = 0;

namespace kq {
void resolve_collider_volume() {}
bool check_collider_residency(const Clock&, uint32_t, const KilnVec3&, const KilnVec3&) {
    bool previous = collider_resident;
    if (lose_residency) collider_resident = false;
    return previous;
}
VolumeResult check_collider_volume(const KilnQueryEntityRequest&, const KilnEntity*, uint32_t) {
    return collider_result;
}
ColliderCollectResult query_collider_volume(const KilnQueryEntityRequest& req) {
    ++collider_collect_calls;
    ColliderCollectResult out = collider_collect_result;
    if (out.ok && req.exclude) {
        out.entities.erase(std::remove(out.entities.begin(), out.entities.end(), req.exclude), out.entities.end());
    }
    return out;
}
bool seh_copy(uintptr_t address, void* out, size_t n) { return fake_read(address, out, n); }
bool seh_write(uintptr_t address, const void* in, size_t n) { return fake_write(address, in, n); }
}

static void fake_update(void*, void*);

static void install_gf_fakes() {
    namespace gf = kiln::gate::functions;
    const auto* t = g_gf->table();
    g_fakes.push_back(gf::queries::pathQueryDefaults::set_fake(t, [](void*) -> gf::CallResult<void*> {
        ++game_calls;
        return {KILN_GF_ERR_FAULTED, nullptr};
    }));
    g_fakes.push_back(gf::queries::createPathQuery::set_fake(t, [](void*, void*, const void*) -> gf::CallResult<void*> {
        ++game_calls;
        return {KILN_GF_ERR_FAULTED, nullptr};
    }));
    g_fakes.push_back(gf::queries::getPathQueryResult::set_fake(t, [](void*, void*, uint32_t, bool) -> gf::CallResult<bool> {
        ++game_calls;
        return {KILN_GF_ERR_FAULTED, false};
    }));
    g_fakes.push_back(gf::queries::destroyPathQuery::set_fake(t, [](void*, uint32_t, uint32_t) -> gf::CallResult<bool> {
        ++game_calls;
        return {KILN_GF_ERR_FAULTED, false};
    }));
    g_fakes.push_back(gf::queries::fogSample::set_fake(t, [](void*, const void*, const void*) -> KilnResult {
        ++game_calls;
        return KILN_GF_ERR_FAULTED;
    }));
    g_fakes.push_back(gf::queries::waterServerUpdate::set_fake(t, [](void* server, void* arg) {
        fake_update(server, arg);
    }));
    g_fakes.push_back(gf::queries::waterInside::set_fake(t, [](void* resource, const void* pos) -> gf::CallResult<uint8_t> {
        ++water_calls;
        water_resource_seen = reinterpret_cast<uintptr_t>(resource);
        if (water_fault) return {KILN_GF_ERR_FAULTED, 0};
        const auto* position = static_cast<const int64_t*>(pos);
        return {KILN_OK, static_cast<uint8_t>(static_cast<double>(position[1]) / 4294967296.0 < water_surface)};
    }));
    g_fakes.push_back(gf::queries::waterInArea::set_fake(t, [](void* resource, const void* pos) -> gf::CallResult<uint8_t> {
        ++in_area_calls;
        write_seen(resource, static_cast<const int64_t*>(pos));
        if (write_fault) return {KILN_GF_ERR_FAULTED, 0};
        return {KILN_OK, static_cast<uint8_t>(in_area_answer ? 1 : 0)};
    }));
    g_fakes.push_back(gf::queries::waterAdd::set_fake(t, [](void* result, void* resource, const void* pos, uint32_t units, float radius, uint8_t sphere) -> gf::CallResult<void*> {
        CHECK((reinterpret_cast<uintptr_t>(result) & 15) == 0);
        ++add_calls;
        write_seen(resource, static_cast<const int64_t*>(pos));
        last_units = units, last_radius = radius, last_sphere = sphere;
        if (write_fault) return {KILN_GF_ERR_FAULTED, nullptr};
        auto* r = static_cast<unsigned char*>(result);
        std::memset(r, 0xcd, 12);  // the game writes 8 bytes at +0 and the added count at +8
        r[0] = add_error;
        std::memcpy(r + 8, &add_added, sizeof add_added);
        return {KILN_OK, result};
    }));
    g_fakes.push_back(gf::queries::waterRemove::set_fake(t, [](void* resource, const void* pos, uint32_t units, float radius) -> gf::CallResult<uint32_t> {
        ++remove_calls;
        write_seen(resource, static_cast<const int64_t*>(pos));
        last_units = units, last_radius = radius;
        if (write_fault) return {KILN_GF_ERR_FAULTED, 0};
        return {KILN_OK, remove_answer};
    }));
    g_fakes.push_back(gf::queries::waterClearBox::set_fake(t, [](void* resource, const void* box_ptr) -> KilnResult {
        const auto* box = static_cast<const float*>(box_ptr);
        CHECK((reinterpret_cast<uintptr_t>(box) & 15) == 0);
        ++clear_calls;
        write_seen(resource, nullptr);
        std::memcpy(last_box, box, sizeof last_box);
        if (write_fault) return KILN_GF_ERR_FAULTED;
        return KILN_OK;
    }));
    g_fakes.push_back(gf::queries::voxelRay::set_fake(t, [](void* out, void* grid, const void* from_ptr, const void* to_ptr, const void* opt_ptr) -> gf::CallResult<void*> {
        const auto* from = static_cast<const float*>(from_ptr);
        const auto* to = static_cast<const float*>(to_ptr);
        const auto* options = static_cast<const uint8_t*>(opt_ptr);
        CHECK(reinterpret_cast<uintptr_t>(grid) == kGrid);
        CHECK((reinterpret_cast<uintptr_t>(out) & 15) == 0);
        CHECK((reinterpret_cast<uintptr_t>(from) & 15) == 0 && (reinterpret_cast<uintptr_t>(to) & 15) == 0);
        CHECK(from[3] == 0 && to[3] == 0);
        CHECK(options[0] == 0 && options[1] == 0 && options[2] == 1 && options[3] == 1);
        ++game_calls;
        if (game_reenter) {
            KilnQueryRayRequest r{sizeof r, 0, {1, 10, 1}, {2, 10, 1}};
            KilnQueryRayResult answer{};
            answer.size = sizeof answer;
            CHECK(t_ray_voxels(&r, &answer) == KILN_OK && !answer.ok);
            CHECK(std::string(answer.reason.ptr, answer.reason.len) == "ReentrantQuery");
        }
        if (game_fault) return {KILN_GF_ERR_FAULTED, nullptr};
        hit(static_cast<unsigned char*>(out), true, false, false);
        return {KILN_OK, out};
    }));
}

// kiln.internal.gate as kiln.queries sees it: frame_charge counted here, answering gate_answer (the _by entries' charge)
static KilnGateInternalApi fake_gate{};
static int gate_charges = 0;
static KilnResult gate_answer = KILN_OK;

static void service_start(uint32_t minimum) {
    world(1, 0, 0, 0, 4, 8, 4);
    g_mem[kMinimum].resize(sizeof minimum);
    poke<uint32_t>(kMinimum, 0, minimum);
    game_calls = ray_reports = 0;
    ray_report_state = KILN_CAP_AVAILABLE;
    ray_report_text.clear();
    reported_rows.clear();
    reported_reasons.clear();
    placement_exclusions_reported = false;
    placement_exclusions_state = 0;
    g_lifetime = nullptr;
    fake_lifetime = {};
    fake_lifetime.header = {sizeof fake_lifetime, KILN_WORLD_LIFETIME_INTERNAL_VERSION};
    fake_lifetime.ready = [](char*, size_t) -> KilnResult { return lifetime_covering ? KILN_OK : KILN_ERR_UNAVAILABLE; };
    fake_lifetime.current = [](KilnEntity e, uint32_t* out) -> KilnResult {
        *out = 0;
        if (!lifetime_covering) return KILN_ERR_UNAVAILABLE;
        const auto it = lifetime_enrolled.find(e);
        if (it == lifetime_enrolled.end()) return KILN_ERR_NOT_FOUND;
        *out = it->second;
        return KILN_OK;
    };
    fake_lifetime.same = [](KilnEntity, uint32_t) -> int32_t { return 0; };
    fake_lifetime.epoch = []() -> uint32_t { return 1; };
    service_feature_off = start_feature_off;
    find_result = position_result = KILN_OK;
    service_session = 1;
    service_step = 10;
    service_tick = true;
    game_fault = game_reenter = false;
    collider_result = {false, false, "ColliderQueryUnavailable"};
    g_ray_on = false;
    g_stopped_session = 0;
    g_grid = g_grid_session = g_collider_trunc_session = 0;
    g_budget = Budget{};
    g_world = nullptr;
    g_caps = nullptr;
    service_caps = {};
    service_caps.header = {sizeof service_caps, KILN_CAPS_VERSION};
    service_caps.find = [](KilnStr, KilnCapRow*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    service_caps.report = [](KilnOwner, KilnStr name, uint32_t state, uint32_t reason, KilnStr text) -> KilnResult {
        const std::string row(name.ptr, name.len);
        if (row == "queries.placement_exclusions") {
            const bool covered = lifetime_published && lifetime_covering;
            CHECK(covered ? state == KILN_CAP_AVAILABLE && reason == KILN_CAP_REASON_NONE
                          : state == KILN_CAP_UNAVAILABLE && reason == KILN_CAP_REASON_POLICY &&
                                std::string(text.ptr, text.len) == "EntityLifetimeUnverified");
            placement_exclusions_reported = true;
            placement_exclusions_state = state;
            return KILN_OK;
        }
        if (row == "queries.door_control" || row == "queries.door_persistence") {
            CHECK(state == KILN_CAP_UNAVAILABLE && reason == KILN_CAP_REASON_SERVICE_MISSING);
            return KILN_OK; // this fixture intentionally has no reflected door fields
        }
        if (row == "queries.water_lakes" && (reason == KILN_CAP_REASON_POLICY || reason == KILN_CAP_REASON_SYMBOL_MISSING)) {
            CHECK(state == KILN_CAP_UNAVAILABLE && text.len > 0);
            reported_rows[row] = state;
            reported_reasons[row] = reason;
            return KILN_OK;
        }
        if (row == "queries.cells") {
            // said once at ready, available or not by this fixture's symbols; cells_service_test.cpp covers the service
            CHECK(state == KILN_CAP_AVAILABLE || text.len > 0);
            return KILN_OK;
        }
        CHECK(row == "queries.voxel_ray" || row == "queries.ground" || row == "queries.line_of_sight" || row == "queries.path" || row == "queries.reachability" ||
              row == "queries.water" || row == "queries.water_write" || row == "queries.water_lakes");
        CHECK(reason == KILN_CAP_REASON_FAULTED);
        reported_rows[row] = state;
        reported_reasons[row] = reason;
        if (row == "queries.voxel_ray") {
            ++ray_reports;
            ray_report_state = state;
            ray_report_text.assign(text.ptr, text.len);
        }
        return KILN_OK;
    };
    service_world = {};
    service_world.header = {sizeof service_world, KILN_WORLD_VERSION};
    service_world.component_hash = [](KilnStr) -> uint32_t { return 1; };
    service_world.find = [](uint32_t, KilnEntity* ids, uint32_t, uint32_t* count) -> KilnResult { ids[0] = 1; *count = 1; return find_result; };
    service_world.position = [](KilnEntity, KilnVec3* out) -> KilnResult { *out = {1, 10, 1}; return position_result; };
    service_api = {};
    service_api.size = sizeof service_api;
    service_api.abi_version = KILN_ABI_VERSION;
    service_api.log = [](KilnOwner, int32_t, KilnStr) {};
    service_api.feature = [](KilnStr name) {
        const std::string key(name.ptr, name.len);
        if (key == "queries.water_lakes" && !write_constants.contains("queries/water.lake_sim_state")) return false;
        return key != service_feature_off && (key != "queries.path" || path_feature_enabled) &&
               key != "queries.playable_bounds" && key != "queries.shroud";
    };
    service_api.path = [](int32_t, char*, size_t, size_t*) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
    service_api.on_tick_thread = [] { return service_tick; };
    service_api.tick_info = [](KilnTickInfo* out) -> KilnResult { *out = {}; out->step = service_step; return KILN_OK; };
    service_api.session = [](KilnSessionInfo* out) -> KilnResult {
        out->sessions[KILN_WORLD_SERVER] = service_session;
        out->worlds[KILN_WORLD_SERVER] = 0x700000;
        out->state = KILN_SESSION_DEDICATED;
        out->lifecycle = 1;
        return KILN_OK;
    };
    service_api.server_world = []() -> uintptr_t { return 0x700000; };
    service_api.singleton = [](uintptr_t, KilnStr) -> uintptr_t { return kGrid; };
    service_api.symbol = [](KilnStr name, uintptr_t* out) -> KilnResult {
        const std::string key(name.ptr, name.len);
        if (key.starts_with("queries/Water") && key != "queries/WaterServerUpdate" && key != "queries/WaterInside") {
            const auto it = write_symbols.find(key);
            if (it == write_symbols.end()) return KILN_ERR_NOT_FOUND;
            *out = it->second;
            return KILN_OK;
        }
        *out = key == "queries/RayMinLength" ? kMinimum : 0x600000;
        return KILN_OK;
    };
    service_api.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        if (std::string(name.ptr, name.len) == "queries/water.server_sim") {
            *out = water_sim;
            return water_sim >= 0 ? KILN_OK : KILN_ERR_NOT_FOUND;
        }
        if (const auto it = write_constants.find(std::string(name.ptr, name.len)); it != write_constants.end()) {
            *out = it->second;
            return KILN_OK;
        }
        if (const auto it = path_constants.find(std::string(name.ptr, name.len)); it != path_constants.end()) {
            *out = it->second;
            return KILN_OK;
        }
        const std::map<std::string, int64_t> values = {
            {"queries/grid.realms", kLayout.realms}, {"queries/grid.realm_count", kLayout.realm_count},
            {"queries/realm.stride", kLayout.realm_stride}, {"queries/ray_grid.origin", kLayout.origin},
            {"queries/ray_grid.shift", kLayout.shift}, {"queries/ray_grid.horizontal_count", kLayout.count_h},
            {"queries/ray_grid.vertical_count", kLayout.count_v}, {"queries/ray.min_length_bits", kRayMinLengthBits}};
        const auto it = values.find(std::string(name.ptr, name.len));
        if (it == values.end()) return KILN_ERR_NOT_FOUND;
        *out = it->second;
        return KILN_OK;
    };
    service_api.service = [](KilnStr name, uint32_t) -> const void* {
        const std::string n(name.ptr, name.len);
        if (n == KILN_GATE_INTERNAL_SERVICE) return &fake_gate;
        if (n == KILN_GATE_FUNCTIONS_SERVICE) return g_gf ? g_gf->table() : nullptr;
        if (n == KILN_BUILD_SERVICE) return &service_build;
        if (n == kWorldOriginScan) return nullptr;
        if (n == KILN_WORLD_LIFETIME_INTERNAL_SERVICE) return lifetime_published ? &fake_lifetime : nullptr;
        return n == KILN_CAPS_SERVICE ? static_cast<const void*>(&service_caps) : &service_world;
    };
    service_api.subscribe_world = [](KilnOwner, KilnWorldEventFn, void*, KilnHandle*) -> KilnResult { return KILN_OK; };
    service_api.register_service = [](KilnOwner, KilnStr, const void*) -> KilnResult { return KILN_OK; };
    g_fakes.clear();
    g_gf.reset();
    kiln::gate::GameFunctionsEnv env{};
    env.side = KILN_SIDE_SERVER;
    env.resolve_symbol = [](void*, std::string_view name, uintptr_t* out) -> bool {
        const std::string key(name);
        if (key.starts_with("queries/Water") && key != "queries/WaterServerUpdate" && key != "queries/WaterInside") {
            const auto it = write_symbols.find(key);
            if (it == write_symbols.end()) return false;
            *out = it->second;
            return true;
        }
        *out = 0x600000;
        return true;
    };
    env.feature_on = [](void*, std::string_view cap) -> bool {
        const std::string key(cap);
        return key != service_feature_off && (key != "queries.path" || path_feature_enabled) &&
               key != "queries.playable_bounds" && key != "queries.shroud";
    };
    env.install_entry_hook = [](void*, uint32_t, uintptr_t target, uint32_t, uint32_t, bool, KilnTypedFn, void*, KilnHandle* out) -> KilnResult {
        water_hook_installed = true;
        water_hook_target = target;
        *out = 77;
        return KILN_OK;
    };
    g_gf = std::make_unique<kiln::gate::GameFunctionsCore>(env);
    install_gf_fakes();
    KilnPluginInfo info{};
    info.size = sizeof info;
    CHECK(kiln_plugin_main(&service_api, 1, &info) == KILN_OK);
    info.on_ready(nullptr);
    KilnWorldEvent e{sizeof e, KILN_WORLD_STARTED, KILN_WORLD_SERVER, service_session, 0x700000};
    on_world(&e, nullptr);
}

static void test_service() {
    // Symbols still resolve, but the live minimum-length bytes no longer match: every reader must see the ray off.
    service_start(0);
    CHECK(!g_ray_on && ray_report_state == KILN_CAP_UNAVAILABLE && ray_reports == 1);
    CHECK(reported_rows.size() == 3 && reported_rows.at("queries.ground") == KILN_CAP_UNAVAILABLE && reported_rows.at("queries.line_of_sight") == KILN_CAP_UNAVAILABLE);
    CHECK(ray_report_text.find("minimum ray length") != std::string::npos);
    CHECK(g_world != nullptr && g_transform_hash != 0); // origins survive a ray-only failure

    service_start(kRayMinLengthBits);
    CHECK(g_ray_on && ray_reports == 0);
    KilnQueryRayRequest r{sizeof r, 0, {1, 10, 1}, {2, 10, 1}};
    KilnQueryRayResult out{};
    out.size = sizeof out;
    CHECK(t_ray_voxels(&r, &out) == KILN_OK && !out.ok && game_calls == 0); // before the first Pre
    ++service_step;
    service_tick = false;
    CHECK(t_ray_voxels(&r, &out) == KILN_ERR_WRONG_THREAD && game_calls == 0);
    service_tick = true;
    r.from.x = -1;
    CHECK(t_ray_voxels(&r, &out) == KILN_OK && !out.ok && game_calls == 0 && g_budget.calls() == 0);
    CHECK(std::string(out.reason.ptr, out.reason.len) == "OutOfGrid");
    r.from.x = 1;
    game_reenter = true;
    CHECK(t_ray_voxels(&r, &out) == KILN_OK && out.ok && game_calls == 1 && g_budget.calls() == 1);
    game_reenter = false;
    game_fault = true;
    CHECK(t_ray_voxels(&r, &out) == KILN_ERR_UNAVAILABLE && game_calls == 2);
    CHECK(!g_in_ray && !g_ray_on && ray_report_state == KILN_CAP_UNAVAILABLE && ray_reports == 1);
    CHECK(reported_rows.size() == 3 && reported_rows.at("queries.ground") == KILN_CAP_UNAVAILABLE && reported_rows.at("queries.line_of_sight") == KILN_CAP_UNAVAILABLE);
    CHECK(t_ray_voxels(&r, &out) == KILN_ERR_UNAVAILABLE && game_calls == 2);
}

// kiln.world's in_program (0.2.0-dev.28): a ray from inside a program's update or a wrap stage is refused before anything
// is read or charged; with 0, with no member, or with a kiln.world whose table ends before it, the ray is cast as before.
static uint32_t world_in_program = 0;
static void test_in_program() {
    service_start(kRayMinLengthBits);
    ++service_step;
    KilnQueryRayRequest r{sizeof r, 0, {1, 10, 1}, {2, 10, 1}};
    KilnQueryRayResult out{};
    out.size = sizeof out;
    service_world.in_program = [] { return world_in_program; };
    world_in_program = 1;
    const int reads = g_reads;
    CHECK(t_ray_voxels(&r, &out) == KILN_ERR_WRONG_THREAD && !out.ok && game_calls == 0 && g_budget.calls() == 0 && g_reads == reads);
    CHECK(std::string(out.reason.ptr, out.reason.len) == "InsideProgram");
    CHECK(g_ray_on && reported_rows.empty()); // a thread refusal, not a row: nothing is lowered or reported
    world_in_program = 0;
    CHECK(t_ray_voxels(&r, &out) == KILN_OK && out.ok && out.reason.len == 0 && game_calls == 1 && g_budget.calls() == 1);
    world_in_program = 1;
    service_world.header.size = offsetof(KilnWorldApi, in_program); // an older kiln.world: the slot is not its
    CHECK(t_ray_voxels(&r, &out) == KILN_OK && out.ok && game_calls == 2);
    service_world.header.size = sizeof service_world;
    service_world.in_program = nullptr;
    CHECK(t_ray_voxels(&r, &out) == KILN_OK && out.ok && game_calls == 3);
    service_world.in_program = [] { return world_in_program; };
    service_tick = false; // off the tick thread the old refusal comes first, without a reason
    CHECK(t_ray_voxels(&r, &out) == KILN_ERR_WRONG_THREAD && out.reason.len == 0 && game_calls == 3);
    service_tick = true;
    CHECK(t_ray_voxels(&r, &out) == KILN_ERR_WRONG_THREAD && game_calls == 3);
    world_in_program = 0;
    CHECK(t_ray_voxels(&r, &out) == KILN_OK && out.ok && game_calls == 4); // 0 again after the program: cast again
}

// Codex R4-01: ray_voxels_by charges the asking mod's frame budget once, for a ray it casts: a ray refused before its cast
// (no world yet, out of the grid, the shared ray budget spent) charges nothing, and one the strict budget refuses
// (frame_charge KILN_ERR_UNAVAILABLE) is refused FrameBudget before the ray budget or the game is asked. It charged
// before anything else, so a refused ray still held the read it never made
static void test_ray_charge() {
    service_start(kRayMinLengthBits);
    fake_gate.header.size = sizeof fake_gate;
    fake_gate.frame_charge = [](KilnOwner owner, uint32_t world_kind, uint32_t reads) -> KilnResult {
        CHECK(owner == 7 && world_kind == KILN_WORLD_SERVER && reads == 1);
        ++gate_charges;
        return gate_answer;
    };
    KilnQueryRayRequest r{sizeof r, 0, {1, 10, 1}, {2, 10, 1}};
    KilnQueryRayResult out{};
    out.size = sizeof out;
    auto reason = [&] { return std::string(out.reason.ptr, out.reason.len); };
    CHECK(t_ray_voxels_by(7, &r, &out) == KILN_OK && !out.ok && reason() == "WorldNotReady" && gate_charges == 0);  // before the first Pre
    ++service_step;
    r.from.x = -1;
    CHECK(t_ray_voxels_by(7, &r, &out) == KILN_OK && !out.ok && reason() == "OutOfGrid" && gate_charges == 0 && game_calls == 0);
    r.from.x = 1;
    CHECK(t_ray_voxels_by(7, &r, &out) == KILN_OK && out.ok && gate_charges == 1 && game_calls == 1 && g_budget.calls() == 1);
    gate_answer = KILN_ERR_UNAVAILABLE;
    CHECK(t_ray_voxels_by(7, &r, &out) == KILN_OK && !out.ok && reason() == "FrameBudget" && gate_charges == 2 && game_calls == 1 &&
          g_budget.calls() == 1);
    gate_answer = KILN_OK;
    while (g_budget.calls() < g_budget.limits().max_rays) CHECK(t_ray_voxels(&r, &out) == KILN_OK && out.ok);  // the uncharged entry
    CHECK(t_ray_voxels_by(7, &r, &out) == KILN_OK && !out.ok && reason() == "BudgetExceeded" && gate_charges == 2);
    CHECK(t_ray_voxels_by(0, &r, &out) == KILN_OK && !out.ok && gate_charges == 2);  // owner 0: never charged (as before)
}

// ray_usage through the table: what each owner got from the last finished step's bucket (owner 0: ray_voxels, Kiln's own)
static void test_ray_usage() {
    service_start(kRayMinLengthBits);
    fake_gate.header.size = sizeof fake_gate;
    const auto charge_before = fake_gate.frame_charge;  // the later tests' counting one comes back at the end
    fake_gate.frame_charge = [](KilnOwner, uint32_t, uint32_t) -> KilnResult { return KILN_OK; };
    KilnQueryRayUsage u{};
    u.size = sizeof u;
    KilnQueryRayUse uses[4]{};
    auto reason = [&] { return std::string(u.reason.ptr, u.reason.len); };
    CHECK(kTable.header.size >= offsetof(KilnQueriesApi, ray_usage) + sizeof(kTable.ray_usage));
    CHECK(kTable.ray_usage(&u, uses, 4) == KILN_OK && !u.ok && reason() == "WorldNotReady");  // before the first Pre
    ++service_step;
    CHECK(kTable.ray_usage(&u, uses, 4) == KILN_OK && u.ok && u.step == 0 && u.owners == 0 && u.written == 0);  // none finished
    KilnQueryRayRequest r{sizeof r, 0, {1, 10, 1}, {2, 10, 1}};
    KilnQueryRayResult out{};
    out.size = sizeof out;
    const uint32_t max = g_budget.limits().max_rays;
    CHECK(t_ray_voxels_by(7, &r, &out) == KILN_OK && out.ok);
    CHECK(t_ray_voxels(&r, &out) == KILN_OK && out.ok);  // owner 0
    CHECK(t_ray_voxels_by(7, &r, &out) == KILN_OK && out.ok);
    while (g_budget.calls() < max) CHECK(t_ray_voxels_by(9, &r, &out) == KILN_OK && out.ok);
    CHECK(t_ray_voxels_by(7, &r, &out) == KILN_OK && !out.ok && std::string(out.reason.ptr, out.reason.len) == "BudgetExceeded");  // (check)
    CHECK(t_ray_voxels(&r, &out) == KILN_OK && !out.ok && std::string(out.reason.ptr, out.reason.len) == "BudgetExceeded");  // (admit)
    CHECK(t_ray_voxels_by(5, &r, &out) == KILN_OK && !out.ok);  // an owner refused only
    const uint64_t asked = service_step;
    ++service_step;
    CHECK(kTable.ray_usage(&u, uses, 4) == KILN_OK && u.ok && reason().empty() && u.step == asked);
    CHECK(u.rays == max && u.refused == 3 && u.owners == 4 && u.written == 4);
    CHECK(u.max_rays == max && u.max_microseconds == g_budget.limits().max_microseconds && u.nanoseconds > 0);
    CHECK(uses[0].owner == 7 && uses[0].rays == 2 && uses[0].refused == 1 && uses[0].nanoseconds > 0);
    for (const KilnQueryRayUse& use : uses) CHECK(use.size == sizeof(KilnQueryRayUse) && use.reserved == 0);
    CHECK(uses[1].owner == 0 && uses[1].rays == 1 && uses[1].refused == 1);
    CHECK(uses[2].owner == 9 && uses[2].rays == max - 3 && uses[2].refused == 0);
    CHECK(uses[3].owner == 5 && uses[3].rays == 0 && uses[3].refused == 1 && uses[3].nanoseconds == 0);
    CHECK(uses[0].nanoseconds + uses[1].nanoseconds + uses[2].nanoseconds == u.nanoseconds);
    // fewer places than owners: the first ones, and the count; capacity 0 asks the count only
    KilnQueryRayUse one[1]{};
    CHECK(kTable.ray_usage(&u, one, 1) == KILN_OK && u.ok && u.owners == 4 && u.written == 1 && one[0].owner == 7);
    CHECK(kTable.ray_usage(&u, nullptr, 0) == KILN_OK && u.ok && u.owners == 4 && u.written == 0);
    // a later step with no ray: its number and nothing else
    ++service_step;
    CHECK(kTable.ray_usage(&u, uses, 4) == KILN_OK && u.ok && u.step == asked + 1 && u.rays == 0 && u.owners == 0);
    // FrameBudget is the mod's own frame-read limit (kiln.gate), not this budget: neither a ray nor a refusal here
    fake_gate.frame_charge = [](KilnOwner o, uint32_t, uint32_t) -> KilnResult { return o == 11 ? KILN_ERR_UNAVAILABLE : KILN_OK; };
    CHECK(t_ray_voxels_by(11, &r, &out) == KILN_OK && !out.ok && std::string(out.reason.ptr, out.reason.len) == "FrameBudget");
    CHECK(t_ray_voxels_by(7, &r, &out) == KILN_OK && out.ok);
    ++service_step;
    CHECK(kTable.ray_usage(&u, uses, 4) == KILN_OK && u.ok && u.step == asked + 2 && u.rays == 1 && u.refused == 0);
    CHECK(u.owners == 1 && uses[0].owner == 7 && uses[0].rays == 1 && uses[0].refused == 0);
    // the arguments and the thread
    CHECK(kTable.ray_usage(nullptr, uses, 4) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(kTable.ray_usage(&u, nullptr, 2) == KILN_ERR_INVALID_ARGUMENT);
    KilnQueryRayUsage small{};
    small.size = 8;
    CHECK(kTable.ray_usage(&small, uses, 4) == KILN_ERR_INVALID_ARGUMENT);
    service_tick = false;
    CHECK(kTable.ray_usage(&u, uses, 4) == KILN_ERR_WRONG_THREAD && !u.ok);
    service_tick = true;
    fake_gate.frame_charge = charge_before;
}

static void test_entity_dependencies() {
    service_start(kRayMinLengthBits);
    ++service_step;
    KilnQueryEntityRequest r{};
    r.size = sizeof r;
    r.center = {1, 10, 1};
    r.radius = 2;
    KilnQueryEntityResult out{};
    out.size = sizeof out;
    KilnEntity id = 0;
    for (const char* feature : {"world.entities", "world.find"}) {
        service_feature_off = feature;
        CHECK(t_entities(&r, &id, 1, &out) == KILN_ERR_UNAVAILABLE && !out.ok);
    }
    service_feature_off.clear();
    for (KilnResult rc : {KILN_ERR_UNAVAILABLE, KILN_ERR_WRONG_THREAD}) {
        find_result = rc;
        CHECK(t_entities(&r, &id, 1, &out) == rc && !out.ok);
        find_result = KILN_OK;
        position_result = rc;
        CHECK(t_entities(&r, &id, 1, &out) == rc && !out.ok);
        position_result = KILN_OK;
    }
    position_result = KILN_ERR_NOT_FOUND;
    CHECK(t_entities(&r, &id, 1, &out) == KILN_OK && out.ok && out.total == 0);
    position_result = KILN_OK;
    CHECK(t_entities(&r, &id, 1, &out) == KILN_OK && out.ok && out.total == 1 && id == 1);
    // from inside a program's update (a slice may run on the tick thread) refused like every other query, before kiln.world
    // is asked or the mod charged: other programs write the positions it would read
    service_world.in_program = [] { return world_in_program; };
    world_in_program = 1;
    static unsigned positions;
    const auto old_position = service_world.position;
    service_world.position = [](KilnEntity, KilnVec3*) -> KilnResult { ++positions; return KILN_ERR_INTERNAL; };
    const auto charges = gate_charges;
    CHECK(t_entities(&r, &id, 1, &out) == KILN_ERR_WRONG_THREAD && !out.ok && std::string(out.reason.ptr, out.reason.len) == "InsideProgram");
    CHECK(t_entities_by(7, &r, &id, 1, &out) == KILN_ERR_WRONG_THREAD && !out.ok && !positions && gate_charges == charges);
    static unsigned hashed;
    service_world.component_hash = [](KilnStr) -> uint32_t { ++hashed; return 1; };
    CHECK(t_entities_with_by(7, {"Health", 6}, &r, &id, 1, &out) == KILN_ERR_WRONG_THREAD && !out.ok &&
          std::string(out.reason.ptr, out.reason.len) == "InsideProgram" && !positions && gate_charges == charges && !hashed);
    service_world.position = old_position;
    world_in_program = 0;
    CHECK(t_entities(&r, &id, 1, &out) == KILN_OK && out.ok && out.total == 1);
}

static void test_placement_origins() {
    service_start(kRayMinLengthBits);
    CHECK(placement_exclusions_reported);
    ++service_step;
    KilnQueryEntityRequest r{};
    r.size = sizeof r;
    r.shape = KILN_QUERY_SHAPE_BOX;
    r.center = {1, 10, 1};
    r.half_extents = {0.5, 1, 0.5};
    KilnQueryEntityResult out{};
    out.size = sizeof out;
    CHECK(t_placement_origins_by(0, &r, nullptr, 0, &out) == KILN_ERR_UNAVAILABLE && !out.ok);

    KilnWorldBoundedFindApi bounded{service_world, [](uint32_t hash, KilnEntity* ids, uint32_t cap,
                                                      uint32_t slots, uint32_t* count) -> KilnResult {
        CHECK(hash == 1 && cap == kPlacementOrigins && slots == kPlacementHashSlots);
        ids[0] = 1;
        *count = 1;
        return find_result;
    }};
    bounded.base.header.size = sizeof bounded;
    bounded.base.in_program = [] { return world_in_program; };
    g_world = &bounded.base;
    world_in_program = 1;
    CHECK(t_placement_origins_by(0, &r, nullptr, 0, &out) == KILN_ERR_WRONG_THREAD && !out.ok);
    world_in_program = 0;
    const KilnEntity ignored = 1;
    CHECK(t_placement_origins_by(0, &r, nullptr, 0, &out) == KILN_OK && out.ok && out.total == 1 && out.written == 0);
    CHECK(t_placement_origins_by(0, &r, &ignored, 1, &out) == KILN_OK && !out.ok &&
          std::string(out.reason.ptr, out.reason.len) == "EntityLifetimeUnverified");
    CHECK(t_placement_origins_by(0, &r, nullptr, 0, &out) == KILN_OK && !out.ok &&
          std::string(out.reason.ptr, out.reason.len) == "BudgetExceeded");
    ++service_step;
    CHECK(t_placement_origins_by(0, &r, &ignored, 1, &out) == KILN_OK && !out.ok &&
          std::string(out.reason.ptr, out.reason.len) == "EntityLifetimeUnverified");
    CHECK(t_placement_origins_by(0, &r, nullptr, 0, &out) == KILN_OK && out.ok && out.total == 1);
    ++service_step;
    position_result = KILN_ERR_NOT_FOUND;
    CHECK(t_placement_origins_by(0, &r, nullptr, 0, &out) == KILN_OK && !out.ok &&
          std::string(out.reason.ptr, out.reason.len) == "OriginUnreadable");
    ++service_step;
    find_result = KILN_ERR_BUFFER_TOO_SMALL;
    CHECK(t_placement_origins_by(0, &r, nullptr, 0, &out) == KILN_OK && !out.ok &&
          std::string(out.reason.ptr, out.reason.len) == "OriginScanLimit");
    CHECK(t_placement_origins_by(0, &r, nullptr, 0, &out) == KILN_OK && !out.ok &&
          std::string(out.reason.ptr, out.reason.len) == "BudgetExceeded");
    position_result = find_result = KILN_OK;
    ++service_step;
    CHECK(t_placement_origins_by(0, &r, nullptr, 0, &out) == KILN_OK && out.ok && out.total == 1);
    g_world = &service_world;
}

// dev.33: exclusions under kiln.world's entity lifetime ledger: taken for ids with an incarnation now, refused otherwise
static void test_placement_exclusions_lifetime() {
    lifetime_published = lifetime_covering = true;
    lifetime_enrolled = {{1, 77}};
    service_start(kRayMinLengthBits);
    CHECK(placement_exclusions_reported && placement_exclusions_state == KILN_CAP_AVAILABLE);
    ++service_step;
    KilnQueryEntityRequest r{};
    r.size = sizeof r;
    r.shape = KILN_QUERY_SHAPE_BOX;
    r.center = {1, 10, 1};
    r.half_extents = {0.5, 1, 0.5};
    KilnQueryEntityResult out{};
    out.size = sizeof out;
    KilnWorldBoundedFindApi bounded{service_world, [](uint32_t, KilnEntity* ids, uint32_t, uint32_t, uint32_t* count) -> KilnResult {
        ids[0] = 1;
        *count = 1;
        return KILN_OK;
    }};
    bounded.base.header.size = sizeof bounded;
    bounded.base.in_program = [] { return world_in_program; };
    g_world = &bounded.base;
    world_in_program = 0;
    auto reason = [&] { return std::string(out.reason.ptr, out.reason.len); };
    const KilnEntity enrolled = 1, unenrolled = 2;
    // the only origin is the excluded, enrolled entity: nothing blocks. The batch origin scanner (which takes no
    // exclusions and answers occupied here) is not used for a query with exclusions.
    static const KilnWorldPlacementOriginApi occupied{{sizeof(KilnWorldPlacementOriginApi), kWorldOriginScanVersion},
        [](const KilnWorldPlacementOriginRequest*, KilnWorldPlacementOriginResult* result) -> KilnResult {
            *result = {KILN_WORLD_ORIGIN_OCCUPIED, 1};
            return KILN_OK;
        }};
    static decltype(service_api.service) old_lookup;
    old_lookup = service_api.service;
    service_api.service = [](KilnStr name, uint32_t version) -> const void* {
        if (std::string_view(name.ptr, name.len) == kWorldOriginScan) return &occupied;
        return old_lookup(name, version);
    };
    CHECK(t_placement_origins_by(0, &r, &enrolled, 1, &out) == KILN_OK && out.ok && out.total == 0);
    ++service_step;
    CHECK(t_placement_origins_by(0, &r, nullptr, 0, &out) == KILN_OK && out.ok && out.total == 1);  // no exclusions: the scanner
    service_api.service = old_lookup;
    ++service_step;
    CHECK(t_placement_origins_by(0, &r, &unenrolled, 1, &out) == KILN_OK && !out.ok && reason() == "EntityLifetimeUnverified");
    const KilnEntity both[2] = {1, 2};
    CHECK(t_placement_origins_by(0, &r, both, 2, &out) == KILN_OK && !out.ok && reason() == "EntityLifetimeUnverified");
    lifetime_covering = false;  // the ledger stopped (suspended): every exclusion refuses
    CHECK(t_placement_origins_by(0, &r, &enrolled, 1, &out) == KILN_OK && !out.ok && reason() == "EntityLifetimeUnverified");
    lifetime_covering = true;
    service_world.in_program = [] { return world_in_program; };
    g_world = &service_world;
    const KilnQueryEntityRequest box{sizeof box, KILN_QUERY_SHAPE_BOX, {1, 10, 1}, {0.5, 1, 0.5}, 0, 0, 0};
    ++service_step;
    CHECK(t_placement_volume_by(7, 0, &box, &unenrolled, 1, 2, &out) == KILN_OK && !out.ok && reason() == "EntityLifetimeUnverified");
    gate_answer = KILN_OK;
    CHECK(t_placement_volume_by(7, 0, &box, &enrolled, 1, 2, &out) == KILN_OK && !out.ok && reason() == "ColliderQueryUnavailable");
    lifetime_published = lifetime_covering = false;
    lifetime_enrolled.clear();
}

static void test_placement_origin_batch() {
    service_start(kRayMinLengthBits);
    service_step += 500;
    service_world.in_program = [] { return world_in_program; };
    static uint32_t answer = KILN_WORLD_ORIGIN_CLEAR;
    static uint32_t visited_count = 12984;
    static KilnResult returned = KILN_OK;
    static bool legacy_called = false;
    KilnWorldBoundedFindApi legacy{service_world, [](uint32_t, KilnEntity* ids, uint32_t,
                                                        uint32_t, uint32_t* found) -> KilnResult {
        legacy_called = true;
        ids[0] = 1;
        *found = 1;
        return KILN_OK;
    }};
    static const KilnWorldPlacementOriginApi typed{{sizeof(KilnWorldPlacementOriginApi), kWorldOriginScanVersion},
        [](const KilnWorldPlacementOriginRequest* query, KilnWorldPlacementOriginResult* result) -> KilnResult {
            CHECK(query->session == service_session && query->step == service_step);
            CHECK(query->center.x == 1 && query->half_extents.x == 0.5);
            *result = {answer, visited_count};
            return returned;
        }};
    legacy.base.header.size = sizeof legacy;
    g_world = &legacy.base;
    const auto old_lookup = service_api.service;
    service_api.service = [](KilnStr name, uint32_t version) -> const void* {
        const std::string_view n(name.ptr, name.len);
        if (n == kWorldOriginScan && version == kWorldOriginScanVersion) return &typed;
        if (n == KILN_GATE_INTERNAL_SERVICE) return &fake_gate;
        return nullptr;
    };
    KilnQueryEntityRequest box{sizeof box, KILN_QUERY_SHAPE_BOX, {1, 10, 1}, {0.5, 1, 0.5}, 0, 0, 0};
    KilnQueryEntityResult out{};
    out.size = sizeof out;
    CHECK(t_placement_origins_by(0, &box, nullptr, 0, &out) == KILN_OK && out.ok && !out.total);
    ++service_step;
    answer = KILN_WORLD_ORIGIN_OCCUPIED;
    CHECK(t_placement_origins_by(0, &box, nullptr, 0, &out) == KILN_OK && out.ok && out.total == 1);
    ++service_step;
    answer = KILN_WORLD_ORIGIN_BUDGET;
    CHECK(t_placement_origins_by(0, &box, nullptr, 0, &out) == KILN_OK && !out.ok &&
          std::string(out.reason.ptr, out.reason.len) == "BudgetExceeded" && !legacy_called);
    ++service_step;
    answer = KILN_WORLD_ORIGIN_LIMIT;
    visited_count = 0;
    CHECK(t_placement_origins_by(0, &box, nullptr, 0, &out) == KILN_OK && !out.ok &&
          std::string(out.reason.ptr, out.reason.len) == "OriginScanLimit" && !legacy_called);
    ++service_step;
    answer = KILN_WORLD_ORIGIN_UNREADABLE;
    visited_count = 12984;
    CHECK(t_placement_origins_by(0, &box, nullptr, 0, &out) == KILN_OK && !out.ok &&
          std::string(out.reason.ptr, out.reason.len) == "OriginUnreadable" && !legacy_called);
    // Strict Gate frame budget at >20k visited entries: named mod owner is charged and refused FrameBudget,
    // while owner 0 (Kiln's own rider-recovery safety queries) is uncharged and succeeds.
    static uint32_t last_reads = 0;
    static KilnOwner last_owner = 0;
    const auto old_charge = fake_gate.frame_charge;
    fake_gate.frame_charge = [](KilnOwner owner, uint32_t world_kind, uint32_t reads) -> KilnResult {
        CHECK(world_kind == KILN_WORLD_SERVER);
        last_owner = owner;
        last_reads = reads;
        ++gate_charges;
        return gate_answer;
    };
    const int charges_before = gate_charges;
    answer = KILN_WORLD_ORIGIN_CLEAR;
    visited_count = 22498;
    gate_answer = KILN_ERR_UNAVAILABLE;
    ++service_step;
    CHECK(t_placement_origins_by(7, &box, nullptr, 0, &out) == KILN_OK && !out.ok &&
          std::string(out.reason.ptr, out.reason.len) == "FrameBudget" &&
          gate_charges == charges_before + 1 && last_owner == 7 && last_reads == 22498);
    ++service_step;
    CHECK(t_placement_origins_by(0, &box, nullptr, 0, &out) == KILN_OK && out.ok && !out.total &&
          gate_charges == charges_before + 1);
    gate_answer = KILN_OK;
    visited_count = 12984;
    fake_gate.frame_charge = old_charge;
    ++service_step;
    returned = KILN_ERR_UNAVAILABLE;
    CHECK(t_placement_origins_by(0, &box, nullptr, 0, &out) == KILN_OK && out.ok && out.total == 1 && legacy_called);
    service_api.service = old_lookup;
    g_world = &service_world;
}

static void test_placement_volume_budget() {
    service_start(kRayMinLengthBits);
    ++service_step;
    service_world.in_program = [] { return world_in_program; };
    const KilnQueryEntityRequest box{sizeof box, KILN_QUERY_SHAPE_BOX, {1, 10, 1}, {0.5, 1, 0.5}, 0, 0, 0};
    KilnQueryEntityResult out{};
    out.size = sizeof out;
    auto reason = [&] { return std::string(out.reason.ptr, out.reason.len); };
    gate_answer = KILN_ERR_UNAVAILABLE;
    const KilnEntity excluded = 1;
    CHECK(t_placement_volume_by(7, 0, &box, &excluded, 1, 2, &out) == KILN_OK && !out.ok &&
          reason() == "EntityLifetimeUnverified");
    const int charges_before = gate_charges;
    CHECK(t_placement_volume_by(7, 0, &box, nullptr, 0, 2, &out) == KILN_OK && !out.ok && reason() == "FrameBudget" &&
          gate_charges == charges_before + 1);
    // Owner 0 (Kiln's own rider-recovery safety queries) skips Gate frame_charge even while strict budget refuses,
    // and still has a 1/step placement volume quota.
    CHECK(t_placement_volume_by(0, 0, &box, nullptr, 0, 2, &out) == KILN_OK && !out.ok &&
          reason() == "ColliderQueryUnavailable" && gate_charges == charges_before + 1);
    CHECK(t_placement_volume_by(0, 0, &box, nullptr, 0, 2, &out) == KILN_OK && !out.ok && reason() == "BudgetExceeded");
    ++service_step;
    gate_answer = KILN_OK;
    CHECK(t_placement_volume_by(7, 0, &box, nullptr, 0, 2, &out) == KILN_OK && !out.ok && reason() == "ColliderQueryUnavailable");
    CHECK(t_placement_volume_by(7, 0, &box, nullptr, 0, 2, &out) == KILN_OK && !out.ok && reason() == "BudgetExceeded");
    // The rescue's slot is its own: a flyer's check and a rescue's check in one step both get an answer, in either
    // order. All other callers (flight, pets, mods) share the other one. The slots outlive service_start, so these steps
    // are kept away from the ones the other tests use.
    service_step += 1000;
    CHECK(t_placement_volume_by(7, 0, &box, nullptr, 0, 2, &out) == KILN_OK && reason() == "ColliderQueryUnavailable");
    CHECK(t_placement_volume_by(0, 0, &box, nullptr, 0, 2, &out) == KILN_OK && reason() == "ColliderQueryUnavailable");
    CHECK(t_placement_volume_by(9, 0, &box, nullptr, 0, 2, &out) == KILN_OK && reason() == "BudgetExceeded");
    CHECK(t_placement_volume_by(0, 0, &box, nullptr, 0, 2, &out) == KILN_OK && reason() == "BudgetExceeded");
    ++service_step;
    CHECK(t_placement_volume_by(0, 0, &box, nullptr, 0, 2, &out) == KILN_OK && reason() == "ColliderQueryUnavailable");
    CHECK(t_placement_volume_by(7, 0, &box, nullptr, 0, 2, &out) == KILN_OK && reason() == "ColliderQueryUnavailable");
}

static void test_placement_voxel_coverage_with_unknown_collider_residency() {
    service_start(kRayMinLengthBits);
    service_step += 2;
    service_world.in_program = [] { return world_in_program; };
    collider_result = {true, false, nullptr};
    service_build = {};
    service_build.header = {sizeof service_build, KILN_BUILD_VERSION};
    service_build.status = [](KilnBuildStatus* out) -> KilnResult {
        out->read = out->world = 1;
        return KILN_OK;
    };
    service_build.grid = [](KilnBuildGrid* out) -> KilnResult {
        out->level = 6;
        out->cell_size = 0.5;
        out->block = 8;
        out->cells_max[0] = out->cells_max[1] = out->cells_max[2] = 32;
        out->tile_cells[0] = out->tile_cells[1] = 16;
        out->tiles[0] = out->tiles[1] = 2;
        return KILN_OK;
    };
    service_build.terrain_budget_reserve = [](uint32_t, uint32_t) -> KilnResult { return KILN_OK; };
    service_build.terrain_budget_charge = [](double) {};
    service_build.read = [](const int32_t*, const uint32_t*, KilnVoxel* out, size_t count) -> KilnResult {
        std::fill_n(out, count, KILN_VOXEL_AIR);
        return KILN_OK;
    };
    const KilnQueryEntityRequest box{sizeof box, KILN_QUERY_SHAPE_BOX, {1, 10, 1}, {0.5, 1, 0.5}, 0, 0, 0};
    KilnQueryEntityResult out{sizeof out, 0, {}, 0, 0};
    CHECK(t_placement_volume_by(0, 0, &box, nullptr, 0, 3, &out) == KILN_OK && !out.ok && out.total == 0);
    CHECK(std::string(out.reason.ptr, out.reason.len) == "ColliderResidencyUnverified");
    CHECK(out.written == 1);  // complete voxel coverage only
    ++service_step;
    collider_resident = true;
    // Without qualified/queries.collider_registration (no build has one), a resident clear physics check gives the
    // engine's answer (written == 3, ok == 1) and notes RegisteredCollidersOnly so callers know what it can miss.
    service_feature_off = "qualified/queries.collider_registration";
    CHECK(t_placement_volume_by(0, 0, &box, nullptr, 0, 3, &out) == KILN_OK && out.ok && !out.total && out.written == 3);
    CHECK(std::string(out.reason.ptr, out.reason.len) == "RegisteredCollidersOnly");
    service_feature_off.clear();
    ++service_step;
    CHECK(t_placement_volume_by(0, 0, &box, nullptr, 0, 3, &out) == KILN_OK && out.ok && !out.total && out.written == 3);
    CHECK(std::string(out.reason.ptr, out.reason.len) == "RegisteredCollidersOnly");
    ++service_step;
    // Voxels-only check carries no collider advisory note.
    CHECK(t_placement_volume_by(0, 0, &box, nullptr, 0, 1, &out) == KILN_OK && out.ok && !out.total && out.written == 1);
    CHECK(out.reason.len == 0);
    ++service_step;
    lose_residency = true;
    CHECK(t_placement_volume_by(0, 0, &box, nullptr, 0, 3, &out) == KILN_OK && !out.ok && !out.total && out.written == 1);
    CHECK(std::string(out.reason.ptr, out.reason.len) == "ColliderResidencyUnverified");
    lose_residency = false;
}

// 33.x (api-geometry): coverage probes every terrain cell on one step and never reports resident on a missing reading;
static void test_cell_coverage() {
    service_start(kRayMinLengthBits);
    ++service_step;
    service_world.in_program = [] { return world_in_program; };
    KilnQueryCoverage c{};
    c.size = sizeof c;
    auto why = [&] { return std::string(c.reason.ptr, c.reason.len); };
    const KilnVec3 lo{100, 10, 100}, hi{300, 20, 140};  // terrain cells x 0..2, z 0..1: six probes
    CHECK(t_coverage(0, &hi, &lo, &c) == KILN_ERR_INVALID_ARGUMENT);
    const KilnVec3 bad{NAN, 0, 0};
    CHECK(t_coverage(0, &bad, &hi, &c) == KILN_ERR_INVALID_ARGUMENT);
    collider_resident = false;
    CHECK(t_coverage(0, &lo, &hi, &c) == KILN_OK && !c.resident && why() == "NotResident" && c.cells == 0);
    collider_resident = true;
    CHECK(t_coverage(0, &lo, &hi, &c) == KILN_OK && c.resident && c.cells == 6 && why().empty());
    CHECK(t_coverage(1, &lo, &hi, &c) == KILN_OK && !c.resident && why() == "RealmUnavailable");
    const KilnVec3 out_lo{-1, 0, 0};
    CHECK(t_coverage(0, &out_lo, &hi, &c) == KILN_OK && !c.resident && why() == "OutOfGrid");
    service_feature_off = "qualified/queries.collider_residency";
    CHECK(t_coverage(0, &lo, &hi, &c) == KILN_OK && !c.resident && why() == "ResidencyUnverified");
    service_feature_off.clear();
    lose_residency = true;  // the second probe is not resident
    CHECK(t_coverage(0, &lo, &hi, &c) == KILN_OK && !c.resident && why() == "NotResident" && c.cells == 1);
    lose_residency = false;
    collider_resident = true;
    world_in_program = true;
    CHECK(t_coverage(0, &lo, &hi, &c) == KILN_ERR_WRONG_THREAD && why() == "InsideProgram");
    world_in_program = false;

    collider_resident = false;  // the fixture's default for the tests after this one
    lose_residency = false;
}

// ---- paths -----------------------------------------------------------------------------------------------------------

static std::vector<RawPoint> route(std::initializer_list<std::array<float, 3>> pts, uint8_t move = 0) {
    std::vector<RawPoint> v;
    for (auto& p : pts) v.push_back(RawPoint{p[0], p[1], p[2], move, {}});
    return v;
}

static void test_path_classify() {
    const double target[3] = {10, 0, 0};
    // found: walking points, the last within 1.5 m (XZ) and 3 m (Y) of the target; length is along the points
    auto walk = route({{0, 0, 0}, {5, 0, 0}, {9, 2.9f, 0}});
    PathOutcome o = classify(1, 3, true, walk, target);
    CHECK(o.status == KQ_FOUND && o.ok && o.reaches && o.points.size() == 3 && o.length > 9.9 && o.length < 10.0 && std::strlen(o.reason) == 0);
    // the same route ending elsewhere is partial: ok, and not reaching
    const double far[3] = {20, 0, 0};
    o = classify(1, 3, true, walk, far);
    CHECK(o.status == KQ_PARTIAL && o.ok && !o.reaches && o.points.size() == 3);
    const double high[3] = {9, 6, 0};  // near in XZ, 3.1 m above
    CHECK(classify(1, 3, true, walk, high).status == KQ_PARTIAL);
    // every game result that is no route, by its own word
    struct Row { uint8_t game; uint32_t status; const char* reason; };
    for (const Row& r : {Row{0, KQ_UNKNOWN, "NoEngineAnswer"}, Row{2, KQ_NO_PATH, "NoPathFound"}, Row{3, KQ_NO_PATH, "NoFreePath"}, Row{4, KQ_NO_PATH, "NoOccupiedPath"},
                         Row{5, KQ_NO_START, "NoStartNodeFound"}, Row{6, KQ_NO_TARGET, "NoTargetNodeFound"}, Row{7, KQ_ITERATION_LIMIT, "MaxIterationsReached"},
                         Row{8, KQ_OUT_OF_MEMORY, "OpenListOutOfMemory"}, Row{9, KQ_OUT_OF_MEMORY, "NodesOutOfMemory"}, Row{10, KQ_UNKNOWN, "UnknownGameResult"},
                         Row{255, KQ_UNKNOWN, "UnknownGameResult"}}) {
        o = classify(r.game, 3, true, walk, target);  // points that came with it are not a route
        CHECK(o.status == r.status && !o.ok && !o.reaches && o.points.empty() && o.length == 0 && std::strcmp(o.reason, r.reason) == 0);
    }
    o = classify(1, 0, false, {}, target);
    CHECK(o.status == KQ_MALFORMED && std::strcmp(o.reason, "EmptyFoundPath") == 0 && !o.ok);
    o = classify(1, 4097, false, {}, target);
    CHECK(o.status == KQ_MALFORMED && std::strcmp(o.reason, "MalformedPoints") == 0 && o.points.empty());
    o = classify(1, 3, false, {}, target);  // the array could not be read
    CHECK(o.status == KQ_MALFORMED && std::strcmp(o.reason, "MalformedPoints") == 0);
    auto nan = walk;
    nan[1].y = std::nanf("");
    CHECK(classify(1, 3, true, nan, target).status == KQ_MALFORMED);
    // a move that is not walking is never found, though the route ends on the target; its points stay for diagnosis
    auto jump = walk;
    jump[1].move = 2;
    o = classify(1, 3, true, jump, target);
    CHECK(o.status == KQ_UNSUPPORTED && !o.ok && !o.reaches && o.length == 0 && o.points.size() == 3 && o.points[1].raw_move == 2);
    auto odd = walk;
    odd[2].move = 77;
    CHECK(classify(1, 3, true, odd, target).status == KQ_UNSUPPORTED);
    // one point on the target is a route
    o = classify(1, 1, true, route({{10, 0, 0}}), target);
    CHECK(o.status == KQ_FOUND && o.length == 0);
}

static KilnQueryPathRequest request(double x = 3) {
    KilnQueryPathRequest r{};
    r.size = sizeof r;
    r.anchor = 2000;
    r.from = KilnVec3{0, 0, 0};
    r.to = KilnVec3{x, 0, 0};
    r.horizontal_space = 0.5;
    r.vertical_space = 2;
    r.max_iterations = 2000;
    return r;
}

static void test_path_params() {
    const std::array<int64_t, 10> layout{0x10, 0x1c, 0x48, 0x54, 0xbb, 0x36, 0xf4, 0xfc, 0x100, 0x104};
    CHECK(path_layout_supported(layout));
    auto reordered = layout;
    std::swap(reordered[8], reordered[9]);  // identical normalizer blocks can swap while every capture still resolves
    CHECK(!path_layout_supported(reordered));
    for (size_t i = 0; i < layout.size(); ++i) {
        auto moved = layout;
        ++moved[i];
        CHECK(!path_layout_supported(moved));
    }
    // GetPathQueryResult's out record per build (sigdb captures of its stores): 26430253 / 26430625 and 27054986
    PathResultLayout out;
    CHECK(path_result_layout(8, 0x20, 0x24, 0x28, &out) && out.count == 8 && out.counter == 0x20 && out.counter_size == 4 && out.result == 0x24);
    CHECK(path_result_layout(8, 0x20, 0x22, 0x28, &out) && out.count == 8 && out.counter == 0x20 && out.counter_size == 2 && out.result == 0x22);
    CHECK(!path_result_layout(8, 0x20, 0x23, 0x28, &out));  // no counter width a strategy stores
    CHECK(!path_result_layout(8, 0x20, 0x21, 0x28, &out));
    CHECK(!path_result_layout(8, 0x20, 0x20, 0x28, &out));
    CHECK(!path_result_layout(8, 0x1e, 0x22, 0x28, &out));  // inside the auxiliary count
    CHECK(!path_result_layout(8, 0x22, 0x26, 0x28, &out));  // a u32 counter at an odd half
    CHECK(!path_result_layout(0x10, 0x20, 0x24, 0x28, &out));
    CHECK(!path_result_layout(8, 0x24, 0x28, 0x28, &out));  // past Kiln's buffer
    CHECK(path_result_layout(8, 0x24, 0x28, 0x30, &out));
    PathParams p;
    CHECK(path_params(request(), &p) && p.hspace == 1 && p.vspace == 4 && p.max_iterations == 2000 && !p.fallback && p.anchor == 2000 && p.target[0] == 3);
    CHECK(path_params(request(0), &p));      // the same point is a request (the game answers a same-start route)
    CHECK(path_params(request(200), &p));
    CHECK(path_params(request(200.5), &p));
    KilnQueryPathRequest r = request();
    r.to.y = std::nan("");
    CHECK(!path_params(r, &p));
    r = request();
    r.horizontal_space = -0.1;
    CHECK(!path_params(r, &p));
    r.horizontal_space = 16.5;
    CHECK(path_params(r, &p));
    r = request();
    r.max_iterations = 0;
    CHECK(!path_params(r, &p));
    r.max_iterations = 65536;
    CHECK(path_params(r, &p));
    r = request();
    r.closest_fallback = 2;
    CHECK(!path_params(r, &p));
    r = request();
    r.anchor = 0;
    CHECK(!path_params(r, &p));
    r = request();
    r.closest_fallback = 1;
    r.horizontal_space = 0.75;  // rounded up to whole half metres
    CHECK(path_params(r, &p) && p.fallback && p.hspace == 2);
    CHECK(sizeof(KilnQueryPathRequest) == 80 && sizeof(KilnQueryPathAdmission) == 40 && sizeof(KilnQueryPathUpdate) == 88 && sizeof(KilnQueryPathPoint) == 32 &&
          sizeof(KilnQueriesApi) == 248 && offsetof(KilnQueriesApi, shroud_patches) == 240 && offsetof(KilnQueriesApi, placement_origins_by) == 176 && offsetof(KilnQueriesApi, placement_volume_by) == 184 &&
          offsetof(KilnQueriesApi, coverage) == 192 && offsetof(KilnQueriesApi, water_lakes) == 200 && offsetof(KilnQueriesApi, water_lake_set) == 208 &&
          offsetof(KilnQueriesApi, ray_usage) == 216 && offsetof(KilnQueriesApi, colliders_by) == 224 && offsetof(KilnQueriesApi, entities_with_by) == 232);
    CHECK(kTable.coverage == &t_coverage && kTable.water_lakes == &kq::t_water_lakes && kTable.water_lake_set == &kq::t_water_lake_set &&
          kTable.ray_usage == &t_ray_usage && kTable.colliders_by == &t_colliders_by && kTable.entities_with_by == &t_entities_with_by &&
          kTable.shroud_patches == &kq::t_shroud_patches && kTable.header.size == sizeof(KilnQueriesApi));
    CHECK(sizeof(KilnQueryRayUse) == 32 && sizeof(KilnQueryRayUsage) == 64);
    CHECK(sizeof(KilnQueryWaterLake) == 88 && sizeof(KilnQueryWaterLakesResult) == 40 &&
          sizeof(KilnQueryWaterLakeSetRequest) == 24 && sizeof(KilnQueryWaterLakeSetResult) == 120);
    // appended in 0.2.47: extended paths followed by directional doors
    CHECK(kTable.header.size == sizeof(KilnQueriesApi) && kTable.header.version == KILN_QUERIES_VERSION);
    CHECK(kTable.path_submit_ex == &kq::t_path_submit_ex && kTable.path_poll_ex == &kq::t_path_poll_ex);
    CHECK(kTable.door_bind == &kq::t_door_bind && kTable.door_state == &kq::t_door_state &&
          kTable.door_set == &kq::t_door_set && kTable.door_lock == &kq::t_door_lock &&
          kTable.door_release_owner == &kq::t_door_release_owner);
    // appended for kiln#142 G2: the playable area and the shroud (tests/ground_test.cpp drives them)
    CHECK(kTable.playable_bounds == &kq::t_playable_bounds && kTable.shroud_sample == &kq::t_shroud_sample);
    CHECK(offsetof(KilnQueriesApi, playable_bounds) == 160 && offsetof(KilnQueriesApi, shroud_sample) == 168);
    // appended in 0.2.0-dev.32.14: water
    CHECK(offsetof(KilnQueriesApi, water) == 72 && sizeof(KilnQueryWaterRequest) == 40 && sizeof(KilnQueryWaterResult) == 48);
    // appended in 0.2.0-dev.32.17: the water writes
    CHECK(offsetof(KilnQueriesApi, water_add) == 80 && offsetof(KilnQueriesApi, water_remove) == 88 && offsetof(KilnQueriesApi, water_clear_box) == 96);
    CHECK(sizeof(KilnQueryWaterWriteRequest) == 48 && sizeof(KilnQueryWaterBoxRequest) == 56 && sizeof(KilnQueryWaterWriteResult) == 80);
    // appended in 0.2.0-dev.32 (the Gate): the owner-taking ray and entity queries after path_retire
    CHECK(offsetof(KilnQueriesApi, ray_voxels_by) == 56 && offsetof(KilnQueriesApi, entities_by) == 64);
}

static void test_path_layout_refusal() {
    service_start(kRayMinLengthBits);
    ++service_step;
    path_feature_enabled = true;
    path_constants = {{"queries/query.start", 0x10}, {"queries/query.target", 0x1c}, {"queries/query.max_iterations", 0x48},
                      {"queries/query.moves", 0x54}, {"queries/job.realm", 0xbb}, {"queries/query.target_type", 0x36},
                      {"queries/query.start_search_v", 0xf4}, {"queries/query.target_search_v", 0xfc},
                      {"queries/query.space_h", 0x104}, {"queries/query.space_v", 0x100},  // reordered, still in bounds
                      {"queries/pathresult.count", 8}, {"queries/pathresult.counter", 0x20}, {"queries/pathresult.result", 0x24}};
    path_resolve();
    path_ready();
    CHECK(reported_rows.at("queries.path") == KILN_CAP_UNAVAILABLE);
    CHECK(reported_rows.at("queries.reachability") == KILN_CAP_UNAVAILABLE);
    auto r = request();
    KilnQueryPathAdmission a{};
    a.size = sizeof a;
    CHECK(t_path_submit(7, &r, &a) == KILN_ERR_UNAVAILABLE && !a.ok && game_calls == 0);
    path_feature_enabled = false;
    path_constants.clear();
}

static PathParams params() {
    PathParams p;
    path_params(request(), &p);
    p.stamp = 42;
    return p;
}

static KilnResult take(PathQueue& q, KilnOwner owner, KilnQueryPathUpdate* u, std::vector<KilnQueryPathPoint>* pts = nullptr, uint32_t capacity = 4096) {
    static KilnQueryPathPoint buffer[4096];
    uint32_t needed = 0;
    *u = KilnQueryPathUpdate{};
    u->size = sizeof *u;
    const KilnResult rc = q.poll(owner, u, buffer, capacity, &needed);
    if (rc == KILN_OK && pts) pts->assign(buffer, buffer + u->point_count);
    return rc;
}

static void test_legacy_poll_point_contract() {
    for (bool extended_consumer : {false,true}) {
        PathQueue q;uint64_t token=0;auto p=params();
        CHECK(q.submit(7,p,1,0,0,&token)==KQ_PENDING);
        uint32_t creates=0;q.next(token,1,&creates);q.created(token,99);
        PathOutcome answer;answer.status=KQ_FOUND;answer.ok=true;answer.reaches=true;answer.points.resize(5000);
        q.answered(token,1,answer);
        KilnQueryPathUpdate update{};update.size=sizeof update;uint32_t needed=0;
        KilnQueryPathPlan plan{};plan.size=sizeof plan;
        // Same admitted request: legacy clients keep their 4096-point contract; Ex can receive the whole route.
        if (!extended_consumer) {
            while(q.poll(7,&update,nullptr,0,&needed)==KILN_OK && !update.terminal) {}
            CHECK(update.terminal && update.status==KQ_TRUNCATED && !update.ok && !needed && !update.point_count && update.reason.len);
        } else {
            while(q.poll_ex(7,&update,&plan,nullptr,0,&needed)==KILN_OK && !update.terminal) {}
            CHECK(needed==5000);
            std::vector<KilnQueryPathStep> steps(needed);
            CHECK(q.poll_ex(7,&update,&plan,steps.data(),steps.size(),&needed)==KILN_OK);
            CHECK(update.terminal && update.ok && update.point_count==5000 && needed==5000);
        }
    }
}

static void test_path_queue() {
    const double target[3] = {3, 0, 0};
    PathQueue q;
    uint64_t t = 0;
    KilnQueryPathUpdate u{};
    const KilnOwner A = 7, B = 8;
    // admission: a token, and the first update waits
    CHECK(q.submit(A, params(), 1, 100, 0, &t) == KQ_PENDING && t == 1 && q.open() == 1 && q.queued(A) == 1);
    CHECK(take(q, A, &u) == KILN_OK && u.before == KQS_CREATED && u.after == KQS_QUEUED && u.status == KQ_PENDING && !u.terminal && u.request == 1 &&
          u.generation == 1 && u.anchor == 2000 && u.game_result == KILN_QUERY_PATH_NO_GAME_RESULT && u.point_count == 0 && u.sequence == 1);
    CHECK(take(q, A, &u) == KILN_ERR_NOT_FOUND);
    CHECK(take(q, B, &u) == KILN_ERR_NOT_FOUND);  // another owner's queue is not this one
    // the program: create (id 0 = the buffer was full, tried again), then searching, then an answer
    uint32_t creates = 0;
    PathQueue::Work w = q.next(1, 1, &creates);
    CHECK(w.op == PathQueue::Op::Create && w.check_identity && creates == 1);
    q.created(1, 0);
    CHECK(q.queued(A) == 0);
    w = q.next(1, 1, &creates);
    CHECK(w.op == PathQueue::Op::Create);
    q.created(1, 55);
    CHECK(take(q, A, &u) == KILN_OK && u.before == KQS_QUEUED && u.after == KQS_SEARCHING && !u.terminal);
    w = q.next(1, 1, &creates);
    CHECK(w.op == PathQueue::Op::Poll && w.game_id == 55);
    q.answered(1, 1, classify(1, 2, true, route({{0, 0, 0}, {3, 0, 0}}), target));
    // the terminal waits with its points; a buffer that is too small takes nothing
    uint32_t needed = 0;
    KilnQueryPathPoint small[1];
    u.size = sizeof u;
    CHECK(q.poll(A, &u, small, 1, &needed) == KILN_ERR_BUFFER_TOO_SMALL && needed == 2 && q.queued(A) == 1);
    // the game's query is destroyed whether or not anyone polled; the slot stays until both happened
    w = q.next(1, 1, &creates);
    CHECK(w.op == PathQueue::Op::Destroy && w.game_id == 55 && !w.check_identity);
    q.destroyed(1);
    CHECK(q.open() == 1);
    std::vector<KilnQueryPathPoint> pts;
    CHECK(take(q, A, &u, &pts) == KILN_OK && u.terminal && u.ok && u.status == KQ_FOUND && u.after == KQS_COMPLETED && u.before == KQS_SEARCHING && u.game_result == 1 &&
          u.reaches_target && u.point_count == 2 && pts.size() == 2 && pts[1].position.x == 3 && u.length == 3 && u.reason.len == 0 && u.steps == 3);
    CHECK(q.open() == 0);
    // polled first, destroyed later: the same
    CHECK(q.submit(A, params(), 1, 100, 0, &t) == KQ_PENDING && t == 2);
    q.next(2, 1, &creates);
    q.created(2, 56);
    q.answered(2, 2, classify(2, 0, false, {}, target));
    while (take(q, A, &u) == KILN_OK && !u.terminal) {}
    CHECK(u.terminal && !u.ok && u.status == KQ_NO_PATH && u.point_count == 0 && std::string(u.reason.ptr, u.reason.len) == "NoPathFound" && q.open() == 1);
    CHECK(q.next(2, 1, &creates).op == PathQueue::Op::Destroy);
    q.destroyed(2);
    CHECK(q.open() == 0);

    // No admission quota, even with results not polled yet: cross the former 8/32 limits.
    PathQueue full;
    for (int i = 0; i < 8; ++i) CHECK(full.submit(A, params(), 1, 100, 0, &t) == KQ_PENDING);
    CHECK(full.submit(A, params(), 1, 100, 0, &t) == KQ_PENDING && full.queued(A) == 9);
    for (KilnOwner o = 20; o < 23; ++o)
        for (int i = 0; i < 8; ++i) CHECK(full.submit(o, params(), 1, 100, 0, &t) == KQ_PENDING);
    CHECK(full.open() == 33 && full.submit(99, params(), 1, 100, 0, &t) == KQ_PENDING);
    // No create quota: the game command buffer decides which creates fit.
    creates = 0;
    int made = 0;
    for (uint64_t token : full.tokens(1))
        if (full.next(token, 1, &creates).op == PathQueue::Op::Create) {
            ++made;
            full.created(token, 0);  // this fake update's Create attempts were refused
        }
    CHECK(made == 34 && creates == 34);
    // a cancelled request frees its slot once its terminal is polled (it never had a game query)
    CHECK(full.cancel(A, 1) == KILN_OK && full.cancel(A, 1) == KILN_ERR_NOT_FOUND && full.cancel(B, 2) == KILN_ERR_NOT_FOUND && full.cancel(A, 999) == KILN_ERR_NOT_FOUND);
    CHECK(full.submit(A, params(), 1, 100, 0, &t) == KQ_PENDING);  // the terminal is not polled yet
    int terminals = 0;
    while (take(full, A, &u) == KILN_OK)
        if (u.terminal) {
            ++terminals;
            CHECK(u.request == 1 && u.status == KQ_CANCELLED && u.after == KQS_CANCELLED && std::string(u.reason.ptr, u.reason.len) == "Cancelled");
        }
    CHECK(terminals == 1 && full.open() == 34 && full.submit(A, params(), 1, 100, 0, &t) == KQ_PENDING);

    // the deadline: 10 s and 150 steps, both; one terminal only
    PathQueue late;
    auto timed=params(); timed.timeout_ns=kPathDeadlineNs; timed.timeout_steps=kPathDeadlineSteps;
    CHECK(late.submit(A, timed, 1, 100, 1'000, &t) == KQ_PENDING);
    late.deadlines(1, 250, 5'000'000'000ull);                      // the steps passed, the time did not
    late.deadlines(1, 249, 20'000'000'000ull);                     // the time passed, the steps did not
    CHECK(late.queued(A) == 1);
    late.deadlines(1, 250, 10'000'001'000ull);
    late.deadlines(1, 251, 11'000'000'000ull);
    CHECK(late.queued(A) == 2);
    take(late, A, &u);
    CHECK(take(late, A, &u) == KILN_OK && u.terminal && u.status == KQ_TIMED_OUT && u.after == KQS_TIMED_OUT && late.open() == 0);
    CHECK(late.cancel(A, t) == KILN_ERR_NOT_FOUND);

    // a request that ended while its create was on the way still has its game query destroyed
    PathQueue race;
    race.submit(A, params(), 1, 100, 0, &t);
    creates = 0;
    race.next(t, 1, &creates);
    race.cancel(A, t);
    race.created(t, 77);
    w = race.next(t, 1, &creates);
    CHECK(w.op == PathQueue::Op::Destroy && w.game_id == 77);
    CHECK(race.queued(A) == 2);  // created->queued and the cancel: no "searching" after the end
    // Retirement can race the unlocked Create call before its id is known. Keep the slot until that call returns.
    PathQueue retiring_create;
    retiring_create.submit(A, params(), 1, 100, 0, &t);
    creates = 0;
    CHECK(retiring_create.next(t, 1, &creates).op == PathQueue::Op::Create);
    retiring_create.retire(A);
    retiring_create.created(t, 78);
    w = retiring_create.next(t, 1, &creates);
    CHECK(w.op == PathQueue::Op::Destroy && w.game_id == 78);
    retiring_create.destroyed(t);
    CHECK(retiring_create.open() == 0);
    // A concurrent consumer can take a cancellation terminal during Create too.
    PathQueue consumed_create;
    consumed_create.submit(A, params(), 1, 100, 0, &t);
    creates = 0;
    consumed_create.next(t, 1, &creates);
    consumed_create.cancel(A, t);
    while (take(consumed_create, A, &u) == KILN_OK) {}
    consumed_create.created(t, 79);
    w = consumed_create.next(t, 1, &creates);
    CHECK(w.op == PathQueue::Op::Destroy && w.game_id == 79);
    consumed_create.destroyed(t);
    CHECK(consumed_create.open() == 0);
    PathQueue refused_create;
    refused_create.submit(A, params(), 1, 100, 0, &t);
    creates = 0;
    refused_create.next(t, 1, &creates);
    refused_create.retire(A);
    refused_create.created(t, 0);
    CHECK(refused_create.open() == 0);
    PathQueue closed_create;
    closed_create.submit(A, params(), 1, 100, 0, &t);
    creates = 0;
    closed_create.next(t, 1, &creates);
    closed_create.world_closed(1);
    while (take(closed_create, A, &u) == KILN_OK) {}
    closed_create.created(t, 80);  // the old-world call returned after its world was closed
    CHECK(closed_create.open() == 0 && closed_create.tokens(2).empty());
    // the anchor went
    race.submit(A, params(), 1, 100, 0, &t);
    race.owner_gone(t);
    race.owner_gone(t);
    int gone = 0;
    while (take(race, A, &u) == KILN_OK) gone += u.terminal && u.status == KQ_OWNER_GONE && u.after == KQS_CANCELLED;
    CHECK(gone == 1);

    // retire: the queue is dropped, later calls are refused, and the game's query is still destroyed
    PathQueue gone_owner;
    gone_owner.submit(A, params(), 1, 100, 0, &t);
    creates = 0;
    gone_owner.next(t, 1, &creates);
    gone_owner.created(t, 90);
    gone_owner.retire(A);
    gone_owner.retire(A);
    CHECK(take(gone_owner, A, &u) == KILN_ERR_REVOKED && gone_owner.cancel(A, t) == KILN_ERR_REVOKED && gone_owner.submit(A, params(), 1, 100, 0, &t) == KQ_OWNER_RETIRED);
    CHECK(gone_owner.open() == 1);
    w = gone_owner.next(1, 1, &creates);
    CHECK(w.op == PathQueue::Op::Destroy && w.game_id == 90);
    gone_owner.destroyed(1);
    CHECK(gone_owner.open() == 0 && gone_owner.owners().empty());

    // the world closes: what waits ends WorldClosed, a result nobody polled yet becomes WorldClosed, and no game query of
    // that world is ever destroyed in another
    PathQueue closing;
    uint64_t done = 0, pending = 0;
    closing.submit(A, params(), 1, 100, 0, &done);
    closing.submit(A, params(), 1, 100, 0, &pending);
    creates = 0;
    closing.next(done, 1, &creates);
    closing.created(done, 5);
    closing.answered(done, 1, classify(1, 1, true, route({{3, 0, 0}}), target));
    closing.next(pending, 1, &creates);
    closing.created(pending, 6);
    closing.world_closed(1);
    CHECK(closing.tokens(1).empty() || closing.next(done, 1, &creates).op == PathQueue::Op::None);
    int closed = 0, found = 0;
    while (take(closing, A, &u) == KILN_OK)
        if (u.terminal) {
            closed += u.status == KQ_WORLD_CLOSED && !u.ok && u.point_count == 0 && u.after == KQS_CANCELLED;
            found += u.status == KQ_FOUND;
        }
    CHECK(closed == 2 && found == 0 && closing.open() == 0);
    CHECK(take(closing, A, &u) == KILN_ERR_NOT_FOUND);  // polling still works with no world
    // the next world's requests are its own
    CHECK(closing.submit(A, params(), 2, 400, 0, &t) == KQ_PENDING && closing.tokens(1).empty() && closing.tokens(2).size() == 1);

    // a fault in the game: everything pending is refused once, and the program gets no more work
    PathQueue dead;
    dead.submit(A, params(), 1, 100, 0, &t);
    dead.fail_all("GameCallFault");
    CHECK(dead.dead() && dead.tokens(1).empty());
    take(dead, A, &u);
    CHECK(take(dead, A, &u) == KILN_OK && u.terminal && u.status == KQ_REFUSED && std::string(u.reason.ptr, u.reason.len) == "GameCallFault" && dead.open() == 0);
}

// ---- water (since 0.2.0-dev.32.14) -------------------------------------------------------------------------------------

using WaterUpdateFn = void (*)(void*, void*);
static const uintptr_t kServer = 0x800000, kResource = 0x900000;

static KilnQueryWaterResult water(double y, double rise, KilnResult want, KilnOwner owner = 0) {
    KilnQueryWaterRequest r{};
    r.size = sizeof r;
    r.at = {100, y, 200};
    r.max_rise = rise;
    KilnQueryWaterResult out{};
    out.size = sizeof out;
    CHECK(t_water(owner, &r, &out) == want);
    return out;
}
static std::string why(const KilnQueryWaterResult& r) { return std::string(r.reason.ptr, r.reason.len); }

// the game's update: kiln.queries' hook runs first and then this, its original
static KilnQueryWaterWriteResult add(double x, double y, double z, double radius, uint32_t units, KilnResult want, uint32_t flags = 0);
static void fake_update(void*, void*) {
    ++water_update_calls;
    if (write_in_update) CHECK(std::string(add(10, 20, 30, 1, 256, KILN_ERR_WRONG_THREAD).reason.ptr) == "InsideProgram");
    if (water_reenter) {
        const auto r = water(10, 0, KILN_ERR_WRONG_THREAD);  // the update is mid-step
        CHECK(why(r) == "InsideProgram");
    }
}

static void water_start(int64_t sim) {
    water_hook_installed = false;
    water_hook_target = 0;
    water_update_calls = water_calls = 0;
    water_fault = water_reenter = false;
    water_surface = 11.3;
    water_sim = sim;
    service_start(kRayMinLengthBits);
    ++service_step;  // past the world's first Pre
    g_mem[kServer].assign(0x200, 0);
    poke<uintptr_t>(kServer, 0x1a8, kResource);
}
static void update_once() {
    (void)kiln::gate::functions::queries::waterServerUpdate::invoke_for_test(reinterpret_cast<void*>(kServer), nullptr);
}

static void test_water() {
    // the constant did not resolve: water is off, the game untouched
    water_start(-1);
    CHECK(!water_hook_installed);
    water(10, 4, KILN_ERR_UNAVAILABLE);
    water_start(0x1a8);
    CHECK(water_hook_installed && water_hook_target == 0x600000);
    // the arguments are checked first, then the thread
    water(NAN, 1, KILN_ERR_INVALID_ARGUMENT);
    water(10, -1, KILN_ERR_INVALID_ARGUMENT);
    water(10, 3e9, KILN_ERR_INVALID_ARGUMENT);  // the search must stay in the game's coordinate range
    water(10, 32, KILN_OK);  // no Kiln-side rise limit (the world is not ready yet)
    water(2147483640.0, 16, KILN_ERR_INVALID_ARGUMENT);  // the top of the search is out of range
    service_tick = false;
    water(10, 1, KILN_ERR_WRONG_THREAD);
    service_tick = true;
    // before the game's update ran in this world: nothing is known, the game is not asked
    auto r = water(10, 4, KILN_OK);
    CHECK(!r.ok && why(r) == "WorldNotReady" && water_calls == 0);
    update_once();
    CHECK(water_update_calls == 1);
    // the surface 1.3 m above: wet, its depth within a halving step (1/1024 m)
    r = water(10, 4, KILN_OK);
    CHECK(r.ok && r.wet && r.surface && r.depth <= 1.3 && 1.3 - r.depth < 0.002 && r.probes == 15 && water_calls == 15);
    CHECK(water_resource_seen == kResource);
    r = water(12, 4, KILN_OK);  // above the surface: dry, one test
    CHECK(r.ok && !r.wet && !r.surface && r.depth == 0 && r.probes == 1);
    r = water(10, 0, KILN_OK);  // no rise asked: whether it is wet only
    CHECK(r.ok && r.wet && !r.surface && r.depth == 0 && r.probes == 1);
    water_surface = 100;  // deeper than the reach
    r = water(10, 2, KILN_OK);
    CHECK(r.ok && r.wet && !r.surface && r.depth == 2);
    // the tick thread is not the update's: refused, not read
    g_stub_thread_id = 2;
    const int before = water_calls;
    r = water(10, 1, KILN_OK);
    CHECK(!r.ok && why(r) == "OtherThread" && water_calls == before);
    g_stub_thread_id = 1;
    // inside the update itself
    water_reenter = true;
    update_once();
    water_reenter = false;
    // no step budget (the old 4096 tests a step is gone): 1000 deep questions in one step, 65,000 tests, all answered
    int answered = 0;
    uint64_t probes = 0;
    const int tests_before = water_calls;
    for (int i = 0; i < 1000; ++i) {
        r = water(10, KILN_QUERY_WATER_MAX_RISE, KILN_OK);
        if (!r.ok) break;
        ++answered, probes += r.probes;
    }
    CHECK(answered == 1000 && probes == 1000u * 65u && water_calls - tests_before == 65000);
    // the owner's strict frame budget: refused before the game is asked
    gate_answer = KILN_ERR_UNAVAILABLE;
    const int calls = water_calls;
    r = water(10, 1, KILN_OK, 7);
    CHECK(!r.ok && why(r) == "FrameBudget" && water_calls == calls);
    gate_answer = KILN_OK;
    // no simulation yet in the server: not ready
    poke<uintptr_t>(kServer, 0x1a8, 0);
    CHECK(why(water(10, 1, KILN_OK)) == "WorldNotReady");
    poke<uintptr_t>(kServer, 0x1a8, kResource);
    // the world stops: its server is forgotten until the next world's update
    KilnWorldEvent stop{sizeof stop, KILN_WORLD_STOPPING, KILN_WORLD_SERVER, service_session, 0x700000};
    on_world(&stop, nullptr);
    CHECK(why(water(10, 1, KILN_OK)) == "WorldNotReady");
    // a fault in the game's test: off for the process, the row says so
    water_start(0x1a8);
    update_once();
    water_fault = true;
    water(10, 4, KILN_ERR_UNAVAILABLE);
    CHECK(reported_rows.at("queries.water") == KILN_CAP_UNAVAILABLE);
    water_fault = false;
    water(10, 4, KILN_ERR_UNAVAILABLE);
    water_sim = -1;
}

// ---- water writes (since 0.2.0-dev.32.17) -----------------------------------------------------------------------------

static const uintptr_t kSim = 0xa00000;

static KilnQueryWaterWriteResult add(double x, double y, double z, double radius, uint32_t units, KilnResult want, uint32_t flags) {
    KilnQueryWaterWriteRequest r{};
    r.size = sizeof r;
    r.flags = flags;
    r.at = {x, y, z};
    r.radius = radius;
    r.units = units;
    KilnQueryWaterWriteResult out{};
    out.size = sizeof out;
    CHECK(t_water_add(5, &r, &out) == want);
    return out;
}
static KilnQueryWaterWriteResult remove_water(double radius, uint32_t units, KilnResult want, uint32_t flags = 0) {
    KilnQueryWaterWriteRequest r{};
    r.size = sizeof r;
    r.flags = flags;
    r.at = {10, 20, 30};
    r.radius = radius;
    r.units = units;
    KilnQueryWaterWriteResult out{};
    out.size = sizeof out;
    CHECK(t_water_remove(5, &r, &out) == want);
    return out;
}
static KilnQueryWaterWriteResult clear(KilnVec3 min, KilnVec3 max, KilnResult want) {
    KilnQueryWaterBoxRequest r{};
    r.size = sizeof r;
    r.min = min;
    r.max = max;
    KilnQueryWaterWriteResult out{};
    out.size = sizeof out;
    CHECK(t_water_clear_box(5, &r, &out) == want);
    return out;
}
static std::string why(const KilnQueryWaterWriteResult& r) { return std::string(r.reason.ptr, r.reason.len); }
static int game_writes() { return in_area_calls + add_calls + remove_calls + clear_calls; }

// The writes' sigdb names (server 27054986's values), the reader's when `reader`; the area: origin (40, -20, 60) cells,
// size (200, 100, 300) cells of 0.5 m = world x -20..80, y 10..60, z -30..120.
static void write_start(bool names, const char* off = "", void (*tweak)() = nullptr) {
    write_symbols.clear();
    write_constants.clear();
    if (names) {
        write_symbols = {{"queries/WaterAdd", 0x610000}, {"queries/WaterRemove", 0x620000}, {"queries/WaterClearBox", 0x630000},
                         {"queries/WaterInArea", 0x640000}, {"queries/WaterCellSize", kCell}};
        write_constants = {{"queries/water.origin", 0x84}, {"queries/water.origin_z", 0x8c}, {"queries/water.size", 0x60},
                           {"queries/water.size_z", 0x68}, {"queries/water.add_added", 8}};
    }
    if (tweak) tweak();
    in_area_calls = add_calls = remove_calls = clear_calls = 0;
    in_area_answer = true;
    write_fault = write_in_update = false;
    add_error = 0, add_added = 0, remove_answer = 0;
    // a world change: the last test's server is forgotten (the service forgets it when a world stops)
    KilnWorldEvent stop{sizeof stop, KILN_WORLD_STOPPING, KILN_WORLD_SERVER, service_session, 0x700000};
    on_world(&stop, nullptr);
    start_feature_off = off;
    water_start(0x1a8);
    start_feature_off.clear();
    g_mem[kResource].assign(8, 0);
    poke<uintptr_t>(kResource, 0, kSim);
    g_mem[kSim].assign(0x100, 0);
    poke<int32_t>(kSim, 0x84, 40), poke<int32_t>(kSim, 0x88, -20), poke<int32_t>(kSim, 0x8c, 60);
    poke<uint32_t>(kSim, 0x60, 200), poke<uint32_t>(kSim, 0x64, 100), poke<uint32_t>(kSim, 0x68, 300);
}

static void test_water_writes() {
    // ---- off: no names, the feature off, the cell size unreadable: the game is never called -----------------------------
    write_start(false);
    update_once();
    CHECK(add(10, 20, 30, 1, 256, KILN_ERR_UNAVAILABLE).status == 0 && remove_water(1, 256, KILN_ERR_UNAVAILABLE).ok == 0);
    clear({0, 20, 0}, {10, 30, 10}, KILN_ERR_UNAVAILABLE);
    CHECK(game_writes() == 0 && water(10, 0, KILN_OK).ok);  // the reader is untouched
    write_start(true, "queries.water_write");
    update_once();
    add(10, 20, 30, 1, 256, KILN_ERR_UNAVAILABLE);
    CHECK(game_writes() == 0 && water(10, 0, KILN_OK).ok);
    write_start(true, "", [] { write_constants.erase("queries/water.size_z"); });  // one capture short
    update_once();
    add(10, 20, 30, 1, 256, KILN_ERR_UNAVAILABLE);
    write_start(true, "", [] { write_symbols.erase("queries/WaterCellSize"); });
    update_once();
    add(10, 20, 30, 1, 256, KILN_ERR_UNAVAILABLE);
    write_start(true, "", [] { write_constants["queries/water.add_added"] = 61; });  // past Kiln's scratch for Add's result
    update_once();
    add(10, 20, 30, 1, 256, KILN_ERR_UNAVAILABLE);
    CHECK(game_writes() == 0 && reported_rows.empty());
    cell_present = false;
    write_start(true);
    update_once();
    add(10, 20, 30, 1, 256, KILN_ERR_UNAVAILABLE);
    CHECK(reported_rows.at("queries.water_write") == KILN_CAP_UNAVAILABLE && !reported_rows.contains("queries.water") && game_writes() == 0);
    cell_present = true;
    cell_value = 0;  // not a size
    write_start(true);
    add(10, 20, 30, 1, 256, KILN_ERR_UNAVAILABLE);
    cell_value = 0.5f;
    CHECK(game_writes() == 0);

    // ---- the writes without the reader: the update's hook still goes in ---------------------------------------------------
    write_start(true, "queries.water");
    CHECK(water_hook_installed);
    water(10, 0, KILN_ERR_UNAVAILABLE);
    update_once();
    auto r = add(10, 20, 30, 1, 256, KILN_OK);
    CHECK(r.ok && r.status == KILN_QUERY_WATER_WRITE_DONE && add_calls == 1);

    // ---- on --------------------------------------------------------------------------------------------------------------
    write_start(true);
    // the numbers first (safety only, no caps): a radius not above 0 or without a float value, a NaN, no units, Add's
    // units past the i32 the game reports them in, the flags, a box's min above its max; nothing reaches the game
    add(10, 20, 30, 0, 256, KILN_ERR_INVALID_ARGUMENT);
    add(10, 20, 30, 1e300, 256, KILN_ERR_INVALID_ARGUMENT);
    add(10, 20, 30, NAN, 256, KILN_ERR_INVALID_ARGUMENT);
    add(10, 20, 30, 1, 0, KILN_ERR_INVALID_ARGUMENT);
    add(10, 20, 30, 1, static_cast<uint32_t>(INT32_MAX) + 1u, KILN_ERR_INVALID_ARGUMENT);
    add(NAN, 20, 30, 1, 256, KILN_ERR_INVALID_ARGUMENT);
    add(10, 20, 30, 1, 256, KILN_ERR_INVALID_ARGUMENT, 2);
    remove_water(1, 256, KILN_ERR_INVALID_ARGUMENT, KILN_QUERY_WATER_F_SPHERE);
    remove_water(INFINITY, 256, KILN_ERR_INVALID_ARGUMENT);
    clear({5, 20, 0}, {4, 30, 10}, KILN_ERR_INVALID_ARGUMENT);
    {
        KilnQueryWaterWriteRequest q{sizeof q, 0, {10, 20, 30}, 1, 256, 0};
        KilnQueryWaterWriteResult small{};
        small.size = sizeof small - 8;
        CHECK(t_water_add(5, &q, &small) == KILN_ERR_INVALID_ARGUMENT && t_water_add(5, &q, nullptr) == KILN_ERR_INVALID_ARGUMENT);
        KilnQueryWaterWriteResult out{};
        out.size = sizeof out;
        CHECK(t_water_add(5, nullptr, &out) == KILN_ERR_INVALID_ARGUMENT && t_water_clear_box(5, nullptr, &out) == KILN_ERR_INVALID_ARGUMENT);
    }
    CHECK(game_writes() == 0);
    // the thread: not the tick thread; before the update ran (not ready, no call); inside the update; inside a program;
    // the update on another thread
    service_tick = false;
    r = add(10, 20, 30, 1, 256, KILN_ERR_WRONG_THREAD);
    CHECK(r.reason.len == 0);
    service_tick = true;
    r = add(10, 20, 30, 1, 256, KILN_OK);
    CHECK(!r.ok && r.status == KILN_QUERY_WATER_WRITE_NOT_READY && why(r) == "WorldNotReady");
    CHECK(clear({0, 20, 0}, {10, 30, 10}, KILN_OK).status == KILN_QUERY_WATER_WRITE_NOT_READY && game_writes() == 0);
    write_in_update = true;
    update_once();
    write_in_update = false;
    service_world.in_program = [] { return world_in_program; };
    world_in_program = 1;
    CHECK(why(add(10, 20, 30, 1, 256, KILN_ERR_WRONG_THREAD)) == "InsideProgram");
    CHECK(why(clear({0, 20, 0}, {10, 30, 10}, KILN_ERR_WRONG_THREAD)) == "InsideProgram");
    world_in_program = 0;
    g_stub_thread_id = 2;
    CHECK(why(remove_water(1, 256, KILN_ERR_WRONG_THREAD)) == "OtherThread");
    g_stub_thread_id = 1;
    CHECK(game_writes() == 0);
    // Add: InArea first, then the game's Add with what was asked
    add_added = 300;
    r = add(10.5, 20.25, -3, 2.5, 512, KILN_OK, KILN_QUERY_WATER_F_SPHERE);
    CHECK(r.ok && r.status == KILN_QUERY_WATER_WRITE_DONE && r.units == 300 && r.reason.len == 0 && in_area_calls == 1 && add_calls == 1);
    CHECK(last_position[0] == kq::water_fixed(10.5) && last_position[1] == kq::water_fixed(20.25) && last_position[2] == kq::water_fixed(-3));
    CHECK(last_units == 512 && last_radius == 2.5f && last_sphere == 1);
    r = add(10, 20, 30, 8, 256, KILN_OK);
    CHECK(r.ok && last_sphere == 0 && last_radius == 8.0f);
    // no cap: a large radius and amount reach the game as asked (the old 8 m and 262,144-unit caps are gone)
    r = add(10, 20, 30, 500, 10000000, KILN_OK);
    CHECK(r.ok && last_radius == 500.0f && last_units == 10000000u);
    r = add(10, 20, 30, 1, static_cast<uint32_t>(INT32_MAX), KILN_OK);
    CHECK(r.ok && last_units == static_cast<uint32_t>(INT32_MAX));
    add_error = 3, add_added = 0;  // the chunk is not active: the game asked for it
    r = add(10, 20, 30, 1, 256, KILN_OK);
    CHECK(!r.ok && r.status == KILN_QUERY_WATER_WRITE_NOT_LOADED && why(r) == "NotLoaded" && r.units == 0);
    add_error = 2;
    r = add(10, 20, 30, 1, 256, KILN_OK);
    CHECK(!r.ok && r.status == KILN_QUERY_WATER_WRITE_NO_MEMORY && why(r) == "OutOfMemory");
    add_error = 0;
    // outside the area: InArea only
    in_area_answer = false;
    const int adds = add_calls, removes = remove_calls;
    r = add(10, 20, 30, 1, 256, KILN_OK);
    CHECK(!r.ok && r.status == KILN_QUERY_WATER_WRITE_OUTSIDE && why(r) == "Outside" && add_calls == adds);
    CHECK(remove_water(1, 256, KILN_OK).status == KILN_QUERY_WATER_WRITE_OUTSIDE && remove_calls == removes);
    in_area_answer = true;
    // Remove: the units the game took (0 too: none there, or the chunk not active)
    remove_answer = 128;
    r = remove_water(0.25, 1024, KILN_OK);
    CHECK(r.ok && r.units == 128 && last_units == 1024 && last_radius == 0.25f && remove_calls == removes + 1);
    remove_answer = 0;
    r = remove_water(0.25, 1024, KILN_OK);
    CHECK(r.ok && r.units == 0);
    r = remove_water(9, UINT32_MAX, KILN_OK);  // past the old caps: the game gets it as asked
    CHECK(r.ok && last_radius == 9.0f && last_units == UINT32_MAX);
    // ClearBox: clamped to the area, what was cleared in the result
    r = clear({-50, 0, -40}, {10, 70, 30}, KILN_OK);
    CHECK(r.ok && clear_calls == 1 && r.min.x == -20 && r.min.y == 10 && r.min.z == -30 && r.max.x == 10 && r.max.y == 60 && r.max.z == 30);
    CHECK(last_box[0] == -20 && last_box[1] == 10 && last_box[2] == -30 && last_box[3] == 0 && last_box[4] == 10 && last_box[5] == 60 &&
          last_box[6] == 30 && last_box[7] == 0);
    r = clear({90, 20, 0}, {100, 30, 10}, KILN_OK);  // wholly past the area's end: the game would wrap its count
    CHECK(!r.ok && r.status == KILN_QUERY_WATER_WRITE_OUTSIDE && clear_calls == 1);
    // no cap on the box (the old 128 m one is gone): a huge box is the whole area, clamped
    r = clear({-1e6, -1e6, -1e6}, {1e6, 1e6, 1e6}, KILN_OK);
    CHECK(r.ok && clear_calls == 2 && r.min.x == -20 && r.max.x == 80 && r.min.y == 10 && r.max.y == 60);
    poke<uint32_t>(kSim, 0x68, 0);  // no area yet
    CHECK(clear({0, 20, 0}, {10, 30, 10}, KILN_OK).status == KILN_QUERY_WATER_WRITE_NOT_READY && clear_calls == 2);
    poke<uint32_t>(kSim, 0x68, 300);
    // no step budget (the old 256 calls a step is gone): 2000 writes in one step all reach the game, none is BUDGET
    const int adds0 = add_calls, removes0 = remove_calls, clears0 = clear_calls;
    int admitted = 0;
    for (int i = 0; i < 2000; ++i) {
        r = (i % 3 == 0) ? remove_water(1, 256, KILN_OK) : (i % 3 == 1) ? add(10, 20, 30, 1, 256, KILN_OK) : clear({0, 20, 0}, {10, 30, 10}, KILN_OK);
        if (!r.ok || r.status == KILN_QUERY_WATER_WRITE_BUDGET) break;
        ++admitted;
    }
    CHECK(admitted == 2000 && remove_calls - removes0 == 667 && add_calls - adds0 == 667 && clear_calls - clears0 == 666);
    // the world stops: not ready until the next world's update
    KilnWorldEvent stop{sizeof stop, KILN_WORLD_STOPPING, KILN_WORLD_SERVER, service_session, 0x700000};
    on_world(&stop, nullptr);
    CHECK(add(10, 20, 30, 1, 256, KILN_OK).status == KILN_QUERY_WATER_WRITE_NOT_READY);

    // ---- faults: this call says FAULT, every later one is off; the reader goes on --------------------------------------
    write_start(true);
    update_once();
    write_fault = true;
    r = add(10, 20, 30, 1, 256, KILN_OK);
    CHECK(!r.ok && r.status == KILN_QUERY_WATER_WRITE_FAULT && why(r) == "Faulted");
    CHECK(reported_rows.at("queries.water_write") == KILN_CAP_UNAVAILABLE && !reported_rows.contains("queries.water"));
    write_fault = false;
    add(10, 20, 30, 1, 256, KILN_ERR_UNAVAILABLE);
    clear({0, 20, 0}, {10, 30, 10}, KILN_ERR_UNAVAILABLE);
    CHECK(water(10, 0, KILN_OK).ok);
    // an Add answer Kiln does not know: off too
    write_start(true);
    update_once();
    add_error = 7;
    CHECK(add(10, 20, 30, 1, 256, KILN_OK).status == KILN_QUERY_WATER_WRITE_FAULT);
    add_error = 0;
    add(10, 20, 30, 1, 256, KILN_ERR_UNAVAILABLE);
    // ClearBox and Remove faults
    write_start(true);
    update_once();
    write_fault = true;
    in_area_answer = true;
    const int clears = clear_calls;
    // InArea itself faults on a remove: off before any write
    CHECK(remove_water(1, 256, KILN_OK).status == KILN_QUERY_WATER_WRITE_FAULT && remove_calls == 0);
    write_start(true);
    update_once();
    write_fault = true;
    CHECK(clear({0, 20, 0}, {10, 30, 10}, KILN_OK).status == KILN_QUERY_WATER_WRITE_FAULT && clear_calls == clears + 1);
    write_fault = false;
    // the area unreadable (the handle's simulation gone): a fault, off
    write_start(true);
    update_once();
    g_mem.erase(kSim);
    CHECK(clear({0, 20, 0}, {10, 30, 10}, KILN_OK).status == KILN_QUERY_WATER_WRITE_FAULT && clear_calls == 0);
    // a fault in the reader leaves the writes on
    write_start(true);
    update_once();
    water_fault = true;
    water(10, 4, KILN_ERR_UNAVAILABLE);
    water_fault = false;
    CHECK(add(10, 20, 30, 1, 256, KILN_OK).ok && !reported_rows.contains("queries.water_write"));
    write_symbols.clear();
    write_constants.clear();
    service_feature_off.clear();
    water_sim = -1;
}

// ---- water lakes (since 0.2.0-dev.33.7; queries.water_lakes) ----------------------------------------------------------

static const uintptr_t kSimState = 0xc00000, kLakeVec = 0xc10000, kLake0 = 0xc20000, kLake1 = 0xc21000,
                       kLakeDeleted = 0xc22000, kLakeZero = 0xc23000, kDispBits = 0xc30000, kDispVals = 0xc31000,
                       kJobs = 0xc40000, kJobQueue = 0xc41000;

static void add_lake_constants() {
    const std::pair<const char*, int64_t> rows[] = {
        {"queries/water.lake_sim_state", 0x40}, {"queries/water.lakes_data", 0x1460}, {"queries/water.lakes_count", 0x1468},
        {"queries/water.lake_max_cell", 0x08},  {"queries/water.lake_columns", 0x10}, {"queries/water.lake_extent", 0x18},
        {"queries/water.lake_delta", 0x20},     {"queries/water.lake_avg_surface", 0x34}, {"queries/water.lake_max_y", 0x38},
        {"queries/water.lake_min_y", 0x3a},     {"queries/water.lake_id", 0x3c},      {"queries/water.lake_deleted", 0x3f},
        {"queries/water.lake_keep", 0x40},      {"queries/water.lake_keep_height", 0x44}, {"queries/water.disp_bits", 0x618},
        {"queries/water.disp_cap", 0x620},      {"queries/water.disp_values", 0x640}, {"queries/water.disp_stride", 0x38},
        {"queries/water.disp_type", 0x10},      {"queries/water.disp_volume", 0x14},  {"queries/water.disp_lake", 0x28},
        {"queries/water.disp_disabled", 0x30}, {"queries/water.lake_busy", 0x650}, {"queries/water.lake_resume", 0x651},
        {"queries/water.sim_jobs", 0x08},      {"queries/water.jobs_queue", 0x08},
        {"queries/water.job_lock", 0x148},     {"queries/water.job_queued", 0x1a0}, {"queries/water.job_active", 0x1c0},
    };
    for (const auto& [k, v] : rows) write_constants[k] = v;
}

static void populate_lake(uintptr_t addr, uint16_t id, uint32_t min_x, uint32_t min_z, uint32_t max_x, uint32_t max_z,
                          uint32_t columns, uint16_t min_y, uint16_t max_y, uint32_t avg_surface, uint8_t keep,
                          uint32_t keep_height, uint8_t deleted = 0, uint64_t delta = 12345) {
    g_mem[addr].assign(0x60, 0);
    poke<uint32_t>(addr, 0x00, min_x);
    poke<uint32_t>(addr, 0x04, min_z);
    poke<uint32_t>(addr, 0x08, max_x);
    poke<uint32_t>(addr, 0x0c, max_z);
    poke<uint32_t>(addr, 0x10, columns);
    poke<uint32_t>(addr, 0x18, max_x > min_x ? max_x - min_x : 0);
    poke<uint32_t>(addr, 0x1c, max_z > min_z ? max_z - min_z : 0);
    poke<uint64_t>(addr, 0x20, delta);
    poke<uint32_t>(addr, 0x34, avg_surface);
    poke<uint16_t>(addr, 0x38, max_y);
    poke<uint16_t>(addr, 0x3a, min_y);
    poke<uint16_t>(addr, 0x3c, id);
    poke<uint8_t>(addr, 0x3f, deleted);
    poke<uint8_t>(addr, 0x40, keep);
    poke<uint32_t>(addr, 0x44, keep_height);
}

static bool g_lakes_add_names = false;
static void (*g_lakes_extra_tweak)() = nullptr;
static void lakes_tweak() {
    if (g_lakes_add_names) add_lake_constants();
    if (g_lakes_extra_tweak) g_lakes_extra_tweak();
}

static void lakes_start(bool names, const char* off = "", void (*tweak)() = nullptr) {
    g_lakes_add_names = names;
    g_lakes_extra_tweak = tweak;
    write_start(names, off, &lakes_tweak);
    g_lakes_extra_tweak = nullptr;
    g_mem[kSim].assign(0x700, 0);
    poke<uintptr_t>(kSim, 0x08, kJobs);
    poke<int32_t>(kSim, 0x84, 40), poke<int32_t>(kSim, 0x88, -20), poke<int32_t>(kSim, 0x8c, 60);
    poke<uint32_t>(kSim, 0x60, 200), poke<uint32_t>(kSim, 0x64, 100), poke<uint32_t>(kSim, 0x68, 300);
    poke<uintptr_t>(kSim, 0x40, kSimState);
    poke<uintptr_t>(kSim, 0x618, kDispBits);
    poke<uint64_t>(kSim, 0x620, 3);
    poke<uintptr_t>(kSim, 0x640, kDispVals);

    g_mem[kJobs].assign(0x20, 0);
    poke<uintptr_t>(kJobs, 0x08, kJobQueue);
    g_mem[kJobQueue].assign(0x200, 0);

    g_mem[kSimState].assign(0x1500, 0);
    poke<uintptr_t>(kSimState, 0x1460, kLakeVec);
    poke<uint64_t>(kSimState, 0x1468, 5);

    g_mem[kLakeVec].assign(5 * sizeof(uintptr_t), 0);
    poke<uintptr_t>(kLakeVec, 0 * sizeof(uintptr_t), kLake0);
    poke<uintptr_t>(kLakeVec, 1 * sizeof(uintptr_t), 0);             // null slot skipped
    poke<uintptr_t>(kLakeVec, 2 * sizeof(uintptr_t), kLakeDeleted);  // deleted skipped
    poke<uintptr_t>(kLakeVec, 3 * sizeof(uintptr_t), kLakeZero);     // zero columns skipped
    poke<uintptr_t>(kLakeVec, 4 * sizeof(uintptr_t), kLake1);

    // Area: origin (40,-20,60) cells, size (200,100,300), cell 0.5 m -> X [-20,80), Y [10,60), Z [-30,120).
    // Lake 7: cells X [50,60), Z [70,80), Y [10..15] -> world X [5,10), Y [15,18), Z [5,10), avg 15*256=3840 (Y=17.5), keep 16*256=4096 (Y=18.0)
    populate_lake(kLake0, 7, 50, 70, 60, 80, 80, 10, 15, 15 * 256, 1, 16 * 256);
    populate_lake(kLakeDeleted, 8, 50, 70, 60, 80, 80, 10, 15, 15 * 256, 1, 16 * 256, 1);
    populate_lake(kLakeZero, 9, 50, 70, 60, 80, 0, 10, 15, 15 * 256, 0, 0);
    // Lake 12: unkept lake (no dispenser)
    populate_lake(kLake1, 12, 80, 100, 96, 116, 120, 4, 8, 8 * 256, 0, 0);

    // 3 dispenser slots: [0] KeepLakeLevel linked to kLake0, [1] non-KeepLakeLevel (type 1) pointing at kLake0, [2] KeepLakeLevel linked to other lake
    g_mem[kDispBits].assign(8, 0);
    poke<uint64_t>(kDispBits, 0, 0b111ull);
    g_mem[kDispVals].assign(3 * 0x38, 0);
    poke<uint8_t>(kDispVals, 0 * 0x38 + 0x10, 2);
    poke<uint32_t>(kDispVals, 0 * 0x38 + 0x14, 16 * 256);
    poke<uintptr_t>(kDispVals, 0 * 0x38 + 0x28, kLake0);
    poke<uint8_t>(kDispVals, 0 * 0x38 + 0x30, 0);

    poke<uint8_t>(kDispVals, 1 * 0x38 + 0x10, 1);
    poke<uint32_t>(kDispVals, 1 * 0x38 + 0x14, 999);
    poke<uintptr_t>(kDispVals, 1 * 0x38 + 0x28, kLake0);
    poke<uint8_t>(kDispVals, 1 * 0x38 + 0x30, 0);

    poke<uint8_t>(kDispVals, 2 * 0x38 + 0x10, 2);
    poke<uint32_t>(kDispVals, 2 * 0x38 + 0x14, 777);
    poke<uintptr_t>(kDispVals, 2 * 0x38 + 0x28, kLake1);
    poke<uint8_t>(kDispVals, 2 * 0x38 + 0x30, 0);
}

static KilnQueryWaterLakesResult list_lakes(KilnQueryWaterLake* buf, uint32_t cap, KilnResult want, KilnOwner owner = 7) {
    KilnQueryWaterLakesResult res{};
    res.size = sizeof res;
    CHECK(t_water_lakes(owner, buf, cap, &res) == want);
    return res;
}

static KilnQueryWaterLakeSetResult set_lake(uint32_t id, uint32_t flags, double surface_y, KilnResult want, KilnOwner owner = 7) {
    KilnQueryWaterLakeSetRequest req{};
    req.size = sizeof req;
    req.id = id;
    req.flags = flags;
    req.surface_y = surface_y;
    KilnQueryWaterLakeSetResult res{};
    res.size = sizeof res;
    CHECK(t_water_lake_set(owner, &req, &res) == want);
    return res;
}

static std::string why(const KilnQueryWaterLakesResult& r) { return std::string(r.reason.ptr, r.reason.len); }
static std::string why(const KilnQueryWaterLakeSetResult& r) { return std::string(r.reason.ptr, r.reason.len); }

static void test_water_lakes() {
    // ---- off: missing captures, feature off, or bad cell size; water & water_write stay untouched ----
    lakes_start(false);
    update_once();
    list_lakes(nullptr, 0, KILN_ERR_UNAVAILABLE);
    set_lake(7, KILN_QUERY_WATER_LAKE_F_KEEP, 20.0, KILN_ERR_UNAVAILABLE);
    CHECK(water(10, 0, KILN_OK).ok);

    lakes_start(true, "queries.water_lakes");
    update_once();
    list_lakes(nullptr, 0, KILN_ERR_UNAVAILABLE);
    CHECK(water(10, 0, KILN_OK).ok && add(10, 20, 30, 1, 256, KILN_OK).ok);

    lakes_start(true, "", [] { write_constants.erase("queries/water.lake_keep_height"); });
    update_once();
    list_lakes(nullptr, 0, KILN_ERR_UNAVAILABLE);
    CHECK(reported_reasons["queries.water_lakes"] == KILN_CAP_REASON_SYMBOL_MISSING);
    CHECK(add(10, 20, 30, 1, 256, KILN_OK).ok);

    lakes_start(true, "qualified/queries.water_lakes");
    update_once();
    list_lakes(nullptr, 0, KILN_ERR_UNAVAILABLE);
    CHECK(reported_reasons["queries.water_lakes"] == KILN_CAP_REASON_POLICY);

    // ---- lakes on while water_write is off: area still resolves, update hook goes in ----
    lakes_start(true, "queries.water_write");
    CHECK(water_hook_installed);
    update_once();
    add(10, 20, 30, 1, 256, KILN_ERR_UNAVAILABLE);
    auto lr = list_lakes(nullptr, 0, KILN_OK);
    CHECK(lr.ok && lr.total == 2 && lr.written == 0);

    // ---- argument, thread, world-ready and budget checks ----
    lakes_start(true);
    {
        KilnQueryWaterLakesResult small{};
        small.size = sizeof small - 8;
        CHECK(t_water_lakes(5, nullptr, 0, &small) == KILN_ERR_INVALID_ARGUMENT &&
              t_water_lakes(5, nullptr, 0, nullptr) == KILN_ERR_INVALID_ARGUMENT);
        KilnQueryWaterLakesResult ok_res{};
        ok_res.size = sizeof ok_res;
        CHECK(t_water_lakes(5, nullptr, 2, &ok_res) == KILN_ERR_INVALID_ARGUMENT);
        KilnQueryWaterLakeSetResult small_set{};
        small_set.size = sizeof small_set - 8;
        KilnQueryWaterLakeSetRequest req{sizeof req, 7, KILN_QUERY_WATER_LAKE_F_KEEP, 0, 20.0};
        CHECK(t_water_lake_set(5, &req, &small_set) == KILN_ERR_INVALID_ARGUMENT &&
              t_water_lake_set(5, &req, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    }
    set_lake(0, KILN_QUERY_WATER_LAKE_F_KEEP, 20.0, KILN_ERR_INVALID_ARGUMENT);
    set_lake(65536, KILN_QUERY_WATER_LAKE_F_KEEP, 20.0, KILN_ERR_INVALID_ARGUMENT);
    set_lake(7, 2, 20.0, KILN_ERR_INVALID_ARGUMENT);
    set_lake(7, KILN_QUERY_WATER_LAKE_F_KEEP, NAN, KILN_ERR_INVALID_ARGUMENT);

    service_tick = false;
    list_lakes(nullptr, 0, KILN_ERR_WRONG_THREAD);
    set_lake(7, KILN_QUERY_WATER_LAKE_F_KEEP, 20.0, KILN_ERR_WRONG_THREAD);
    service_tick = true;

    lr = list_lakes(nullptr, 0, KILN_OK);
    CHECK(!lr.ok && lr.status == KILN_QUERY_WATER_LAKE_NOT_READY && why(lr) == "WorldNotReady");
    auto sr = set_lake(7, KILN_QUERY_WATER_LAKE_F_KEEP, 20.0, KILN_OK);
    CHECK(!sr.ok && sr.status == KILN_QUERY_WATER_LAKE_NOT_READY && why(sr) == "WorldNotReady");

    update_once();
    service_world.in_program = [] { return world_in_program; };
    world_in_program = 1;
    CHECK(why(list_lakes(nullptr, 0, KILN_ERR_WRONG_THREAD)) == "InsideProgram");
    CHECK(why(set_lake(7, KILN_QUERY_WATER_LAKE_F_KEEP, 20.0, KILN_ERR_WRONG_THREAD)) == "InsideProgram");
    world_in_program = 0;

    g_stub_thread_id = 2;
    CHECK(why(list_lakes(nullptr, 0, KILN_ERR_WRONG_THREAD)) == "OtherThread");
    CHECK(why(set_lake(7, KILN_QUERY_WATER_LAKE_F_KEEP, 20.0, KILN_ERR_WRONG_THREAD)) == "OtherThread");
    g_stub_thread_id = 1;

    gate_answer = KILN_ERR_UNAVAILABLE;
    lr = list_lakes(nullptr, 0, KILN_OK);
    CHECK(!lr.ok && lr.status == KILN_QUERY_WATER_LAKE_BUDGET && why(lr) == "FrameBudget");
    CHECK(set_lake(7, KILN_QUERY_WATER_LAKE_F_KEEP, 19.0, KILN_OK).status == KILN_QUERY_WATER_LAKE_BUDGET);
    gate_answer = KILN_OK;

    for (auto off : {0x650, 0x651}) {
        poke<uint8_t>(kSim, off, 1);
        CHECK(set_lake(7, KILN_QUERY_WATER_LAKE_F_KEEP, 18.5, KILN_OK).status == KILN_QUERY_WATER_LAKE_BUSY);
        if (off == 0x650) CHECK(list_lakes(nullptr, 0, KILN_OK).status == KILN_QUERY_WATER_LAKE_BUSY);
        poke<uint8_t>(kSim, off, 0);
    }
    // Red-to-green regression: water worker job queue active/queued/locked while lake_busy == 0 must refuse as BUSY
    poke<uint64_t>(kJobQueue, 0x1a0, 1);
    CHECK(list_lakes(nullptr, 0, KILN_OK).status == KILN_QUERY_WATER_LAKE_BUSY);
    CHECK(set_lake(7, KILN_QUERY_WATER_LAKE_F_KEEP, 18.5, KILN_OK).status == KILN_QUERY_WATER_LAKE_BUSY);
    poke<uint64_t>(kJobQueue, 0x1a0, 0);
    poke<uint32_t>(kJobQueue, 0x1c0, 1);
    CHECK(list_lakes(nullptr, 0, KILN_OK).status == KILN_QUERY_WATER_LAKE_BUSY);
    CHECK(set_lake(7, KILN_QUERY_WATER_LAKE_F_KEEP, 18.5, KILN_OK).status == KILN_QUERY_WATER_LAKE_BUSY);
    poke<uint32_t>(kJobQueue, 0x1c0, 0);
    poke<uint32_t>(kJobQueue, 0x148, 1);
    CHECK(list_lakes(nullptr, 0, KILN_OK).status == KILN_QUERY_WATER_LAKE_BUSY);
    CHECK(set_lake(7, KILN_QUERY_WATER_LAKE_F_KEEP, 18.5, KILN_OK).status == KILN_QUERY_WATER_LAKE_BUSY);
    poke<uint32_t>(kJobQueue, 0x148, 0);
    // Null *handle (sim == 0) or null job queue must return NOT_READY without latching queries.water_lakes off
    poke<uintptr_t>(kResource, 0, 0);
    CHECK(list_lakes(nullptr, 0, KILN_OK).status == KILN_QUERY_WATER_LAKE_NOT_READY);
    poke<uintptr_t>(kResource, 0, kSim);
    CHECK(list_lakes(nullptr, 0, KILN_OK).ok);
    poke<uintptr_t>(kJobs, 0x08, 0);
    CHECK(list_lakes(nullptr, 0, KILN_OK).status == KILN_QUERY_WATER_LAKE_NOT_READY);
    poke<uintptr_t>(kJobs, 0x08, kJobQueue);
    CHECK(list_lakes(nullptr, 0, KILN_OK).ok);
    // ---- listing: count query, truncation, and full readback ----
    KilnQueryWaterLake buf[4]{};
    lr = list_lakes(buf, 1, KILN_OK);
    CHECK(lr.ok && lr.total == 2 && lr.written == 1 && buf[0].id == 7);
    lr = list_lakes(buf, 4, KILN_OK);
    CHECK(lr.ok && lr.total == 2 && lr.written == 2);
    CHECK(buf[0].id == 7 && buf[0].column_count == 80 && buf[0].keep_level == 1 &&
          buf[0].average_surface_units == 15 * 256 && buf[0].keep_height_units == 16 * 256 &&
          buf[0].average_surface_y == 17.5 && buf[0].keep_height_y == 18.0 &&
          buf[0].min.x == 5.0 && buf[0].min.y == 15.0 && buf[0].min.z == 5.0 &&
          buf[0].max.x == 10.0 && buf[0].max.y == 18.0 && buf[0].max.z == 10.0);
    CHECK(buf[1].id == 12 && buf[1].column_count == 120 && buf[1].keep_level == 0);

    // ---- set: out-of-grid surface_y, missing id, raise, lower, and release ----
    set_lake(7, KILN_QUERY_WATER_LAKE_F_KEEP, 9.5, KILN_ERR_INVALID_ARGUMENT);   // below area Y min (10.0)
    set_lake(7, KILN_QUERY_WATER_LAKE_F_KEEP, 60.5, KILN_ERR_INVALID_ARGUMENT);  // above area Y max (60.0)
    sr = set_lake(999, KILN_QUERY_WATER_LAKE_F_KEEP, 20.0, KILN_OK);
    CHECK(!sr.ok && sr.status == KILN_QUERY_WATER_LAKE_NOT_FOUND && why(sr) == "NotFound");

    set_lake(7, KILN_QUERY_WATER_LAKE_F_KEEP, 15.0, KILN_ERR_INVALID_ARGUMENT); // lake floor
    set_lake(7, KILN_QUERY_WATER_LAKE_F_KEEP, 60.0, KILN_ERR_INVALID_ARGUMENT); // maxY + 1 would be outside
    // Raise lake 7 to 22.5 m -> cell 25 (25*256 = 6400 units), max_y rises from 15 to 24, delta cleared, dispenser 0 synced
    sr = set_lake(7, KILN_QUERY_WATER_LAKE_F_KEEP, 22.5, KILN_OK);
    CHECK(sr.ok && sr.status == KILN_QUERY_WATER_LAKE_DONE && sr.lake.id == 7 && sr.lake.keep_level == 1 &&
          sr.lake.keep_height_units == 25 * 256 && sr.lake.keep_height_y == 22.5 && sr.lake.max.y == 22.5);
    {
        uint64_t delta = 1;
        uint16_t max_y = 0;
        uint32_t d0_vol = 0, d1_vol = 0, d2_vol = 0;
        uint8_t d0_dis = 1;
        CHECK(fake_read(kLake0 + 0x20, &delta, sizeof delta) && delta == 0);
        CHECK(fake_read(kLake0 + 0x38, &max_y, sizeof max_y) && max_y == 24);
        CHECK(fake_read(kDispVals + 0 * 0x38 + 0x14, &d0_vol, sizeof d0_vol) && d0_vol == 25 * 256);
        CHECK(fake_read(kDispVals + 0 * 0x38 + 0x30, &d0_dis, sizeof d0_dis) && d0_dis == 0);
        CHECK(fake_read(kDispVals + 1 * 0x38 + 0x14, &d1_vol, sizeof d1_vol) && d1_vol == 999);  // non-KeepLakeLevel untouched
        CHECK(fake_read(kDispVals + 2 * 0x38 + 0x14, &d2_vol, sizeof d2_vol) && d2_vol == 777);  // other lake untouched
    }

    // Lower lake 7 to 16.0 m -> cell 12 (12*256 = 3072 units), max_y stays 24
    sr = set_lake(7, KILN_QUERY_WATER_LAKE_F_KEEP, 16.0, KILN_OK);
    CHECK(sr.ok && sr.lake.keep_height_units == 12 * 256 && sr.lake.keep_height_y == 16.0 && sr.lake.max.y == 22.5);

    // Release lake 7 (flags = 0, surface_y ignored): keep=0, linked KeepLakeLevel dispenser paused AND unlinked (lake=0)
    // so LakeUnlink (which skips dispenser scanning when keep==0) can never leave a dangling pointer.
    sr = set_lake(7, 0, NAN, KILN_OK);
    CHECK(sr.ok && sr.lake.id == 7 && sr.lake.keep_level == 0);
    {
        uint8_t d0_dis = 0, d1_dis = 1, d2_dis = 1;
        uintptr_t d0_lake = kLake0, d1_lake = 0, d2_lake = 0;
        CHECK(fake_read(kDispVals + 0 * 0x38 + 0x30, &d0_dis, sizeof d0_dis) && d0_dis == 1);
        CHECK(fake_read(kDispVals + 0 * 0x38 + 0x28, &d0_lake, sizeof d0_lake) && d0_lake == 0);
        CHECK(fake_read(kDispVals + 1 * 0x38 + 0x30, &d1_dis, sizeof d1_dis) && d1_dis == 0);
        CHECK(fake_read(kDispVals + 1 * 0x38 + 0x28, &d1_lake, sizeof d1_lake) && d1_lake == kLake0);
        CHECK(fake_read(kDispVals + 2 * 0x38 + 0x30, &d2_dis, sizeof d2_dis) && d2_dis == 0);
        CHECK(fake_read(kDispVals + 2 * 0x38 + 0x28, &d2_lake, sizeof d2_lake) && d2_lake == kLake1);
    }
    // Setting a level again updates the lake directly without re-enabling a paused/game-disabled dispenser
    poke<uintptr_t>(kDispVals, 0 * 0x38 + 0x28, kLake0);  // simulate a game-disabled dispenser still pointing at lake 7
    poke<uint32_t>(kDispVals, 0 * 0x38 + 0x14, 555);
    sr = set_lake(7, KILN_QUERY_WATER_LAKE_F_KEEP, 19.0, KILN_OK);
    {
        uint8_t d0_dis = 0;
        uint32_t d0_vol = 0;
        CHECK(sr.ok && sr.lake.keep_level == 1 && fake_read(kDispVals + 0 * 0x38 + 0x30, &d0_dis, sizeof d0_dis) && d0_dis == 1);
        CHECK(fake_read(kDispVals + 0 * 0x38 + 0x14, &d0_vol, sizeof d0_vol) && d0_vol == 555);
    }
    // Re-enable dispenser 0 for subsequent fault tests
    poke<uint8_t>(kDispVals, 0 * 0x38 + 0x30, 0);
    // LakeCalcSample adds 2 to max_y in 16-bit: reject max_y >= UINT16_MAX - 1 even if area.size[1] > 65535
    poke<uint32_t>(kSim, 0x64, 70000);
    poke<uint16_t>(kLake0, 0x38, 65534);
    set_lake(7, KILN_QUERY_WATER_LAKE_F_KEEP, 19.0, KILN_ERR_INVALID_ARGUMENT);
    poke<uint16_t>(kLake0, 0x38, 24);
    poke<uint32_t>(kSim, 0x64, 100);
    // Corrupt dispenser disabled flag (> 1) fails closed as FAULT without modifying lake
    poke<uint8_t>(kDispVals, 0 * 0x38 + 0x30, 2);
    {
        const auto snap_lake = g_mem[kLake0], snap_disp = g_mem[kDispVals];
        sr = set_lake(7, KILN_QUERY_WATER_LAKE_F_KEEP, 20.0, KILN_OK);
        CHECK(!sr.ok && sr.status == KILN_QUERY_WATER_LAKE_FAULT && g_mem[kLake0] == snap_lake && g_mem[kDispVals] == snap_disp);
    }
    lakes_start(true);
    update_once();
    // Corrupt deleted byte (> 1) fails closed as FAULT instead of silently skipping the lake
    poke<uint8_t>(kLakeDeleted, 0x3f, 2);
    CHECK(list_lakes(nullptr, 0, KILN_OK).status == KILN_QUERY_WATER_LAKE_FAULT);
    lakes_start(true);
    update_once();
    // Rollback on write fault to disp->lake during release restores disp->disabled and lake->keep
    {
        const auto snap_lake = g_mem[kLake0], snap_disp = g_mem[kDispVals];
        g_write_fault_at = kDispVals + 0 * 0x38 + 0x28;
        sr = set_lake(7, 0, NAN, KILN_OK);
        g_write_fault_at = 0;
        CHECK(!sr.ok && sr.status == KILN_QUERY_WATER_LAKE_FAULT && g_mem[kLake0] == snap_lake && g_mem[kDispVals] == snap_disp);
    }
    lakes_start(true);
    update_once();

    // ---- SEH faults latch ONLY queries.water_lakes off; water & water_write keep running ----
    const auto before = g_mem[kLake0], devices = g_mem[kDispVals];
    // A fault examining the last dispenser must never leave a changed target or an earlier device.
    g_fault_at = kDispVals + 2 * 0x38 + 0x28;
    sr = set_lake(7, KILN_QUERY_WATER_LAKE_F_KEEP, 23.0, KILN_OK);
    g_fault_at = 0;
    CHECK(!sr.ok && sr.status == KILN_QUERY_WATER_LAKE_FAULT && g_mem[kLake0] == before && g_mem[kDispVals] == devices);
    lakes_start(true);
    update_once();
    const auto old_lake = g_mem[kLake0], old_devices = g_mem[kDispVals];
    g_write_fault_at = kDispVals + 0x14;
    sr = set_lake(7, KILN_QUERY_WATER_LAKE_F_KEEP, 23.0, KILN_OK);
    g_write_fault_at = 0;
    CHECK(!sr.ok && sr.status == KILN_QUERY_WATER_LAKE_FAULT && g_mem[kLake0] == old_lake && g_mem[kDispVals] == old_devices);
    lakes_start(true);
    update_once();
    poke<uint16_t>(kLake1, 0x3c, 7);  // 16-bit id wrapped
    sr = set_lake(7, KILN_QUERY_WATER_LAKE_F_KEEP, 23.0, KILN_OK);
    CHECK(!sr.ok && sr.status == KILN_QUERY_WATER_LAKE_AMBIGUOUS && g_mem[kLake0] == old_lake && g_mem[kDispVals] == old_devices);
    lakes_start(true, "qualified/queries.water_lakes");
    update_once();
    CHECK(reported_reasons["queries.water_lakes"] == KILN_CAP_REASON_POLICY);
    set_lake(7, KILN_QUERY_WATER_LAKE_F_KEEP, 20.0, KILN_ERR_UNAVAILABLE);
    CHECK(g_mem[kLake0] == old_lake && g_mem[kDispVals] == old_devices);
    lakes_start(true);
    update_once();
    g_write_fault_at = kLake0 + 0x44;  // fault on write to surfaceHeightToKeep
    sr = set_lake(7, KILN_QUERY_WATER_LAKE_F_KEEP, 20.0, KILN_OK);
    g_write_fault_at = 0;
    CHECK(!sr.ok && sr.status == KILN_QUERY_WATER_LAKE_FAULT && why(sr) == "Faulted");
    CHECK(reported_rows.at("queries.water_lakes") == KILN_CAP_UNAVAILABLE &&
          !reported_rows.contains("queries.water") && !reported_rows.contains("queries.water_write"));
    list_lakes(nullptr, 0, KILN_ERR_UNAVAILABLE);
    set_lake(7, 0, 0, KILN_ERR_UNAVAILABLE);
    CHECK(water(10, 0, KILN_OK).ok && add(10, 20, 30, 1, 256, KILN_OK).ok);

    write_symbols.clear();
    write_constants.clear();
    service_feature_off.clear();
    water_sim = -1;
}

static void private_volume_contacts() {
    uint8_t rows[3][104]{};
    uint32_t excluded[]{16, 42};
    for (int i = 0; i < 2; ++i) std::memcpy(rows[i] + 4, &excluded[i], 4);
    const auto classify = [&](size_t count, bool complete) {
        return kq::classify_contacts(&rows[0][0], count, 3, 104, 4, complete, excluded, 2);
    };
    CHECK(classify(0, true).known && !classify(0, true).occupied);
    CHECK(classify(2, true).known && !classify(2, true).occupied);
    CHECK(!classify(2, false).known);
    CHECK(classify(3, false).occupied); // static world contact has no entity id and is never excluded
    CHECK(!classify(4, true).known);

    // collect_collider_entities: omits entity 0 (terrain/world), omits excluded entity, deduplicates multi-collider hits
    uint8_t multi[5][104]{};
    const uint32_t raw[]{0, 42, 16, 42, 99};
    for (int i = 0; i < 5; ++i) std::memcpy(multi[i] + 4, &raw[i], 4);
    std::vector<KilnEntity> collected;
    CHECK(kq::collect_collider_entities(&multi[0][0], 5, 5, 104, 4, 16, collected));
    CHECK((collected == std::vector<KilnEntity>{42, 99}));
    CHECK(!kq::collect_collider_entities(&multi[0][0], 6, 5, 104, 4, 0, collected));
}

static void test_colliders_by() {
    service_start(kRayMinLengthBits);
    ++service_step;
    static std::map<KilnEntity, KilnVec3> pos_map;
    pos_map = {
        {10, {8, 0, 0}},
        {20, {3, 0, 0}},
        {30, {9, 0, 9}},  // distance ~12.73 m (inside 10x10x10 box, outside r=10 sphere)
    };
    service_world.position = [](KilnEntity id, KilnVec3* p) -> KilnResult {
        const auto it = pos_map.find(id);
        if (it == pos_map.end()) return KILN_ERR_NOT_FOUND;
        *p = it->second;
        return KILN_OK;
    };
    collider_collect_result = {true, false, true, nullptr, {10, 20, 30}};
    collider_collect_calls = 0;
    const auto old_charge = fake_gate.frame_charge;
    fake_gate.frame_charge = [](KilnOwner, uint32_t, uint32_t) -> KilnResult { return KILN_OK; };

    KilnQueryEntityRequest req{};
    req.size = sizeof req;
    req.shape = KILN_QUERY_SHAPE_BOX;
    req.center = {0, 0, 0};
    req.half_extents = {300, 1, 1};
    KilnEntity ids[8]{};
    auto reset = [](KilnQueryEntityResult& r) { r = {}; r.size = sizeof r; };
    KilnQueryEntityResult out{};
    reset(out);

    // Bounds & validation
    CHECK(kTable.colliders_by(1, &req, ids, 8, &out) == KILN_ERR_INVALID_ARGUMENT);
    req.shape = KILN_QUERY_SHAPE_SPHERE;
    req.radius = 257;
    CHECK(kTable.colliders_by(1, &req, ids, 8, &out) == KILN_ERR_INVALID_ARGUMENT);

    // Box keeps all overlapping colliders sorted nearest origin first
    req.shape = KILN_QUERY_SHAPE_BOX;
    req.half_extents = {10, 10, 10};
    req.exclude = 0;
    reset(out);
    CHECK(kTable.colliders_by(1, &req, ids, 8, &out) == KILN_OK && out.ok == 1);
    CHECK(out.total == 3 && out.written == 3 && ids[0] == 20 && ids[1] == 10 && ids[2] == 30);

    // Sphere filters corner hit (30 at 12.73 m) while keeping 20 and 10 nearest first
    req.shape = KILN_QUERY_SHAPE_SPHERE;
    req.radius = 10;
    reset(out);
    CHECK(kTable.colliders_by(1, &req, ids, 8, &out) == KILN_OK && out.ok == 1);
    CHECK(out.total == 2 && out.written == 2 && ids[0] == 20 && ids[1] == 10);

    // Exclude skips entity 20
    req.exclude = 20;
    reset(out);
    CHECK(kTable.colliders_by(1, &req, ids, 8, &out) == KILN_OK && out.ok == 1);
    CHECK(out.total == 1 && out.written == 1 && ids[0] == 10);

    // Truncation reports total > written
    req.exclude = 0;
    reset(out);
    CHECK(kTable.colliders_by(1, &req, ids, 1, &out) == KILN_OK && out.ok == 1);
    CHECK(out.total == 2 && out.written == 1 && ids[0] == 20 && out.reason.len == 0);

    // Broad-phase scratch overflow (!complete) reports ColliderBufferTruncated while ok == 1
    collider_collect_result = {true, false, false, nullptr, {10, 20}};
    reset(out);
    CHECK(kTable.colliders_by(1, &req, ids, 8, &out) == KILN_OK && out.ok == 1);
    CHECK(out.total == 2 && out.written == 2);
    CHECK(std::string(out.reason.ptr, out.reason.len) == "ColliderBufferTruncated");
    collider_collect_result = {true, false, true, nullptr, {10, 20, 30}};

    // Frame budget charges overlapping entities examined (min 1) and refuses with FrameBudget when over budget
    static uint32_t last_reads_charged = 0;
    fake_gate.frame_charge = [](KilnOwner, uint32_t, uint32_t reads) -> KilnResult {
        last_reads_charged = reads;
        return KILN_OK;
    };
    reset(out);
    CHECK(kTable.colliders_by(1, &req, ids, 8, &out) == KILN_OK && out.ok == 1 && last_reads_charged == 3);
    fake_gate.frame_charge = [](KilnOwner, uint32_t, uint32_t) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
    reset(out);
    CHECK(kTable.colliders_by(1, &req, ids, 8, &out) == KILN_OK && out.ok == 0);
    CHECK(std::string(out.reason.ptr, out.reason.len) == "FrameBudget");
    fake_gate.frame_charge = [](KilnOwner, uint32_t, uint32_t) -> KilnResult { return KILN_OK; };

    // Inside-program guard refuses with KILN_ERR_WRONG_THREAD + InsideProgram
    service_world.in_program = [] { return world_in_program; };
    world_in_program = 1;
    reset(out);
    CHECK(kTable.colliders_by(1, &req, ids, 8, &out) == KILN_ERR_WRONG_THREAD);
    CHECK(std::string(out.reason.ptr, out.reason.len) == "InsideProgram");
    world_in_program = 0;

    // Unavailable propagates KILN_ERR_UNAVAILABLE
    collider_collect_result = {false, true, false, "ColliderQueryUnavailable", {}};
    reset(out);
    CHECK(kTable.colliders_by(1, &req, ids, 8, &out) == KILN_ERR_UNAVAILABLE);
    collider_collect_result = {true, false, true, nullptr, {}};
    fake_gate.frame_charge = old_charge;
}

// entities_with_by: entities_by's answer of the entities that have one component, read from that component's own list.
struct WithEntity {
    bool placed = false, has = false;
    KilnVec3 at{};
};
static std::map<KilnEntity, WithEntity> with_world;
static size_t with_positions = 0;

static KilnResult with_find(uint32_t hash, KilnEntity* ids, uint32_t capacity, uint32_t* count) {
    std::vector<KilnEntity> found;
    for (const auto& [id, e] : with_world)
        if (hash == 1 ? e.placed : hash == 100 && e.has) found.push_back(id);
    *count = static_cast<uint32_t>(found.size());
    if (hash != 1 && hash != 100) return KILN_ERR_NOT_FOUND;
    for (size_t i = 0; i < found.size() && i < capacity; ++i) ids[i] = found[i];
    return found.size() > capacity ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

static void test_entities_with() {
    service_start(kRayMinLengthBits);
    ++service_step;
    service_world.find = &with_find;
    service_world.component_hash = [](KilnStr n) -> uint32_t {
        return std::string_view(n.ptr, n.len) == "Creature" ? 100u : 7u;
    };
    service_world.position = [](KilnEntity id, KilnVec3* out) -> KilnResult {
        ++with_positions;
        const auto it = with_world.find(id);
        if (it == with_world.end() || !it->second.placed) return KILN_ERR_NOT_FOUND;
        *out = it->second.at;
        return KILN_OK;
    };
    CHECK(kTable.header.size >= offsetof(KilnQueriesApi, entities_with_by) + sizeof(kTable.entities_with_by));
    const KilnStr creature{"Creature", 8};
    uint64_t seed = 12345;
    const auto roll = [&](uint32_t n) { return static_cast<uint32_t>((seed = seed * 6364136223846793005ull + 1) >> 33) % n; };
    const auto at = [&] { return static_cast<double>(roll(41)) - 20; };  // whole metres: ties happen
    std::vector<KilnEntity> all(512), with(512);
    for (int world = 0; world < 200; ++world) {
        with_world.clear();
        for (uint32_t i = 1, n = roll(300); i <= n; ++i)
            with_world[i] = {roll(10) != 0, roll(3) == 0, {at(), at() / 4, at()}};
        KilnQueryEntityRequest r{};
        r.size = sizeof r;
        r.shape = roll(2) ? KILN_QUERY_SHAPE_BOX : KILN_QUERY_SHAPE_SPHERE;
        r.center = {at(), at() / 4, at()};
        r.radius = roll(25);
        r.half_extents = {static_cast<double>(roll(15)), static_cast<double>(roll(6)), static_cast<double>(roll(15))};
        r.exclude = roll(2) ? roll(300) : 0;
        KilnQueryEntityResult a{}, b{};
        a.size = b.size = sizeof a;
        CHECK(t_entities(&r, all.data(), 512, &a) == KILN_OK && a.ok);
        std::vector<KilnEntity> expected;
        for (uint32_t i = 0; i < a.written; ++i)
            if (with_world[all[i]].has) expected.push_back(all[i]);
        const uint32_t capacity = world % 3 == 0 ? roll(5) : 512;
        CHECK(kTable.entities_with_by(0, creature, &r, capacity ? with.data() : nullptr, capacity, &b) == KILN_OK && b.ok);
        CHECK(b.total == expected.size() && b.written == std::min<size_t>(capacity, expected.size()));
        CHECK(std::equal(with.begin(), with.begin() + b.written, expected.begin()));
    }
    // A wood of 10,000 entities, 100 of them creatures: one position read for each creature, not for each entity.
    with_world.clear();
    for (uint32_t i = 1; i <= 10000; ++i) with_world[i] = {true, i % 100 == 0, {at(), at() / 4, at()}};
    KilnQueryEntityRequest r{};
    r.size = sizeof r;
    r.radius = 100;
    KilnQueryEntityResult out{};
    out.size = sizeof out;
    std::vector<KilnEntity> ids(4096);
    with_positions = 0;
    static uint32_t charged;
    const auto old_charge = fake_gate.frame_charge;
    fake_gate.frame_charge = [](KilnOwner, uint32_t, uint32_t n) -> KilnResult { charged = n; return KILN_OK; };
    CHECK(kTable.entities_with_by(7, creature, &r, ids.data(), 4096, &out) == KILN_OK && out.ok && out.total == 100);
    CHECK(with_positions == 100 && charged == 100);
    fake_gate.frame_charge = old_charge;
    with_positions = 0;
    CHECK(kTable.entities(&r, ids.data(), 4096, &out) == KILN_OK && out.total == 10000 && with_positions == 10000);
    // A component nothing has, and arguments that are no query.
    CHECK(kTable.entities_with_by(0, KilnStr{"Nothing", 7}, &r, ids.data(), 4096, &out) == KILN_OK && out.ok && out.total == 0);
    CHECK(kTable.entities_with_by(0, KilnStr{"", 0}, &r, ids.data(), 4096, &out) == KILN_ERR_INVALID_ARGUMENT && !out.ok);
    CHECK(kTable.entities_with_by(0, KilnStr{nullptr, 3}, &r, ids.data(), 4096, &out) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(kTable.entities_with_by(0, creature, nullptr, ids.data(), 4096, &out) == KILN_ERR_INVALID_ARGUMENT);
}

int main() {
    private_volume_contacts();
    test_grid();
    test_ray_numbers();
    test_ray_mapping();
    test_budget();
    test_budget_usage();
    test_config();
    test_entities();
    test_service();
    test_in_program();
    test_ray_charge();
    test_ray_usage();
    test_entity_dependencies();
    test_entities_with();
    test_placement_origins();
    test_placement_origin_batch();
    test_placement_volume_budget();
    test_cell_coverage();
    test_placement_exclusions_lifetime();
    test_placement_voxel_coverage_with_unknown_collider_residency();
    test_path_classify();
    test_path_params();
    test_path_layout_refusal();
    test_path_queue();
    test_legacy_poll_point_contract();
    test_water();
    test_water_writes();
    test_water_lakes();
    test_colliders_by();
    g_fakes.clear();
    kiln::gate::functions::bind(nullptr);
    g_gf.reset();
    std::printf("queries-test: PASS (%d checks)\n", g_checks);
    return 0;
}

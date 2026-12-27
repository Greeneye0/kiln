// SPDX-License-Identifier: MIT
// Compile the actual region bookkeeping, replacing only the game adapter and atomic file replacement.
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <limits>
#include <string>
#include <unistd.h>
#define KILN_REGIONS_SUPPORT_STUBS
#include "regions_test_support.h"
#undef KILN_REGIONS_SUPPORT_STUBS
#include "../regions.cpp"
#include "regions_test_support.h"

namespace {
int passed = 0, failed = 0;
// A fully walked stack of the game's own frames from `ret` down (kb::kWalkFrames of them), and a frame elsewhere.
kb::Frame in_game(uintptr_t at) {
    kb::Frame f;
    f.at = at;
    return f;
}
std::vector<kb::Frame> game_stack(uintptr_t ret) {
    std::vector<kb::Frame> f{in_game(ret)};
    for (uintptr_t i = 1; i < kb::kWalkFrames; ++i) f.push_back(in_game(0x9000 + i * 0x10));
    return f;
}
kb::Frame frame_in(uintptr_t at, kb::Place place, const char* module, uint64_t offset) {
    kb::Frame f;
    f.at = at;
    f.place = place;
    f.module = module;
    f.offset = offset;
    return f;
}
void check(bool ok, const char* text) {
    if (ok) ++passed;
    else { ++failed; std::fprintf(stderr, "FAIL: %s\n", text); }
}
// Independent save/load oracle: the save rounds the inset floats half away from zero to i32 half-metre cells.
// The loader at client 0x140e1a320 accepts only strictly ordered bounds inside these strict limits.
bool entry_loads(const uint8_t* e) {
    float lo[3], hi[3];
    std::memcpy(lo, e + 0x10, sizeof lo);
    std::memcpy(hi, e + 0x20, sizeof hi);
    for (int k = 0; k < 3; ++k) {
        const double a = std::round(lo[k] * 2.f), b = std::round(hi[k] * 2.f);
        const int upper = k == 1 ? 9192 : 21480;
        if (!(a < b && a > -1000 && b > -1000 && a < upper && b < upper)) return false;
    }
    return true;
}
bool kiln_entries_load(const kb::GameArray& a) {
    for (uint64_t i = 0; i < a.count; ++i) {
        const uint8_t* e = a.data + i * 0x30;
        if (regions_test::is_kiln(e) && !entry_loads(e)) return false;
    }
    return true;
}
bool loadable_chunk(const std::array<int32_t, 3>& c) {
    return c[0] >= -31 && c[0] <= 670 && c[1] >= -31 && c[1] <= 286 && c[2] >= -31 && c[2] <= 670;
}
std::string bytes(const std::string& world) {
    std::ifstream f(kb::g_dir / (world + ".json"), std::ios::binary);
    return {std::istreambuf_iterator<char>(f), std::istreambuf_iterator<char>()};
}
void bind(const std::string& world) { kb::identity = world; kb::regions_flush(); }
void keep(int32_t x) {
    const int32_t origin[3] = {x, 0, 0};
    const uint32_t dims[3] = {1, 1, 1};
    kb::regions_keep(origin, dims);
}
std::string expected(const std::string& world, const std::string& chunks) {
    return "{\n  \"format\": 1,\n  \"world\": \"" + world + "\",\n  \"chunk_cells\": 32,\n  \"chunks\": [" + chunks + "]\n}\n";
}
}
int main() {
    char dir[] = "/tmp/kiln-regions-XXXXXX";
    if (!mkdtemp(dir)) return 2;
    bind("NO-DATA");
    check(kb::g_file.empty(), "an unavailable data directory never binds a relative file");
    bind("");
    kb::g_dir = dir;
    bind("A"); keep(0); kb::regions_flush();
    const auto before = bytes("A");
    check(before == expected("A", "0,0,0"), "known identity start retains the existing file format");
    bind("");  // A closed; no identity for B yet
    keep(64); kb::regions_flush();
    check(bytes("A") == before, "B's pending kept chunk must not change A's file");
    check(kb::g_world.empty() && kb::g_file.empty(), "unknown identity unbinds both world and path");
    check(kb::g_chunks == std::set<std::array<int32_t, 3>>{{2,0,0}}, "only B's pending chunk remains in memory");
    bind("");  // repeated polling must retain pending chunks
    bind("B");  // B's first save learns its identity
    check(bytes("B") == expected("B", "2,0,0"), "B's first known-identity flush writes B's pending chunk");
    bind(""); bind("A");
    check(bytes("A") == before, "A's file is byte-identical after B's entire session");
    check(kb::g_chunks == std::set<std::array<int32_t, 3>>{{0,0,0}}, "reopened A loads only A's chunk");
    bind(""); bind("A");
    check(kb::g_chunks.count({0,0,0}) == 1, "closing and reopening the same world retains its chunks");
    // Direct known-identity switch must flush dirty A, then load B without importing A.
    keep(32); bind("B");
    check(bytes("A") == expected("A", "0,0,0,1,0,0"), "changed identity flushes dirty earlier world");
    check(kb::g_chunks == std::set<std::array<int32_t, 3>>{{2,0,0}}, "known-identity switch isolates chunk sets");
    check(kb::boxes_for_chunks(kb::g_chunks).size() == 1, "loaded chunk still supplies a save box");
    // A close event must flush even when kiln.saves still reports the old GUID.
    keep(96); kb::close_locked();
    check(bytes("B") == expected("B", "2,0,0,3,0,0"), "world close flushes dirty chunks before unbinding");
    check(kb::g_world.empty() && kb::g_file.empty() && kb::g_chunks.empty(), "world close clears the binding");
    bind(""); keep(128); kb::close_locked();  // a world closed before its first save
    bind("A");
    check(kb::g_chunks.count({4,0,0}) == 0, "an unidentified world's close discards only its pending chunks");
    KilnWorldEvent stop{KILN_WORLD_SERVER, KILN_WORLD_STOPPING};
    kb::on_world(&stop, nullptr);
    check(kb::voxel_closes == 1, "world stop invalidates cached voxel pointers even if the next world reuses its address");
    check(kb::voxel_save_closes == 1, "world stop clears the voxel-save compaction cache");
    check(kb::transient_closes == 1, "world stop unbinds the journal even when no menu server tick occurs");
    check(kb::block_closes == 1, "world stop discards accumulated terrain damage even without a menu tick");
    // write_blocks (since 0.2.0-dev.32.18): every committed block's chunks, under one lock and one dirty mark
    {
        kb::regions_flush();
        const auto had = kb::g_chunks;  // A: chunks 0,0,0 and 1,0,0
        kb::regions_keep_blocks({{{0, 0, 0}}, {{40, 0, 0}}}, 8);
        check(kb::g_chunks == had && !kb::g_dirty, "blocks inside chunks already kept change nothing and mark nothing");
        kb::regions_keep_blocks({{{-8, 0, 0}}, {{28, 32, 0}}, {{96, 0, -8}}}, 8);
        auto want = had;
        want.insert({{-1, 0, 0}}); want.insert({{0, 1, 0}}); want.insert({{1, 1, 0}}); want.insert({{3, 0, -1}});
        check(kb::g_chunks == want && kb::g_dirty && kb::g_boxes_stale,
              "blocks keep every chunk they touch, across a chunk edge and below zero");
        kb::regions_keep_blocks({}, 8);
        check(kb::g_chunks == want, "no blocks keep nothing");
    }
    kb::regions_lifecycle_ready(false, true);
    check(!kb::F.persist, "subscription failure disables persistent writes");
    kb::F.persist = true;
    kb::regions_lifecycle_ready(true, false);
    check(!kb::F.persist, "an installed subscriber without the core stop hook disables persistent writes");
    // Reproduce the important geometry from the user's 120 m-altar case without committing
    // any private world-save data. The serializer keeps, of each 16 m chunk a base's bounds touch, only the 4 m blocks
    // the bounds touch: a chunk on the base's edge that reaches outside it is saved only in part by the base.
    const kb::RegionBounds altar{{0.f, 0.f, 0.f}, {120.f, 120.f, 120.f}};
    const std::set<std::array<int32_t, 3>> sample{
        {-1, 0, 0}, {0, 0, 0}, {7, 0, 0}, {7, 7, 7},
        {8, 0, 0}, {0, 8, 0}, {8, 8, 8}
    };
    const auto cover = kb::classify_chunks(sample, {altar});
    check(cover.overlaps_base == 1 && cover.outside_bases == 6,
          "120 m altar: only the chunk wholly inside it is saved by the base; its edge chunks and the off-base ones are not");
    check(kb::classify_chunks(sample, {}).outside_bases == sample.size(),
          "without any genuine base, all kept chunks require external coverage");
    const kb::RegionBounds edge{{0.f, 0.f, 0.f}, {128.f, 128.f, 128.f}};
    check(kb::chunk_touches_region({8, 0, 0}, edge),
          "a chunk touching a base region at exactly 128 m counts as overlapping");
    check(kb::classify_chunks({{8, 0, 0}}, {edge}).outside_bases == 1,
          "a chunk whose first 4 m block only touches a base's edge is not saved by that base");
    check(kb::classify_chunks({{7, 7, 7}}, {kb::RegionBounds{{0.f, 0.f, 0.f}, {124.f, 124.f, 124.f}}}).overlaps_base == 1,
          "a chunk whose last 4 m block touches the base's edge is saved whole (the serializer counts touching edges)");
    const kb::RegionBounds second{{130.f, 0.f, 0.f}, {160.f, 160.f, 160.f}};
    check(kb::classify_chunks({{8, 0, 0}}, {altar, second}).overlaps_base == 1,
          "a chunk saved by either of two bases is not classified as off-base");
    const kb::RegionBounds left{{0.f, 0.f, 0.f}, {130.f, 120.f, 120.f}}, right{{134.f, 0.f, 0.f}, {300.f, 120.f, 120.f}};
    check(kb::classify_chunks({{8, 0, 0}}, {left, right}).overlaps_base == 1,
          "a chunk two bases save block by block between them needs no box");
    check(kb::classify_chunks({{8, 0, 0}}, {left}).outside_bases == 1 && kb::classify_chunks({{8, 0, 0}}, {right}).outside_bases == 1,
          "either of those two bases alone saves that chunk only in part");
    const kb::RegionBounds invalid{{12.f, 0.f, 0.f}, {0.f, 16.f, 16.f}};
    check(!kb::chunk_touches_region({0, 0, 0}, invalid),
          "inverted base bounds are never treated as verified coverage");

    // The controlled reproduction's altar: 40 m bounds right after the world loads, 120 m once its level applies.
    const kb::RegionBounds startup{{40.f, 40.f, 40.f}, {80.f, 80.f, 80.f}};
    const kb::RegionBounds settled{{0.f, 0.f, 0.f}, {120.f, 120.f, 120.f}};
    const kb::ChunkSet protected_chunks{{0, 0, 0}, {6, 6, 6}};
    check(kb::chunks_outside_regions(protected_chunks, {settled}).empty(),
          "all native-covered kept chunks can be omitted from synthetic injection");
    check(kb::boxes_for_chunks(kb::chunks_outside_regions(protected_chunks, {settled})).empty(),
          "fully covered world serializes zero synthetic boxes");

    const kb::ChunkSet boundary_mix{{0, 0, 0}, {7, 0, 0}, {8, 0, 0}, {9, 0, 0}};
    const auto uncovered = kb::chunks_outside_regions(boundary_mix, {settled});
    check(uncovered.size() == 3 && uncovered.count({7, 0, 0}) && uncovered.count({8, 0, 0}) && uncovered.count({9, 0, 0}),
          "the altar's edge chunk reaching outside it and the off-base chunks remain in extra-save coverage");
    check(kb::boxes_for_chunks(uncovered).size() == 1,
          "contiguous chunks that need coverage are serialized as a single synthetic box");
    check(kb::chunks_outside_regions(boundary_mix, {}).size() == boundary_mix.size(),
          "without a native altar all kept chunks retain extra coverage");
    check(kb::chunks_outside_regions(boundary_mix, {startup}).size() >=
              kb::chunks_outside_regions(boundary_mix, {settled}).size(),
          "shrinking an altar can increase the off-base coverage requirement");

    // Check actual persisted bytes in a bound test world, not an unbound in-memory set.
    kb::F.persist = true;
    bind("FILTER");
    kb::g_chunks = boundary_mix;
    kb::g_dirty = true;
    kb::regions_flush();
    const auto journal_before = bytes("FILTER");
    check(journal_before == expected("FILTER", "0,0,0,7,0,0,8,0,0,9,0,0"),
          "test world actually persists the mixed base/off-base chunk set");
    const auto filtered = kb::chunks_outside_regions(kb::g_chunks, {settled});
    check(filtered.size() == 3, "the bound world's in-memory filtered selection is correct");
    kb::regions_flush();
    check(bytes("FILTER") == journal_before,
          "save-time filtering does not modify the persistent kept-chunk JSON");

    // ---- which caller gets Kiln's boxes: the world save only, when its call site resolved
    const kb::CallSites sites{0x1000, 0x2000, 0x3000};
    check(kb::classify_caller(0x1000, sites) == kb::Caller::WorldSave, "the save's call site is the world save");
    check(kb::classify_caller(0x2000, sites) == kb::Caller::BaseZones, "the ECS publish step's call site is base zones");
    check(kb::classify_caller(0x3000, sites) == kb::Caller::BaseQuery, "the ECS query callback's call site is base query");
    check(kb::classify_caller(0x4000, sites) == kb::Caller::Unknown, "any other return address is unknown");
    check(kb::classify_caller(0x1000, kb::CallSites{}) == kb::Caller::Unknown, "unresolved call sites make every caller unknown");
    check(kb::kiln_boxes_for(kb::Caller::WorldSave, sites) && !kb::kiln_boxes_for(kb::Caller::Unknown, sites),
          "world save call site resolved: the world save gets Kiln's boxes, a caller Kiln does not know none");
    check(!kb::kiln_boxes_for(kb::Caller::BaseZones, sites) && !kb::kiln_boxes_for(kb::Caller::BaseQuery, sites),
          "world save call site resolved: the base zones the game's systems and clients use get no Kiln boxes");
    for (kb::Caller c : {kb::Caller::WorldSave, kb::Caller::BaseZones, kb::Caller::BaseQuery, kb::Caller::Unknown})
        check(kb::kiln_boxes_for(c, kb::CallSites{0, 0x2000, 0x3000}),
              "world save call site unresolved: every caller gets Kiln's boxes, as up to 30.8");

    // ---- the game's list after its builder returned, as the hook sees it
    using regions_test::FakeList;
    kb::regions_lifecycle_ready(true, true);
    kb::F.persist = true;
    bind("SAVE");
    // wholly inside the 120 m altar (0,0,0) (6,6,6), on its edges reaching outside it (-1,0,0) (7,7,7), next to it
    // (9..10,0,0), and far away (40,0,40)
    const std::set<std::array<int32_t, 3>> kept{{0, 0, 0}, {6, 6, 6}, {-1, 0, 0}, {7, 7, 7}, {9, 0, 0}, {10, 0, 0},
                                                {40, 0, 40}};
    kb::g_chunks = kept;
    kb::g_dirty = kb::g_boxes_stale = true;
    kb::regions_flush();
    const auto json_before = bytes("SAVE");
    const uint8_t ok[8] = {0};
    const float alo[3] = {0.f, 0.f, 0.f}, ahi[3] = {120.f, 120.f, 120.f};
    const char base_id[17] = "REAL-ALTAR-BASE1";
    auto run = [&](uintptr_t ret, std::vector<uint8_t>& store, const float* lo, const float* hi) {
        FakeList l = regions_test::make_list(store);
        if (lo) regions_test::add_entry(l, base_id, lo, hi);
        kb::after_save_regions(ret, ok, &l.a, sites);
        return l;
    };
    {
        std::vector<uint8_t> store;
        FakeList l = run(0x1000, store, alo, ahi);
        check(l.a.count == 5 && regions_test::kiln_entries(l.a) == 4,
              "world save: boxes for the altar's two edge chunks (-1,0,0) (7,7,7), the two next to it (9..10,0,0) and the "
              "far one (40,0,40); none for the two wholly inside it");
        check(std::memcmp(l.a.data, base_id, 16) == 0, "world save: the game's own entry stays first and unchanged");
        check(regions_test::every_chunk_saved(l.a, kept, true),
              "world save: every kept chunk is in some entry's blob, and no Kiln box repeats a chunk the altar saves");
    }
    for (uintptr_t ret : {uintptr_t{0x2000}, uintptr_t{0x3000}}) {
        std::vector<uint8_t> store;
        FakeList l = run(ret, store, alo, ahi);
        check(l.a.count == 1 && regions_test::kiln_entries(l.a) == 0,
              "base zones / base query: the game's list is left exactly as its builder wrote it");
    }
    {
        std::vector<uint8_t> store;
        const int warnings = kb::warnings;
        const auto stack = game_stack(0x4000);
        FakeList l = regions_test::make_list(store);
        regions_test::add_entry(l, base_id, alo, ahi);
        kb::after_save_regions(0x4000, ok, &l.a, sites, &stack);
        check(l.a.count == 1 && regions_test::kiln_entries(l.a) == 0,
              "world save call site resolved: an unknown caller whose frames are all the game's gets no Kiln boxes");
        check(kb::warnings == warnings + 1 && kb::last_warning.find("none of its three known callers") != std::string::npos &&
                  kb::last_warning.find("adds no boxes") != std::string::npos,
              "an unknown caller is reported once, saying it gets no boxes");
        std::vector<uint8_t> store2;
        FakeList l2 = regions_test::make_list(store2);
        kb::after_save_regions(0x4000, ok, &l2.a, sites, &stack);
        check(kb::warnings == warnings + 1, "an unknown caller is reported only once");
    }
    {
        // a save in the first steps after a load sees the altar's 40 m bounds: its chunks outside them get boxes
        std::vector<uint8_t> store;
        const float slo[3] = {40.f, 40.f, 40.f}, shi[3] = {80.f, 80.f, 80.f};
        FakeList l = run(0x1000, store, slo, shi);
        check(regions_test::every_chunk_saved(l.a, kept, true) && regions_test::kiln_entries(l.a) >= 2,
              "a save during the 40 m startup bounds still saves every kept chunk (no time window)");
        std::vector<uint8_t> store2;
        FakeList l2 = run(0x1000, store2, alo, ahi);
        check(l2.a.count == 5, "the next save, with the 120 m bounds, is back to the four boxes the altar does not cover");
    }
    {
        // two bases: the chunks next to the first one are inside the second; abandoned bases are not in the list at all
        std::vector<uint8_t> store;
        FakeList l = regions_test::make_list(store);
        const float blo[3] = {140.f, 0.f, 0.f}, bhi[3] = {400.f, 120.f, 120.f};
        regions_test::add_entry(l, base_id, alo, ahi);
        regions_test::add_entry(l, "REAL-ALTAR-BASE2", blo, bhi);
        kb::after_save_regions(0x1000, ok, &l.a, sites);
        check(regions_test::kiln_entries(l.a) == 3 && regions_test::every_chunk_saved(l.a, kept, true),
              "two bases: boxes only for the first one's edge chunks and the far chunk (40,0,40)");
    }
    {
        std::vector<uint8_t> store;
        FakeList l = run(0x1000, store, nullptr, nullptr);
        check(regions_test::every_chunk_saved(l.a, kept, false) && l.a.count == regions_test::kiln_entries(l.a),
              "no base in the list (none, abandoned or removed): every kept chunk gets a Kiln box again");
    }
    {
        // bounds the hook cannot trust: every kept chunk gets a box, as before the filter
        std::vector<uint8_t> store;
        const float bad_lo[3] = {120.f, 0.f, 0.f}, bad_hi[3] = {0.f, 120.f, 120.f};
        FakeList l = run(0x1000, store, bad_lo, bad_hi);
        const auto all = kb::boxes_for_chunks(kept).size();
        check(regions_test::kiln_entries(l.a) == all, "inverted bounds: Kiln boxes for every kept chunk");
        std::vector<uint8_t> store2;
        FakeList l2 = regions_test::make_list(store2);
        regions_test::add_entry(l2, base_id, alo, ahi);
        l2.a.count = 300;  // more entries than the game ever writes: not read at all
        l2.a.capacity = 300;
        store2.resize(300 * 0x30);
        l2.a.data = store2.data();
        kb::after_save_regions(0x1000, ok, &l2.a, sites);
        check(l2.a.count == 300, "a game list already over the container limit never gets additional records");
        std::vector<uint8_t> store3;
        FakeList bad = regions_test::make_list(store3);
        regions_test::add_entry(bad, base_id, alo, ahi);
        bad.a.capacity = 0;  // backed by a real entry, but the header is inconsistent
        kb::after_save_regions(0x1000, ok, &bad.a, sites);
        check(bad.a.count == 1, "a malformed list header is not an appendable list with unknown bounds");
    }
    {
        std::vector<uint8_t> store;
        FakeList l = regions_test::make_list(store);
        regions_test::add_entry(l, base_id, alo, ahi);
        l.fail_grow = true;
        const int errors = kb::errors, warnings = kb::warnings;
        kb::after_save_regions(0x1000, ok, &l.a, sites);
        check(l.a.count == 1 && std::memcmp(l.a.data, base_id, 16) == 0,
              "a list that cannot grow keeps the game's entries, whole");
        check(kb::warnings + kb::errors > warnings + errors, "a box the list could not take is reported");
    }
    {
        std::vector<uint8_t> store;
        FakeList l = regions_test::make_list(store);
        regions_test::add_entry(l, base_id, alo, ahi);
        const uint8_t failed_result[8] = {0x27};
        kb::after_save_regions(0x1000, failed_result, &l.a, sites);
        check(l.a.count == 1, "the game's builder failed: its list is left alone");
    }
    {
        // a new edit next to the altar changes the next save's boxes; a released chunk leaves them
        std::vector<uint8_t> store;
        const int32_t o[3] = {12 * 32, 0, 0};
        const uint32_t d[3] = {1, 1, 1};
        kb::regions_keep(o, d);
        FakeList l = run(0x1000, store, alo, ahi);
        auto with_new = kept;
        with_new.insert({12, 0, 0});
        check(regions_test::every_chunk_saved(l.a, with_new, true), "a chunk kept after the last save is in the next one");
        kb::regions_release(o, d);
        std::vector<uint8_t> store2;
        FakeList l2 = run(0x1000, store2, alo, ahi);
        check(l2.a.count == 5, "a released chunk is no longer saved by a Kiln box");
    }
    {
        // the controlled reproduction's altar as the game had it (kiln#136): 120 m, bounds off the 16 m chunk grid but
        // for one face. Chunks wholly inside it need no box, its edge chunks that reach outside it do.
        const float rlo[3] = {4350.5f, 718.f, 2752.f}, rhi[3] = {4470.5f, 838.f, 2872.f};
        const std::set<std::array<int32_t, 3>> edits{
            {273, 46, 173}, {275, 47, 176},  // inside
            {272, 45, 172},                  // inside: the z face is on the chunk grid (2752 = 16 * 172)
            {271, 46, 173},                  // x [4336, 4352]: only its last 4 m block reaches 4350.5
            {279, 46, 173},                  // x [4464, 4480]: two of its four blocks reach past 4470.5
            {275, 44, 173},                  // y [704, 720]: only its last block reaches 718
            {275, 46, 171},                  // z [2736, 2752]: only its last block touches 2752
            {290, 46, 173},                  // off the base
        };
        kb::g_chunks = edits;
        kb::g_boxes_stale = true;
        std::vector<uint8_t> store;
        FakeList l = run(0x1000, store, rlo, rhi);
        check(regions_test::every_chunk_saved(l.a, edits, true),
              "the reported altar: every 4 m block of every kept chunk is in some entry's blob, no box for a chunk it "
              "saves whole");
        const auto need = kb::chunks_outside_regions(edits, {kb::RegionBounds{{rlo[0], rlo[1], rlo[2]}, {rhi[0], rhi[1], rhi[2]}}});
        check(need.size() == 5 && !need.count({273, 46, 173}) && !need.count({275, 47, 176}) && !need.count({272, 45, 172}),
              "the reported altar: the four edge chunks and the off-base one need Kiln's boxes, the three inside do not");
        kb::g_chunks = kept;
        kb::g_boxes_stale = true;
    }
    {
        // Whatever the bases and the kept chunks, the world save's list keeps every 4 m block of every kept chunk (the
        // game's float rule, regions_test_support.h), and Kiln's exact boxes never touch a chunk the bases save whole.
        // Bases on and off the 4 m and 16 m grids, negative coordinates, rounds scattered enough for the coarse boxes.
        uint64_t seed = 0x9e3779b97f4a7c15ull;
        auto rnd = [&seed] {
            seed ^= seed << 13;
            seed ^= seed >> 7;
            seed ^= seed << 17;
            return seed;
        };
        bool saved = true, exact_no_redundant = true, appended = true;
        int coarse = 0, filtered = 0;
        for (int round = 0; round < 400; ++round) {
            const int32_t ox = static_cast<int32_t>(rnd() % 560), oz = static_cast<int32_t>(rnd() % 560);
            std::set<std::array<int32_t, 3>> chunks;
            const int n = 1 + static_cast<int>(rnd() % (round % 4 == 0 ? 600 : 40));
            for (int i = 0; i < n; ++i)
                chunks.insert({ox + static_cast<int32_t>(rnd() % 40) - 20, static_cast<int32_t>(rnd() % 8) - 2,
                               oz + static_cast<int32_t>(rnd() % 40) - 20});
            std::vector<uint8_t> store;
            FakeList l = regions_test::make_list(store);
            std::vector<kb::RegionBounds> native;
            const int bases = static_cast<int>(rnd() % 4);
            for (int b = 0; b < bases; ++b) {
                float lo[3], hi[3];
                for (int k = 0; k < 3; ++k) {
                    const float centre = (k == 0 ? ox * 16.f : k == 2 ? oz * 16.f : 32.f) +
                                         static_cast<float>(static_cast<int>(rnd() % 1280) - 640) * 0.25f;
                    const float half = 4.f + static_cast<float>(rnd() % 320) * 0.25f;
                    lo[k] = centre - half;
                    hi[k] = centre + half;
                }
                regions_test::add_entry(l, base_id, lo, hi);
                native.push_back(kb::RegionBounds{{lo[0], lo[1], lo[2]}, {hi[0], hi[1], hi[2]}});
            }
            const auto outside = kb::chunks_outside_regions(chunks, native);
            const auto boxes = kb::boxes_for_chunks(outside);
            uint64_t volume = 0;
            for (const auto& b : boxes)
                volume += uint64_t(b.hi[0] - b.lo[0] + 1) * uint64_t(b.hi[1] - b.lo[1] + 1) * uint64_t(b.hi[2] - b.lo[2] + 1);
            const bool exact = volume == outside.size();  // the greedy boxes cover exactly the chunks; coarse ones more
            coarse += !exact;
            filtered += outside.size() < chunks.size();
            kb::g_chunks = chunks;
            kb::g_boxes_stale = true;
            kb::after_save_regions(0x1000, ok, &l.a, sites);
            saved = saved && regions_test::every_chunk_saved(l.a, chunks, false);
            if (exact) exact_no_redundant = exact_no_redundant && regions_test::every_chunk_saved(l.a, chunks, true);
            appended = appended && regions_test::kiln_entries(l.a) == boxes.size() &&
                       l.a.count == static_cast<uint64_t>(bases) + boxes.size();
        }
        check(saved, "any bases, any kept chunks: every 4 m block of every kept chunk is in some entry's blob");
        check(exact_no_redundant, "any bases: Kiln's exact boxes never repeat a chunk the bases save whole");
        check(appended, "any bases: the list holds the game's entries and every box Kiln planned");
        check(coarse > 0 && filtered > 0, "the rounds include coarse boxes and chunks the bases save whole");

        // bounds that are not numbers: the entries are not trusted, every kept chunk gets a box
        kb::g_chunks = kept;
        kb::g_boxes_stale = true;
        std::vector<uint8_t> store;
        const float nan = std::numeric_limits<float>::quiet_NaN();
        const float nlo[3] = {0.f, nan, 0.f};
        FakeList l = run(0x1000, store, nlo, ahi);
        check(regions_test::kiln_entries(l.a) == kb::boxes_for_chunks(kept).size(),
              "a base whose bounds are not numbers: Kiln boxes for every kept chunk");

        // call sites that resolved only in part, or to one address: the world save is never taken for a base-zone caller
        const kb::CallSites no_save{0, 0x2000, 0x3000}, same{0x1000, 0x1000, 0x1000};
        std::vector<uint8_t> s1, s2, s3;
        FakeList a1 = regions_test::make_list(s1), a2 = regions_test::make_list(s2), a3 = regions_test::make_list(s3);
        regions_test::add_entry(a1, base_id, alo, ahi);
        regions_test::add_entry(a2, base_id, alo, ahi);
        regions_test::add_entry(a3, base_id, alo, ahi);
        kb::after_save_regions(0x1000, ok, &a1.a, no_save);
        kb::after_save_regions(0x2000, ok, &a2.a, no_save);
        kb::after_save_regions(0x1000, ok, &a3.a, same);
        check(regions_test::kiln_entries(a1.a) == 4 && regions_test::kiln_entries(a2.a) == 4,
              "world save site unresolved: the save's call gets the boxes, and so do the base zones (as up to 30.8)");
        check(kb::classify_caller(0x1000, same) == kb::Caller::WorldSave && regions_test::kiln_entries(a3.a) == 4,
              "three names on one address: the world save wins, so the save keeps its boxes");
    }
    {
        // A game update that breaks the call-site patterns (the sigdb names build/RetSaveRegions*): who gets Kiln's boxes,
        // the warning in kiln.log when kiln.build starts, and the text of its kiln.caps row. The game still calls from its
        // three sites (0x1000 world save, 0x2000 base zones, 0x3000 base query); 0x4000 is a caller Kiln never knew.
        const std::string save_name = "build/RetSaveRegionsWorldSave", zones_name = "build/RetSaveRegionsBaseZones",
                          query_name = "build/RetSaveRegionsBaseQuery";
        struct Case {
            const char* what;
            kb::CallSites sites;
            bool boxes[4];  // world save, base zones, base query, another caller
            std::vector<std::string> missing;
        };
        const Case cases[] = {
            {"all resolved", {0x1000, 0x2000, 0x3000}, {true, false, false, false}, {}},
            {"base zones missing", {0x1000, 0, 0x3000}, {true, false, false, false}, {zones_name}},
            {"base query missing", {0x1000, 0x2000, 0}, {true, false, false, false}, {query_name}},
            {"world save missing", {0, 0x2000, 0x3000}, {true, true, true, true}, {save_name}},
            {"all missing", {0, 0, 0}, {true, true, true, true}, {save_name, zones_name, query_name}},
        };
        for (const Case& c : cases) {
            const std::string what = c.what;
            auto says = [](const std::string& text, const std::string& part) { return text.find(part) != std::string::npos; };
            const int warnings = kb::warnings, reports = kb::cap_reports;
            kb::last_info.clear();
            kb::last_warning.clear();
            kb::announce_sites(c.sites);
            const bool all = c.missing.empty();
            check(kb::warnings == warnings + (all ? 0 : 1),
                  (what + ": a warning in kiln.log exactly when a name is missing").c_str());
            check(kb::cap_reports == reports + 1, (what + ": kiln.build reports its kiln.caps row").c_str());
            check(kb::cap_text.size() <= 512, (what + ": the row's text fits kiln.caps' 512 bytes").c_str());
            if (c.sites.world_save)
                check(says(kb::cap_text, "it may be the world save"),
                      (what + ": the row says a call Kiln cannot place gets the boxes too").c_str());
            const std::string& line = all ? kb::last_info : kb::last_warning;
            for (const std::string& name : {save_name, zones_name, query_name}) {
                const bool listed = std::find(c.missing.begin(), c.missing.end(), name) != c.missing.end();
                check(says(line, name) == listed,
                      (what + ": kiln.log names " + name + " exactly when it is missing").c_str());
                check(says(kb::cap_text, name) == listed,
                      (what + ": the row names " + name + " exactly when it is missing").c_str());
            }
            if (!all) {
                check(says(line, "not resolved") && says(kb::cap_text, "not resolved"),
                      (what + ": the warning and the row say the names did not resolve").c_str());
            }
            if (c.sites.world_save) {
                check(kb::cap_available && says(kb::cap_text, "world save's region list only") &&
                          says(line, "world save's region list only"),
                      (what + ": row available; Kiln's boxes go into the world save's list only").c_str());
            } else {
                check(!kb::cap_available && says(kb::cap_text, "every caller") && says(kb::cap_text, "0.2.0-dev.30.8") &&
                          says(line, "every caller") && says(line, "Flame Altar"),
                      (what + ": row unavailable; every caller gets Kiln's boxes, as up to 0.2.0-dev.30.8").c_str());
            }
            const uintptr_t rets[4] = {0x1000, 0x2000, 0x3000, 0x4000};
            const char* who[4] = {"the world save", "the base zones", "the base query", "another caller"};
            for (int i = 0; i < 4; ++i) {
                std::vector<uint8_t> store;
                FakeList l = regions_test::make_list(store);
                regions_test::add_entry(l, base_id, alo, ahi);
                const auto stack = game_stack(rets[i]);  // the game's own frames: no other module's hook on the way
                kb::after_save_regions(rets[i], ok, &l.a, c.sites, &stack);
                const bool got = c.boxes[i]
                                     ? regions_test::kiln_entries(l.a) == 4 && regions_test::every_chunk_saved(l.a, kept, true)
                                     : l.a.count == 1 && regions_test::kiln_entries(l.a) == 0;
                check(got, (what + ": " + who[i] + (c.boxes[i] ? " gets Kiln's boxes" : " gets none")).c_str());
            }
        }
    }
    {
        // Another mod's detour in front of Kiln's (on the builder, or on one of its callers) changes the return address
        // Kiln's hook sees: the call is placed by the frames below it, up to kWalkFrames. A call it cannot place gets the
        // boxes when the stack shows another module's code on the way, or cannot be walked: it may be the world save.
        using kb::Place;
        const kb::CallSites all{0x1000, 0x2000, 0x3000};
        auto kiln_boxes = [&](uintptr_t ret, const std::vector<kb::Frame>* frames, const kb::CallSites& s) {
            std::vector<uint8_t> store;
            FakeList l = regions_test::make_list(store);
            regions_test::add_entry(l, base_id, alo, ahi);
            kb::after_save_regions(ret, ok, &l.a, s, frames);
            const uint64_t n = regions_test::kiln_entries(l.a);
            return n == 4 && regions_test::every_chunk_saved(l.a, kept, true) ? 4 : n;
        };
        const uintptr_t mfa = 0x7ff812340100;  // a return address in another mod's DLL, mfa.dll+0x100
        const kb::Frame mfa_frame = frame_in(mfa, Place::Other, "mfa.dll", 0x100);
        {
            const std::vector<kb::Frame> st{mfa_frame, in_game(0x1000), in_game(0x9100), in_game(0x9200)};
            const auto v = kb::judge_caller(mfa, st, all);
            check(v.kind == kb::Caller::WorldSave && v.how == kb::Found::Deeper && v.boxes && v.via.at == 0x1000,
                  "a foreign detour in front of the world save: placed by the world save's site one frame deeper");
            check(kiln_boxes(mfa, &st, all) == 4, "a foreign detour in front of the world save: the save gets the boxes");
        }
        {
            const std::vector<kb::Frame> st{mfa_frame, in_game(0x2000), in_game(0x9100), in_game(0x9200)};
            const auto v = kb::judge_caller(mfa, st, all);
            check(v.kind == kb::Caller::BaseZones && v.how == kb::Found::Deeper && !v.boxes,
                  "a foreign detour in front of the base-zone step: placed by the base-zone site found deeper");
            check(kiln_boxes(mfa, &st, all) == 0, "a foreign detour in front of the base-zone step: no boxes");
        }
        {
            // another Kiln link on the builder (a kiln-*.dll frame) is Kiln's, not another mod's
            const kb::Frame kiln_link = frame_in(0x7ff900001000, Place::Kiln, "kiln-items.dll", 0x1000);
            const std::vector<kb::Frame> st{kiln_link, in_game(0x3000), in_game(0x9100)};
            check(kb::judge_caller(0x7ff900001000, st, all).kind == kb::Caller::BaseQuery && kiln_boxes(0x7ff900001000, &st, all) == 0,
                  "another Kiln link in front of the base query: placed by the deeper site, no boxes");
            auto own = game_stack(0x4000);
            own[1] = kiln_link;
            const auto v = kb::judge_caller(0x4000, own, all);
            check(v.how == kb::Found::GameOnly && !v.boxes, "the game's frames and a Kiln module's only: no boxes");
        }
        {
            // the world save's site past kWalkFrames is not looked at
            auto st = game_stack(0x4000);
            st.push_back(in_game(0x1000));
            check(kb::judge_caller(0x4000, st, all).how == kb::Found::GameOnly, "a known site past 8 frames is not looked at");
        }
        {
            // no known site within 8 frames, another module on the way (a mod that calls the builder from its own code,
            // or the world save's site moved): it may be the world save, so it gets the boxes; told once, naming the module
            std::vector<kb::Frame> st = game_stack(0x4000);
            st[0] = mfa_frame;
            const auto v = kb::judge_caller(mfa, st, all);
            check(v.kind == kb::Caller::Unknown && v.how == kb::Found::Foreign && v.boxes && v.via.module == "mfa.dll",
                  "no known site and another module's frame: Foreign, boxes");
            const int warnings = kb::warnings;
            check(kiln_boxes(mfa, &st, all) == 4, "no known site and another module's frame: the list gets the boxes");
            check(kb::warnings == warnings + 1 && kb::last_warning.find("mfa.dll+0x100") != std::string::npos &&
                      kb::last_warning.find("may be the world save") != std::string::npos,
                  "a call through another module is reported once, naming the module");
            kiln_boxes(mfa, &st, all);
            check(kb::warnings == warnings + 1, "a call through another module is reported only once");
            // a relay in no module (a hook's stub in private memory) is another module's code too
            std::vector<kb::Frame> relay = game_stack(0x4000);
            relay[2] = frame_in(0x500000, Place::Other, "", 0);
            const auto r = kb::judge_caller(0x4000, relay, all);
            check(r.how == kb::Found::Foreign && r.boxes && kb::frame_text(r.via).find("in no module") != std::string::npos,
                  "a frame in no module (a relay): Foreign, boxes");
        }
        {
            // a stack that cannot be walked past the return address: the boxes, as it may be the world save
            const std::vector<kb::Frame> only{in_game(0x5000)};
            check(kb::judge_caller(0x5000, only, all).how == kb::Found::Unwalked && kb::judge_caller(0x5000, only, all).boxes,
                  "only the return address: Unwalked, boxes");
            check(kb::judge_caller(0x5000, {}, all).how == kb::Found::Unwalked, "no frames at all: Unwalked");
            const int warnings = kb::warnings;
            check(kiln_boxes(0x5000, &only, all) == 4 && kiln_boxes(0x5000, nullptr, all) == 4,
                  "an unwalkable stack, or none walked: the list gets the boxes");
            check(kb::warnings == warnings + 1 && kb::last_warning.find("could not be walked") != std::string::npos,
                  "an unwalkable stack is reported once");
        }
        {
            // the world save's site unresolved: every call gets the boxes whatever its frames
            const kb::CallSites no_save{0, 0x2000, 0x3000};
            const auto game = game_stack(0x4000);
            const std::vector<kb::Frame> zones{mfa_frame, in_game(0x2000)};
            check(kb::judge_caller(0x4000, game, no_save).boxes && kb::judge_caller(mfa, zones, no_save).boxes &&
                      kiln_boxes(0x4000, &game, no_save) == 4,
                  "world save site unresolved: game-only and base-zone stacks get the boxes too");
        }
        {
            // The system's modules are not another mod's: a worker thread's stack reaches ntdll and kernel32 (its start)
            // within a few frames, and the walk ends at the first frame in one. A base-zone call whose own site did not
            // resolve stays out of the boxes; Kiln's boxes among the base zones would break the game's base areas past
            // 16 zones.
            check(kb::system_module("ntdll.dll") && kb::system_module("KERNEL32.DLL") && kb::system_module("KernelBase.dll") &&
                      kb::system_module("ucrtbase.dll") && kb::system_module("msvcrt.dll") &&
                      kb::system_module("vcruntime140.dll") && kb::system_module("msvcp140.dll"),
                  "Windows' (and Wine's) thread-start modules and the C runtime are system modules, whatever the case");
            check(!kb::system_module("mfa.dll") && !kb::system_module("kiln-core.dll") && !kb::system_module("ntdll.dll.bak") &&
                      !kb::system_module("") && !kb::system_module("enshrouded_server.exe"),
                  "another mod's DLL, Kiln's, the game and no module are not");
            const kb::CallSites zones_missing{0x1000, 0, 0x3000};
            const kb::Frame k32 = frame_in(0x7ffa00011000, Place::System, "kernel32.dll", 0x17614);
            const kb::Frame nt = frame_in(0x7ffa00022000, Place::System, "ntdll.dll", 0x526f1);
            const std::vector<kb::Frame> worker{in_game(0x2000), in_game(0x9100), in_game(0x9200), k32, nt};
            const auto w = kb::judge_caller(0x2000, worker, zones_missing);
            check(w.kind == kb::Caller::Unknown && w.how == kb::Found::GameOnly && !w.boxes,
                  "base-zone site unresolved, a worker thread's stack down to ntdll: the game's own frames, no boxes");
            check(kiln_boxes(0x2000, &worker, zones_missing) == 0, "...and the base zones' list stays the game's");
            // past the thread's start the walk does not go: a frame in no module there (a stack Wine cannot unwind any
            // further) does not count, nor does a known site
            auto beyond = worker;
            beyond.push_back(frame_in(0x500000, Place::Other, "", 0));
            beyond.push_back(in_game(0x1000));
            const auto b = kb::judge_caller(0x2000, beyond, zones_missing);
            check(b.how == kb::Found::GameOnly && !b.boxes, "frames below the first system frame are not looked at");
            // another mod's frame above the thread's start still counts: it may be the world save
            const std::vector<kb::Frame> mod_thread{in_game(0x4000), mfa_frame, k32, nt};
            const auto f = kb::judge_caller(0x4000, mod_thread, all);
            check(f.how == kb::Found::Foreign && f.boxes && f.via.module == "mfa.dll",
                  "another mod's thread calling the game: its frame above the system's counts, boxes");
            // a known site above the thread's start still places the call
            const std::vector<kb::Frame> placed{mfa_frame, in_game(0x1000), k32, nt};
            check(kb::judge_caller(mfa, placed, all).kind == kb::Caller::WorldSave, "a known site above the system's frames places the call");
            // the builder called straight from a system module: nothing of the game placed it, so it may be the world save
            const std::vector<kb::Frame> from_system{k32, nt};
            const auto s = kb::judge_caller(k32.at, from_system, all);
            check(s.how == kb::Found::Foreign && s.boxes && s.via.module == "kernel32.dll",
                  "the builder called from a system module itself: Foreign, boxes");
            check(kb::frame_text(k32) == "kernel32.dll+0x17614", "a system frame is named by module and offset");
        }
    }
    {
        // The game's voxel writer collects at most 4,096 stored chunks per record and skips the rest without a word, in
        // hash order (docs/re/build.md §12): a base entry whose bounds touch more chunk positions than that may lose any
        // chunk, so Kiln's kept chunks inside it keep their own boxes.
        const kb::RegionBounds at_limit{{0.5f, 0.5f, 0.5f}, {255.5f, 255.5f, 255.5f}};  // 16 x 16 x 16 positions
        const kb::RegionBounds over_limit{{0.5f, 1.f, 0.5f}, {271.5f, 15.f, 3855.5f}};  // 17 x 1 x 241 = 4,097
        check(kb::chunk_positions(at_limit) == 4096 && kb::chunk_positions(over_limit) == 4097,
              "chunk positions an entry touches: 4,096 and 4,097");
        const kb::ChunkSet inside{{5, 0, 5}, {8, 0, 7}};
        check(kb::chunks_outside_regions(inside, {at_limit}).empty(),
              "an entry at 4,096 chunk positions saves the kept chunks wholly inside it: no box");
        check(kb::chunks_outside_regions(inside, {over_limit}) == inside,
              "an entry at 4,097 chunk positions may lose any chunk: every kept chunk in it needs a box");
        const kb::RegionBounds grid_240{{5888.f, 1000.5f, 1000.5f}, {6128.f, 1240.5f, 1240.5f}};  // x faces on the 16 m grid
        const kb::RegionBounds grid_239{{5888.f, 1000.5f, 1000.5f}, {6127.f, 1239.5f, 1239.5f}};
        check(kb::chunk_positions(grid_240) == 17 * 16 * 16 && kb::chunk_positions(grid_239) <= 4096,
              "a 240 m base with faces on the chunk grid touches 4,352 chunk positions, a 239 m one at most 4,096");
        check(kb::chunks_outside_regions({{375, 70, 70}}, {grid_240}).size() == 1 &&
                  kb::chunks_outside_regions({{375, 70, 70}}, {grid_239}).empty(),
              "a kept chunk inside the grid-aligned 240 m base gets a box, inside the 239 m one none");
        auto save_with = [&](const kb::ChunkSet& chunks, const float* lo, const float* hi, std::vector<uint8_t>& store) {
            kb::g_chunks = chunks;
            kb::g_boxes_stale = true;
            FakeList l = regions_test::make_list(store);
            if (lo) regions_test::add_entry(l, base_id, lo, hi);
            kb::after_save_regions(0x1000, ok, &l.a, sites);
            return l;
        };
        {
            std::vector<uint8_t> s1, s2;
            const float l1[3] = {0.5f, 0.5f, 0.5f}, h1[3] = {255.5f, 255.5f, 255.5f};
            const float l2[3] = {0.5f, 1.f, 0.5f}, h2[3] = {271.5f, 15.f, 3855.5f};
            FakeList a = save_with(inside, l1, h1, s1), b = save_with(inside, l2, h2, s2);
            check(regions_test::kiln_entries(a.a) == 0 && regions_test::every_chunk_saved(a.a, inside, true),
                  "world save, a base at 4,096 chunk positions: no box, the base's record keeps the kept chunks");
            check(regions_test::kiln_entries(b.a) == 2 && regions_test::every_chunk_saved(b.a, inside, true),
                  "world save, a base at 4,097 chunk positions: a box for each kept chunk in it");
        }
        {
            // the lab's 288 m altar (6,498 stored chunks, 2,402 skipped by the writer): Kiln's kept chunks in it, even at
            // its centre, keep their boxes
            std::vector<uint8_t> store;
            const float lo[3] = {5856.25f, 1056.f, 5856.25f}, hi[3] = {6144.25f, 1344.f, 6144.25f};
            const kb::ChunkSet in_288{{375, 75, 375}, {370, 70, 380}, {381, 80, 367}};
            FakeList l = save_with(in_288, lo, hi, store);
            check(kb::chunk_positions(kb::RegionBounds{{lo[0], lo[1], lo[2]}, {hi[0], hi[1], hi[2]}}) == 19 * 20 * 19,
                  "the 288 m altar touches 7,220 chunk positions");
            check(regions_test::kiln_entries(l.a) == 3 && regions_test::every_chunk_saved(l.a, in_288, false),
                  "a 288 m base: every kept chunk in it, the centre too, is in a Kiln box the writer keeps whole");
        }
        {
            // Kiln's own boxes are records too: none may cover more than 4,096 chunk positions
            kb::ChunkSet solid;
            for (int32_t x = 0; x < 17; ++x)
                for (int32_t y = 0; y < 16; ++y)
                    for (int32_t z = 0; z < 16; ++z) solid.insert({100 + x, y, 100 + z});
            const auto boxes = kb::boxes_for_chunks(solid);
            uint64_t volume = 0, most = 0;
            bool within = true;
            for (const auto& b : boxes) {
                const uint64_t v =
                    uint64_t(b.hi[0] - b.lo[0] + 1) * uint64_t(b.hi[1] - b.lo[1] + 1) * uint64_t(b.hi[2] - b.lo[2] + 1);
                volume += v;
                most = std::max(most, v);
                const int32_t lo[3] = {100, 0, 100}, hi[3] = {116, 15, 115};
                for (int k = 0; k < 3; ++k) within = within && b.lo[k] >= lo[k] && b.hi[k] <= hi[k];
            }
            check(boxes.size() > 1 && most <= kb::kBoxChunks && volume == solid.size() && within,
                  "a solid block of 17 x 16 x 16 kept chunks: size-limited boxes, together exactly the block");
            std::vector<uint8_t> store;
            FakeList l = save_with(solid, nullptr, nullptr, store);
            check(regions_test::max_kiln_positions(l.a) <= kb::kBoxChunks && regions_test::every_chunk_saved(l.a, solid, false),
                  "world save: no Kiln box over the normal box size target, every chunk of the block saved");
            // the coarse boxes too (over 64 runs), here scattered up a tall column
            kb::ChunkSet scattered;
            for (int32_t k = 0; k < 66; ++k) scattered.insert({k % 8, 2 * k, (k / 8) % 8});
            std::vector<uint8_t> store2;
            FakeList l2 = save_with(scattered, nullptr, nullptr, store2);
            check(regions_test::kiln_entries(l2.a) >= 3 && regions_test::max_kiln_positions(l2.a) <= kb::kBoxChunks &&
                      regions_test::every_chunk_saved(l2.a, scattered, false),
                  "scattered edits in one 128 m column: its coarse box is cut into size-limited boxes, every chunk saved");
        }
        kb::g_chunks = kept;
        kb::g_boxes_stale = true;
    }
    {
        // ---- the water save of each record (docs/re/build.md §12, "Water per record"). The save counts the record's
        // water columns from the bounds it is handed: floor(2 min), then trunc(2 (max - min)) a side. The save file keeps
        // a record's bounds in whole half metres, rounded half away from zero, and the load counts its columns from those:
        // a different count drops the record's water ("Water savegame size does not mach column count").
        auto as_kept = [](float m) {  // what the save file keeps of a bound, as the load reads it back
            const float twice = m * 2.f;
            return static_cast<float>(static_cast<int32_t>(twice + (twice > 0.f ? 0.5f : twice < 0.f ? -0.5f : 0.f))) * 0.5f;
        };
        auto columns = [](const float* b) {  // {first x, x count, first z, z count}
            return std::array<int64_t, 4>{static_cast<int64_t>(std::floor(b[0] * 2.f)), static_cast<int32_t>((b[4] - b[0]) * 2.f),
                                          static_cast<int64_t>(std::floor(b[2] * 2.f)), static_cast<int32_t>((b[6] - b[2]) * 2.f)};
        };
        auto record = [](const uint8_t* e) {
            alignas(16) std::array<float, 8> b{};
            std::memcpy(b.data(), e + 0x10, 12);
            std::memcpy(b.data() + 4, e + 0x20, 12);
            return b;
        };
        std::vector<uint8_t> store;
        const kb::ChunkSet chunks{{231, 62, 73}, {232, 62, 73}, {-3, 0, -5}, {-3, 0, -4}, {0, 0, 0}};
        kb::g_chunks = chunks;
        kb::g_boxes_stale = true;
        FakeList l = regions_test::make_list(store);
        const float blo[3] = {3620.25f, 978.55f, 1151.25f}, bhi[3] = {3660.25f, 1018.55f, 1191.25f};
        regions_test::add_entry(l, base_id, blo, bhi);
        kb::after_save_regions(0x1000, ok, &l.a, sites);
        bool all_kiln = regions_test::kiln_entries(l.a) >= 3, matched = true, aligned = true, broken_before = true;
        for (uint64_t i = 1; i < l.a.count; ++i) {
            const auto b = record(l.a.data + i * 0x30);
            alignas(16) std::array<float, 8> w{};
            if (!kb::water_save_bounds(b.data(), w.data())) {
                matched = false;
                continue;
            }
            alignas(16) std::array<float, 8> loaded = b;
            for (int k : {0, 1, 2, 4, 5, 6}) loaded[k] = as_kept(b[k]);
            aligned = aligned && columns(w.data()) == columns(loaded.data()) && w[3] == b[3] && w[7] == b[7];
            for (int k = 0; k < 3; ++k)
                aligned = aligned && std::fmod(w[k], 16.f) == 0.f && std::fmod(w[4 + k], 16.f) == 0.f && w[k] < b[k] &&
                          w[4 + k] > b[4 + k] && b[k] - w[k] < 0.1f && w[4 + k] - b[4 + k] < 0.1f;
            broken_before = broken_before && columns(b.data()) != columns(loaded.data());
        }
        check(all_kiln && broken_before,
              "a Kiln box's own bounds (0.05 m inside its chunks) give its water save a column count its load rejects");
        check(matched, "the water save of every Kiln box gets bounds of its own");
        check(aligned,
              "those bounds are the box's chunk bounds: the save writes exactly the columns its load reads back");
        alignas(16) std::array<float, 8> w{};
        const auto base = record(l.a.data);
        check(!kb::water_save_bounds(base.data(), w.data()), "a base's record keeps the game's own water save");
        alignas(16) const float near[8] = {3696.1f, 992.05f, 1168.05f, 0.f, 3711.95f, 1007.95f, 1183.95f, 0.f};
        alignas(16) const float off_grid[8] = {3696.05f, 992.05f, 1168.05f, 0.f, 3712.f, 1007.95f, 1183.95f, 0.f};
        alignas(16) const float inverted[8] = {3712.05f, 992.05f, 1168.05f, 0.f, 3695.95f, 1007.95f, 1183.95f, 0.f};
        check(!kb::water_save_bounds(near, w.data()) && !kb::water_save_bounds(off_grid, w.data()) &&
                  !kb::water_save_bounds(inverted, w.data()),
              "bounds a hair off a Kiln box's, on the chunk grid, or inverted are not a Kiln box's");
        const float nan = std::numeric_limits<float>::quiet_NaN(), inf = std::numeric_limits<float>::infinity();
        alignas(16) const float odd[8] = {nan, 992.05f, 1168.05f, 0.f, inf, 1007.95f, 1183.95f, 0.f};
        check(!kb::water_save_bounds(odd, w.data()), "bounds that are not finite are not a Kiln box's");

        // ---- every record (the owner's "fix for all bases", kiln/config/build.json "fixBaseWaterSave", default on): the
        // water save of any record gets the bounds its load reads back, the record's bounds as the save file keeps them.
        auto same = [](const float* a, const float* b) { return std::memcmp(a, b, 8 * sizeof(float)) == 0; };
        auto loads = [&](const float* b) {  // the bounds the load reads back, pads as handed
            alignas(16) std::array<float, 8> r{};
            std::memcpy(r.data(), b, sizeof r);
            for (int k : {0, 1, 2, 4, 5, 6}) r[k] = as_kept(b[k]);
            return r;
        };
        // a base whose Flame Altar was placed on a whole metre: its zone centre sits 0.25 m off the grid (lab: sd, sb)
        alignas(16) std::array<float, 8> quarter = base;
        quarter[3] = 7.f, quarter[7] = -3.f;  // pads go through as handed
        const auto q_load = loads(quarter.data());
        check(columns(quarter.data()) != columns(q_load.data()),
              "a quarter-metre base's own bounds save its water from other columns than its load puts them back in");
        check(kb::water_save_box(quarter.data(), true, w.data()) == kb::WaterSave::Rounded && same(w.data(), q_load.data()),
              "fixBaseWaterSave on: a quarter-metre base's water save gets the bounds its load reads (rounded half away "
              "from zero to whole cells), pads kept");
        check(columns(w.data()) == columns(q_load.data()) && w[0] == 3620.5f && w[4] == 3660.5f && w[2] == 1151.5f &&
                  w[6] == 1191.5f,
              "so it saves exactly the columns the load puts back, in the same place");
        check(kb::water_save_box(quarter.data(), false, w.data()) == kb::WaterSave::Game && same(w.data(), quarter.data()),
              "fixBaseWaterSave off: a base's water save keeps the game's own bounds");
        alignas(16) const float neg[8] = {-100.25f, -20.25f, -60.75f, 0.f, -60.25f, 19.75f, -20.75f, 0.f};
        const auto n_load = loads(neg);
        check(kb::water_save_box(neg, true, w.data()) == kb::WaterSave::Rounded && same(w.data(), n_load.data()) &&
                  w[0] == -100.5f && w[4] == -60.5f && w[5] == 20.f && columns(w.data()) == columns(n_load.data()),
              "below zero the bounds round away from zero as the save file keeps them, and the columns match the load's");
        // a base whose altar zone lies on whole cells (lab: sc, kept 100% across restarts): nothing to change
        alignas(16) const float whole[8] = {3540.f, 978.5f, 1151.f, 0.f, 3580.f, 1018.5f, 1191.f, 0.f};
        check(kb::water_save_box(whole, true, w.data()) == kb::WaterSave::Rounded && same(w.data(), whole),
              "fixBaseWaterSave on: a whole-cell base's water save gets its own bounds unchanged");
        // a Kiln box: its chunk bounds, with the switch on or off
        const auto kiln = record(l.a.data + 0x30);
        alignas(16) std::array<float, 8> chunk{};
        const bool is_box = kb::water_save_bounds(kiln.data(), chunk.data());
        check(is_box && kb::water_save_box(kiln.data(), true, w.data()) == kb::WaterSave::KilnBox && same(w.data(), chunk.data()) &&
                  same(loads(kiln.data()).data(), chunk.data()),
              "fixBaseWaterSave on: a Kiln box's water save gets its chunk bounds, which are also its load's");
        check(kb::water_save_box(kiln.data(), false, w.data()) == kb::WaterSave::KilnBox && same(w.data(), chunk.data()),
              "fixBaseWaterSave off: a Kiln box's water save still gets its chunk bounds");
        // bounds the save file cannot keep as they are (not finite, past an i32 of half metres) go through as handed
        alignas(16) const float far[8] = {-2e9f, 0.f, 0.25f, 0.f, 2e9f, 1.f, 1.25f, 0.f};
        check(kb::water_save_box(odd, true, w.data()) == kb::WaterSave::Game && same(w.data(), odd) &&
                  kb::water_save_box(far, true, w.data()) == kb::WaterSave::Game && same(w.data(), far),
              "bounds that are not finite or past what the save file keeps go through as the game handed them");
        alignas(16) const float tiny[8] = {0.25f, -0.25f, 0.2f, 0.f, 0.75f, 0.f, -0.2f, 0.f};
        check(kb::water_save_box(tiny, true, w.data()) == kb::WaterSave::Rounded && w[0] == 0.5f && w[1] == -0.5f &&
                  w[2] == 0.f && w[4] == 1.f && w[5] == 0.f && w[6] == 0.f && same(w.data(), loads(tiny).data()),
              "around zero: 0.25 -> 0.5, -0.25 -> -0.5, 0.2 -> 0, 0 -> 0, as the save file keeps them");

        // ---- the server admin's switch: kiln/config/build.json, read at start
        check(kb::fix_base_water_save_setting("{\"fixBaseWaterSave\": false}") == false,
              "build.json {\"fixBaseWaterSave\": false} turns the base water fix off");
        check(kb::fix_base_water_save_setting("{\n  \"fixBaseWaterSave\" :true }") == true,
              "build.json {\"fixBaseWaterSave\": true} keeps it on");
        check(!kb::fix_base_water_save_setting("{}").has_value() &&
                  !kb::fix_base_water_save_setting("{\"fixBaseWaterSave\": 0}").has_value() &&
                  !kb::fix_base_water_save_setting("not json").has_value(),
              "no key, another type or no JSON: the default (on)");
        check(!kb::fix_base_water_save_setting("{\"other\": {\"fixBaseWaterSave\": false}}").has_value() &&
                  !kb::fix_base_water_save_setting("[{\"fixBaseWaterSave\": false}]").has_value(),
              "the key inside a nested object or an array is not the setting");
        check(!kb::fix_base_water_save_setting("{\"note\": \"\\\"fixBaseWaterSave\\\": false\"}").has_value() &&
                  !kb::fix_base_water_save_setting("{\"note\": \"fixBaseWaterSave\", \"x\": false}").has_value(),
              "the key's text inside a string, or as a string value, is not the setting");
        check(kb::fix_base_water_save_setting("{\"note\": \"{\\\"fixBaseWaterSave\\\": true}\", \"fixBaseWaterSave\":false}") == false,
              "the top-level key after such a string is the setting");
        check(!kb::fix_base_water_save_setting("{\"fixBaseWaterSave\": falsey}").has_value() &&
                  !kb::fix_base_water_save_setting("{\"fixBaseWaterSave\": trueish}").has_value() &&
                  kb::fix_base_water_save_setting("{\"fixBaseWaterSave\": false, \"x\": 1}") == false,
              "a value that only starts with true or false is not one");

        // ---- -0 and the edges of the save file's i32 of half metres (0x6fccd0: cvttss2si; a value past it is the
        // game's "integer indefinite", so it goes through as handed)
        alignas(16) const float negzero[8] = {-0.f, 1.f, -0.f, 0.f, 0.5f, 2.f, 0.5f, 0.f};
        check(kb::water_save_box(negzero, true, w.data()) == kb::WaterSave::Rounded && w[0] == 0.f && !std::signbit(w[0]) &&
                  !std::signbit(w[2]) && same(w.data(), loads(negzero).data()),
              "-0 is kept as 0, as the save file keeps it");
        const float top = 1073741760.f, past = 1073741824.f, bottom = -1073741824.f, below = -1073741952.f;
        alignas(16) const float edge_hi[8] = {0.f, 0.f, 0.f, 0.f, top, 1.f, 1.f, 0.f};
        alignas(16) const float edge_lo[8] = {bottom, 0.f, 0.f, 0.f, 1.f, 1.f, 1.f, 0.f};
        check(kb::water_save_box(edge_hi, true, w.data()) == kb::WaterSave::Rounded && same(w.data(), edge_hi) &&
                  kb::water_save_box(edge_lo, true, w.data()) == kb::WaterSave::Rounded && same(w.data(), edge_lo),
              "the last bounds the i32 holds (2 v up to 2^31 - 128, down to -2^31) are kept as they are");
        alignas(16) const float over_hi[8] = {0.f, 0.f, 0.f, 0.f, past, 1.f, 1.f, 0.f};
        alignas(16) const float over_lo[8] = {below, 0.f, 0.f, 0.f, 1.f, 1.f, 1.f, 0.f};
        check(kb::water_save_box(over_hi, true, w.data()) == kb::WaterSave::Game && same(w.data(), over_hi) &&
                  kb::water_save_box(over_lo, true, w.data()) == kb::WaterSave::Game && same(w.data(), over_lo),
              "one step past the i32 (2^31, below -2^31) goes through as the game handed it");
    }
    {
        // The reported failure: y = -135 makes a -4320-cell minimum, which rejects the whole world at load.
        check(kb::boxes_for_chunks({{0, -135, 0}, {0, -32, 0}}).empty(),
              "chunks far underground and just below the loadable floor produce no save boxes");
        check(kb::boxes_for_chunks({{INT32_MIN, 0, 0}, {INT32_MAX, 0, 0}, {0, INT32_MIN, 0}, {0, INT32_MAX, 0},
                                     {0, 0, INT32_MIN}, {0, 0, INT32_MAX}}).empty(),
              "extreme record-file coordinates are rejected before arithmetic or merging can overflow");
        for (int axis = 0; axis < 3; ++axis) {
            const int upper = axis == 1 ? 286 : 670;
            for (int c : {-33, -32, -31, -30, upper - 1, upper, upper + 1, upper + 2}) {
                std::array<int32_t, 3> chunk{};
                chunk[axis] = c;
                const auto boxes = kb::boxes_for_chunks({chunk});
                const bool valid = loadable_chunk(chunk);
                check(boxes.size() == (valid ? 1 : 0),
                      "each axis keeps its last loadable chunks and skips the first beyond either edge");
                if (valid && boxes.size() == 1) {
                    std::vector<uint8_t> store;
                    FakeList l = regions_test::make_list(store);
                    kb::append(&l.a, boxes[0], 0);
                    float lo[3], hi[3];
                    std::memcpy(lo, l.a.data + 0x10, sizeof lo);
                    std::memcpy(hi, l.a.data + 0x20, sizeof hi);
                    check(entry_loads(l.a.data) && std::round(lo[axis] * 2.f) == c * 32 &&
                              std::round(hi[axis] * 2.f) == (c + 1) * 32,
                          "the 0.05 m inset rounds back to exact chunk faces, including negative and upper edges");
                }
            }
        }
        bind("LOAD-LIMITS");
        const kb::ChunkSet mixed{{0, 0, 0}, {10, -31, 10}, {10, -32, 10}, {10, -135, 10},
                                  {-32, 0, 0}, {-31, 0, 0}, {670, 286, 670}, {671, 286, 670},
                                  {670, 287, 670}, {670, 286, 671}};
        kb::ChunkSet valid;
        for (const auto& c : mixed) if (loadable_chunk(c)) valid.insert(c);
        kb::g_chunks = mixed;
        kb::g_dirty = kb::g_boxes_stale = true;
        kb::regions_flush();
        const auto records = bytes("LOAD-LIMITS");
        const std::string warning = "save regions: left out 6 kept chunk(s): 6 outside the area the game can load "
                                    "(too low, too high or past the map edge). Edits there are not saved.";
        for (int save = 0; save < 2; ++save) {
            std::vector<uint8_t> store;
            FakeList l = regions_test::make_list(store);
            regions_test::add_entry(l, base_id, alo, ahi);  // the base saves chunk (0,0,0)
            const std::vector<uint8_t> original(l.a.data, l.a.data + 0x30);
            const int warnings = kb::warnings;
            kb::after_save_regions(0x1000, ok, &l.a, sites);
            check(kiln_entries_load(l.a) && regions_test::every_chunk_saved(l.a, valid, true),
                  "mixed save list keeps every valid chunk and appends only loadable boxes");
            check(std::memcmp(l.a.data, original.data(), original.size()) == 0,
                  "the game's base entry is byte-identical after filtering Kiln's boxes");
            check(kb::warnings == warnings + 1 && kb::last_warning == warning,
                  "each world save warns once with the skipped count and plain reason, even with a cached unchanged plan");
            check(kb::g_chunks == mixed && bytes("LOAD-LIMITS") == records,
                  "skipping un-loadable chunks changes neither memory records nor their persisted JSON");
        }
        // The unreadable-base and broken-call-site fallbacks must use the same filtered plan too.
        for (uintptr_t ret : {uintptr_t{0x1000}, uintptr_t{0x2000}, uintptr_t{0x3000}}) {
            std::vector<uint8_t> store;
            FakeList l = regions_test::make_list(store);
            const float far_lo[3] = {-3000.f, -3000.f, -3000.f}, far_hi[3] = {-3016.f, -3016.f, -3016.f};
            regions_test::add_entry(l, base_id, far_lo, far_hi);  // unreadable bounds; do not repair the game's entry
            const std::vector<uint8_t> original(l.a.data, l.a.data + 0x30);
            const int warnings = kb::warnings;
            kb::after_save_regions(ret, ok, &l.a, kb::CallSites{0, 0x2000, 0x3000});
            check(kiln_entries_load(l.a) && regions_test::every_chunk_saved(l.a, valid, false) &&
                      std::memcmp(l.a.data, original.data(), original.size()) == 0,
                  "world save, ECS publish and entity callback fallbacks all get filtered Kiln boxes, native entries unchanged");
            check(kb::warnings == warnings + (ret == 0x1000 ? 1 : 0),
                  "fallback warns for a possible world save, not for known ECS publish or entity callback calls");
            if (ret == 0x1000) {
                FakeList again = regions_test::make_list(store);
                kb::after_save_regions(ret, ok, &again.a, kb::CallSites{});
                check(kb::warnings == warnings + 1, "repeated unknown callers do not flood the log with omissions");
            }
        }
        kb::g_chunks = {{0, -135, 0}, {0, -32, 0}};
        kb::g_boxes_stale = true;
        {
            std::vector<uint8_t> store;
            FakeList l = regions_test::make_list(store);
            const int warnings = kb::warnings;
            kb::after_save_regions(0x1000, ok, &l.a, sites);
            check(l.a.count == 0 && kb::warnings == warnings + 1 && kb::last_warning.find("left out 2 kept") != std::string::npos,
                  "a save with only un-loadable chunks appends nothing but still warns once");
        }
        kb::g_chunks = valid;
        kb::g_boxes_stale = true;
        {
            std::vector<uint8_t> store;
            FakeList l = regions_test::make_list(store);
            const int warnings = kb::warnings;
            kb::after_save_regions(0x1000, ok, &l.a, sites);
            check(kb::warnings == warnings, "no chunks skipped: no outside-area warning");
        }
        // Property-style sets around all six faces, with adjacent chunks across them and enough scattered runs to
        // exercise coarse bounding boxes as well as exact merges. Check the actual appended, rounded float bounds.
        uint64_t seed = 0x6a09e667f3bcc909ull;
        auto rnd = [&] { seed ^= seed << 13; seed ^= seed >> 7; seed ^= seed << 17; return seed; };
        bool loads = true, saved = true, capped = true;
        for (int round = 0; round < 240; ++round) {
            kb::ChunkSet chunks, wanted;
            const int32_t centres[3] = {round % 2 ? -31 : 670, round % 3 ? -31 : 286, round % 2 ? 670 : -31};
            for (int i = 0; i < 200; ++i) {
                std::array<int32_t, 3> c{};
                for (int k = 0; k < 3; ++k) c[k] = centres[k] + static_cast<int32_t>(rnd() % 18) - 9;
                chunks.insert(c);
            }
            for (int x = -32; x <= -30; ++x)
                for (int y = 285; y <= 287; ++y)
                    for (int z = 669; z <= 671; ++z) chunks.insert({x, y, z});
            for (const auto& c : chunks) if (loadable_chunk(c)) wanted.insert(c);
            kb::g_chunks = chunks;
            kb::g_boxes_stale = true;
            std::vector<uint8_t> store;
            FakeList l = regions_test::make_list(store);
            kb::after_save_regions(0x1000, ok, &l.a, sites);
            loads = loads && kiln_entries_load(l.a);
            saved = saved && regions_test::every_chunk_saved(l.a, wanted, false);
            capped = capped && regions_test::max_kiln_positions(l.a) <= 512;
        }
        check(loads, "random mixed sets: every exact, merged, coarse and split Kiln box satisfies the loader's strict limits");
        check(saved, "random mixed sets: filtering loses no loadable kept chunk");
        check(capped, "random mixed sets that fit the budget stay within the normal 512-position target");
        kb::ChunkSet line;
        for (int x = 0; x < 174; ++x) line.insert({x, 0, 0});
        std::vector<uint8_t> store;
        FakeList l = regions_test::make_list(store);
        for (const auto& b : kb::boxes_for_chunks(line)) kb::append(&l.a, b, 0);
        check(l.a.count == 1 && regions_test::every_chunk_saved(l.a, line, false),
              "174 adjacent kept chunks share one record rather than adding twenty Flame Altars");
        bind("SAVE");
    }
    {
        // Inspect the actual appended entries, not the planner's own coverage counters. Limit the oracle's work
        // before expanding any box, including when testing a broken implementation.
        auto represented = [&](const kb::GameArray& list) {
            kb::ChunkSet found;
            if (list.count > 224 || !kiln_entries_load(list) || regions_test::max_kiln_positions(list) > 1024) return found;
            for (uint64_t i = 0; i < list.count; ++i) {
                const uint8_t* e = list.data + i * 0x30;
                if (!regions_test::is_kiln(e)) continue;
                float lo[3], hi[3];
                std::memcpy(lo, e + 0x10, sizeof lo);
                std::memcpy(hi, e + 0x20, sizeof hi);
                for (int x = std::floor(lo[0] / 16); x <= std::floor(hi[0] / 16); ++x)
                    for (int y = std::floor(lo[1] / 16); y <= std::floor(hi[1] / 16); ++y)
                        for (int z = std::floor(lo[2] / 16); z <= std::floor(hi[2] / 16); ++z)
                            if (kb::g_chunks.count({x, y, z})) found.insert({x, y, z});
            }
            return found;
        };
        auto with_bases = [&](std::vector<uint8_t>& store, int n, bool readable = true) {
            FakeList l = regions_test::make_list(store);
            const float lo[3] = {8000, 160, 8000}, hi[3] = {8016, 176, 8016};
            for (int i = 0; i < n; ++i) regions_test::add_entry(l, base_id, readable ? lo : hi, readable ? hi : lo);
            return l;
        };
        for (int spacing : {1, 2}) {
            kb::g_chunks.clear();
            for (int i = 0; i < 8212; ++i) kb::g_chunks.insert({spacing * (i % 32), i / 1024, spacing * (i / 32 % 32)});
            kb::g_boxes_stale = true;
            for (int n : {16, 128}) {
                std::vector<uint8_t> store;
                FakeList l = with_bases(store, n);
                const int warnings = kb::warnings;
                kb::after_save_regions(0x1000, ok, &l.a, sites);
                check(l.a.count + 32 <= 256 && represented(l.a) == kb::g_chunks && kb::warnings == warnings,
                      "8,212 compact or scattered kept chunks plus 16 or 128 bases fit with 32 other records reserved");
            }
        }
        // Two long thin builds with a gap in each. Splitting only the longest axis cuts both in half,
        // even though the two rows easily fit in two records. Only their endpoints are kept.
        kb::g_chunks = {{0, 0, 0}, {500, 0, 0}, {0, 100, 200}, {500, 100, 200}};
        kb::g_boxes_stale = true;
        {
            std::vector<uint8_t> store;
            FakeList l = with_bases(store, 222);
            kb::after_save_regions(0x1000, ok, &l.a, sites);
            check(l.a.count == 224 && represented(l.a) == kb::g_chunks,
                  "two slots cover two long scattered builds without cutting through both and dropping their ends");
        }
        // Far enough apart that even a 1,024-position box can't hold enough points to keep all 8,212.
        kb::g_chunks.clear();
        for (int i = 0; i < 8212; ++i) kb::g_chunks.insert({24 * (i % 26), 22 * (i / 676), 24 * (i / 26 % 26)});
        kb::g_boxes_stale = true;
        for (int n : {16, 128}) {
            std::vector<uint8_t> store;
            FakeList l = with_bases(store, n);
            const int warnings = kb::warnings;
            kb::after_save_regions(0x1000, ok, &l.a, sites);
            const auto found = represented(l.a);
            check(l.a.count == 224 && !found.empty() && found.size() < 8212 && kb::warnings == warnings + 1 &&
                      kb::last_warning.find(std::to_string(8212 - found.size()) + " would need") != std::string::npos,
                  "far-scattered builds use the available slots, stay in bounds, and report exactly the uncovered chunks");
        }
        kb::g_chunks = {{0, 0, 0}, {150, 150, 150}, {280, 280, 280}};
        kb::g_boxes_stale = true;
        {
            std::vector<uint8_t> store;
            FakeList l = with_bases(store, 222);
            kb::after_save_regions(0x1000, ok, &l.a, sites);
            check(represented(l.a) == kb::ChunkSet{{0, 0, 0}, {150, 150, 150}},
                  "equally useful boxes get scarce slots in order of lowest corner");
        }
        kb::g_chunks.clear();
        for (int x = 0; x < 513; ++x) kb::g_chunks.insert({x, 10, 0});
        const auto dense = kb::g_chunks;
        kb::g_chunks.insert({666, 260, 666});  // cannot share the dense box, even with coarser packing
        kb::g_chunks.insert({0, -32, 0});
        kb::g_boxes_stale = true;
        // Same unreadable bounds on every call. The count, not the number of decoded bounds, sets the budget.
        // Check cache invalidation, selection under pressure and the two non-save callers in fallback mode.
        for (int n : {16, 223, 224, 223}) {
            kb::g_next_unknown_warning = {};  // a later save, beyond the warning interval
            std::vector<uint8_t> save_entries;
            for (uintptr_t ret : {uintptr_t{0x1000}, uintptr_t{0x2000}, uintptr_t{0x3000}}) {
                std::vector<uint8_t> store;
                FakeList l = with_bases(store, n, false);
                int warnings = kb::warnings;
                kb::after_save_regions(ret, ok, &l.a, kb::CallSites{0, 0x2000, 0x3000});
                auto found = represented(l.a);
                check(l.a.count <= 224 && (n == 224 ? found.empty() : n == 223 ? found == dense : found.size() == 514),
                      "a tight budget coarsens the 513-chunk build first, drops the isolated chunk last, and saturates at zero slots");
                std::vector<uint8_t> appended(l.a.data + n * 0x30, l.a.data + l.a.count * 0x30);
                if (ret == 0x1000) save_entries = appended;
                check(appended == save_entries && kb::warnings == warnings + (ret == 0x1000),
                      "save, ECS publish and entity fallback get identical entries; only a possible save warns, once");
                if (n >= 223 && ret == 0x1000)
                    check(kb::last_warning.find(n == 224 ? "514 would need" : "1 would need") != std::string::npos,
                          "one omission warning includes the count lost to the record budget as well as the world edge");
            }
        }
    }
    kb::g_chunks = kept;
    kb::g_boxes_stale = true;
    kb::regions_flush();
    check(bytes("SAVE") == json_before, "the saves above leave the kept-chunk JSON byte for byte as it was");

    // kiln.build's kept_chunks (since 0.2.0-dev.33.2): a read-only copy of the store, with what the last save's region list said
    {
        const auto keep_chunk = [](int32_t cx, int32_t cy, int32_t cz) {
            const int32_t origin[3] = {cx * 32 + 5, cy * 32 + 5, cz * 32 + 5};  // inside the chunk, not on its corner
            const uint32_t dims[3] = {1, 1, 1};
            kb::regions_keep(origin, dims);
        };
        using Key = std::array<int32_t, 3>;
        const auto keys = [](const std::vector<kb::KeptChunk>& v) {
            std::vector<Key> out;
            for (const auto& k : v) out.push_back({k.chunk[0], k.chunk[1], k.chunk[2]});
            return out;
        };
        bind("KEPT-EMPTY");
        check(kb::regions_kept_chunks().empty(), "a world that keeps nothing lists nothing");
        check(!kb::g_dirty && kb::g_chunks.empty(), "asking for the list keeps and releases nothing");

        bind("KEPT-A");
        keep_chunk(2, 0, 0), keep_chunk(0, 0, 0), keep_chunk(-1, 3, 5), keep_chunk(0, 1, 0), keep_chunk(2, 0, 0);
        auto list = kb::regions_kept_chunks();
        check(keys(list) == std::vector<Key>{{-1, 3, 5}, {0, 0, 0}, {0, 1, 0}, {2, 0, 0}},
              "the list holds each kept chunk once, in ascending (x, y, z) order, whichever order they were kept in");
        check(list.size() == kb::g_chunks.size() &&
                  std::equal(list.begin(), list.end(), kb::g_chunks.begin(), [](const kb::KeptChunk& a, const Key& b) {
                      return a.chunk[0] == b[0] && a.chunk[1] == b[1] && a.chunk[2] == b[2];
                  }),
              "the list matches the store's contents");
        check(std::none_of(list.begin(), list.end(), [](const kb::KeptChunk& k) { return k.base_known || k.in_base; }),
              "before any save read the game's region list, nothing is known about bases");

        // a world save read the game's list: one altar of 120 m (chunks 0..6 whole, 7 on its edge)
        const std::vector<kb::RegionBounds> altar_list{kb::RegionBounds{{0.f, 0.f, 0.f}, {120.f, 120.f, 120.f}}};
        {
            std::lock_guard lock(kb::g_mu);
            kb::plan_locked(&altar_list, kb::kBaseSlots);
        }
        list = kb::regions_kept_chunks();
        check(keys(list).size() == 4 && list[0].base_known && !list[0].in_base,
              "after a save the list says the bases are known; a chunk outside every base is not in one");
        check(list[1].base_known && list[1].in_base && list[2].base_known && list[2].in_base && list[3].base_known && list[3].in_base,
              "after a save the chunks the game's entries save whole say so");
        check(kb::g_boxes_stale == false, "reading the list does not invalidate the save's plan");
        {
            std::lock_guard lock(kb::g_mu);
            kb::plan_locked(nullptr, kb::kBaseSlots);  // a save whose list could not be read
        }
        list = kb::regions_kept_chunks();
        check(std::none_of(list.begin(), list.end(), [](const kb::KeptChunk& k) { return k.base_known || k.in_base; }),
              "a save whose region list could not be read leaves the bases unknown, not outside");

        // a copy: changing it, or the store after it, changes neither
        list = kb::regions_kept_chunks();
        const auto snapshot = list;
        list.clear();
        check(kb::regions_kept_chunks().size() == 4 && kb::g_chunks.size() == 4, "emptying the copy leaves the store alone");
        keep_chunk(9, 9, 9);
        check(snapshot.size() == 4 && kb::regions_kept_chunks().size() == 5, "a chunk kept after the copy is not in it, and is in the next");
        const int32_t o[3] = {0, 32, 0};  // the cells of chunk (0, 1, 0)
        const uint32_t dims[3] = {32, 32, 32};
        check(kb::regions_release(o, dims) == 1 && snapshot.size() == 4, "a release is not in an earlier copy");
        check(keys(kb::regions_kept_chunks()) == std::vector<Key>{{-1, 3, 5}, {0, 0, 0}, {2, 0, 0}, {9, 9, 9}},
              "the next copy has what the store has: the released chunk is gone");

        // another world's list is not this one's, and the world's own file is read by a first call after a start
        bind("KEPT-B");
        check(kb::regions_kept_chunks().empty(), "another world starts with its own (empty) list");
        keep_chunk(1, 1, 1);
        list = kb::regions_kept_chunks();
        check(list.size() == 1 && !list[0].base_known, "the region list of another world's save is not kept for this one");
        kb::regions_flush();
        kb::close_locked();            // the server stopped
        kb::identity = "KEPT-B";       // ... and started again: nothing has touched the store yet
        check(keys(kb::regions_kept_chunks()) == std::vector<Key>{{1, 1, 1}}, "the first read after a start sees the world's file");
        kb::close_locked();
        kb::identity.clear();
    }
    {
        // P1-6: save_regions_actions only runs voxel_save_reset / transient_before_save for WorldSave (or unknown
        // callers that may be a save via a foreign hook / unresolved site), never for BaseZones / BaseQuery / GameOnly.
        const kb::CallSites known{0x1000, 0x2000, 0x3000};
        const auto ws = kb::save_regions_actions(kb::judge_caller(0x1000, {}, known));
        check(ws.reset_voxel_save && ws.compact_transient && ws.begin_voxel_save && ws.append_boxes,
              "P1-6: WorldSave resets voxel save, compacts transient journal, begins voxel save, and appends boxes");
        for (uintptr_t non_save : {uintptr_t{0x2000}, uintptr_t{0x3000}}) {
            const auto act = kb::save_regions_actions(kb::judge_caller(non_save, {}, known));
            check(!act.reset_voxel_save && !act.compact_transient && !act.begin_voxel_save && !act.append_boxes,
                  "P1-6: BaseZones/BaseQuery skip voxel_save_reset, transient_before_save, voxel_save_begin, and boxes");
        }
        const std::vector<kb::Frame> game_frames = {
            {0x4000, kb::Place::Game, "", 0},
            {0x4100, kb::Place::Game, "", 0},
        };
        const auto game_only = kb::save_regions_actions(kb::judge_caller(0x4000, game_frames, known));
        check(!game_only.reset_voxel_save && !game_only.compact_transient && !game_only.begin_voxel_save &&
                  !game_only.append_boxes,
              "P1-6: unknown GameOnly caller runs no save-side actions");
        const std::vector<kb::Frame> foreign_frames = {
            {0x7000, kb::Place::Other, "other.dll", 0x10},
            {0x4100, kb::Place::Game, "", 0},
        };
        const auto foreign = kb::save_regions_actions(kb::judge_caller(0x7000, foreign_frames, known));
        check(!foreign.reset_voxel_save && !foreign.compact_transient && !foreign.begin_voxel_save && foreign.append_boxes,
              "P1-6: foreign hook unknown caller appends boxes without disturbing a save in progress");
        const std::vector<kb::Frame> deeper_base = {
            {0x7000, kb::Place::Other, "other.dll", 0x10},
            {0x2000, kb::Place::Game, "", 0},
        };
        const auto deeper_bz = kb::save_regions_actions(kb::judge_caller(0x7000, deeper_base, known));
        check(!deeper_bz.reset_voxel_save && !deeper_bz.compact_transient && !deeper_bz.begin_voxel_save &&
                  !deeper_bz.append_boxes,
              "P1-6: deeper BaseZones behind foreign hook skips save-side actions");
        const std::vector<kb::Frame> deeper_save = {
            {0x7000, kb::Place::Other, "other.dll", 0x10},
            {0x1000, kb::Place::Game, "", 0},
        };
        const auto deeper_ws = kb::save_regions_actions(kb::judge_caller(0x7000, deeper_save, known));
        check(deeper_ws.reset_voxel_save && deeper_ws.compact_transient && deeper_ws.begin_voxel_save &&
                  deeper_ws.append_boxes,
              "P1-6: deeper WorldSave behind foreign hook runs full save-side actions");
        const kb::CallSites unresolved{0, 0x2000, 0x3000};
        const auto unres_bz = kb::save_regions_actions(kb::judge_caller(0x2000, {}, unresolved));
        check(!unres_bz.reset_voxel_save && !unres_bz.compact_transient && !unres_bz.begin_voxel_save &&
                  unres_bz.append_boxes,
              "P1-6: BaseZones never compacts transient even when world_save call site is unresolved");
        const auto unres_unk = kb::save_regions_actions(kb::judge_caller(0x5000, {}, unresolved));
        check(!unres_unk.reset_voxel_save && !unres_unk.compact_transient && !unres_unk.begin_voxel_save &&
                  unres_unk.append_boxes,
              "P1-6: unresolved world_save unknown caller only appends boxes");
    }
    std::filesystem::remove_all(dir);
    std::printf("regions: %d passed, %d failed\n", passed, failed);
    return failed ? 1 : 0;
}

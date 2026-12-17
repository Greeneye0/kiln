// SPDX-License-Identifier: MIT
// Run the actual save handler through the generated function gate. No game or player data.
#include "../voxel_save.cpp"
#include "../../../plugins/emf/tests/fake_game_types.h"
#include "services/game_functions_core.h"
#include <cassert>
#include <cstdio>
#include <thread>

namespace kb {
namespace {
using namespace voxel_save;
KilnApi api{};
KilnWorldApi world{};
KilnTypesApi types{};
KilnBaseRulesApi rules{};
VoxelWorld grid{};
Zone zones[2]{};
Array<Zone> bzs{zones, 2, 2};
Array<Zone>* active_bzs = &bzs;
// Small synthetic VoxelWorld with colliding GUID keys and a wrapped probe chain.
struct MaterialMap {
    uint64_t* bits;
    uint64_t capacity;
    Id* keys;
    uint8_t* values;
    uint32_t count;
};
struct Editor {
    void* store;
    std::array<Id, 256> guids;
    MaterialMap map;
} editor{};
Level level{0x724bf568, 8, 1, 2, 1, 5};
uint64_t world_id = 1, step = 1;
bool on_tick = true, missing = false, have_level = true, switch_world = false, gate_on = true;
bool remap_during_read = false;
bool close_from_thread_during_read = false;
uint16_t baked_cell = 0;
std::string config_dir;
void* fail_once = nullptr;
int reads = 0, warnings = 0, infos = 0, debugs = 0;
int sleep_in_read_ms = 0;
const void* active_ts_table = nullptr;
int ts_enters = 0, ts_leaves = 0, ts_depth = 0, ts_notes = 0;
uint64_t ts_next_tok = 1, ts_active_tok = 0;
bool ts_tokens_ok = true;
std::string ts_active_name, ts_observed_in_read, ts_last_note_name;
float ts_last_note_ms = 0.0f;
}
const KilnApi* g_api = &api;
const KilnWorldApi* g_world = &world;
KilnOwner g_owner = 1;
Layout L;
Features F;
void logf(int severity, const char*, ...) {
    if (severity == KILN_LOG_WARN) ++warnings;
    else if (severity == KILN_LOG_INFO) ++infos;
    else if (severity == KILN_LOG_DEBUG) ++debugs;
}
bool tick_thread() { return on_tick; }
uintptr_t server_world() { return 1; }
const VoxelWorld* vox() { return &grid; }
bool block_base_available() { return true; }
void block_base_fault() { std::abort(); }
int block_base_brick(uintptr_t editor, const int32_t brick[3], KilnVoxel* cells, KilnOwner) {
    assert(editor == grid.voxels && (brick[0] == 8 || brick[0] == 9 || brick[0] == 24) && !brick[1] && !brick[2]);
    ++reads;
    ts_observed_in_read = ts_active_name;
    if (sleep_in_read_ms > 0) std::this_thread::sleep_for(std::chrono::milliseconds(sleep_in_read_ms));
    if (missing) return 0;
    if (switch_world) ++world_id;
    if (remap_during_read) kb::editor.map.values[0] = 1;
    if (close_from_thread_during_read) {
        close_from_thread_during_read = false;
        std::thread([] { voxel_save_world_closed(); }).join();
    }
    std::fill_n(cells, 512, baked_cell);
    return 1;
}
bool seh_copy(void* dst, const void* src, size_t n) {
    if (dst == fail_once) {
        fail_once = nullptr;
        return false;
    }
    std::memcpy(dst, src, n);
    return true;
}
uint32_t fnv1a(std::string_view text, uint32_t h) {
    for (auto c : text) h = (h ^ uint8_t(c)) * 16777619u;
    return h;
}
} // namespace kb

int main(int argc, char** argv) {
    using namespace kb;
    using namespace kb::voxel_save;
    fake_game_types::Catalog catalog;
    catalog.add_struct("keen::ecs::AttributeComponent", 8,
                       {{"rootId", 0}, {"storageOffset", 4}, {"flags", 6}, {"storageCount", 7}}, {4, 2, 1, 1});
    catalog.add_struct("keen::ecs::Level", 16, {{"dataStorage", 8}}, {8});
    catalog.add_enum("keen::ecs::AttributeFlags", {{"Initialized", 0}});
    types = fake_game_types::api(&catalog);
    rules.header = {sizeof rules, KILN_BASE_RULES_VERSION};
    rules.state = [](char* dst, size_t cap, size_t* n) -> KilnResult {
        const char json[] = R"({"table":true,"original":{"sizes":[[],[40,40,40],[80,80,80],[120,120,120],[160,160,160],[160,160,160]]},"effective":{"sizes":[[],[80,80,80],[80,80,80],[239,239,239],[239,239,239],[239,239,239]]}})";
        assert(cap >= sizeof json);
        *n = sizeof json - 1;
        std::memcpy(dst, json, sizeof json);
        return KILN_OK;
    };
    api.service = [](KilnStr name, uint32_t) -> const void* {
        if (sv(name) == KILN_TYPES_SERVICE) return &types;
        if (sv(name) == KILN_BASE_RULES_SERVICE) return &rules;
        if (sv(name) == KILN_TICKSTATS_HOST_SERVICE) return active_ts_table;
        return nullptr;
    };
    api.session = [](KilnSessionInfo* info) -> KilnResult {
        info->lifecycle = 1;
        info->worlds[KILN_WORLD_SERVER] = 1;
        info->sessions[KILN_WORLD_SERVER] = world_id;
        info->steps[KILN_WORLD_SERVER] = step;
        return KILN_OK;
    };
    api.singleton = [](uintptr_t, KilnStr name) {
        assert(sv(name) == "BuildZoneSystem");
        return reinterpret_cast<uintptr_t>(active_bzs);
    };
    api.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        const auto key = sv(name);
        if (key == "players/attr.level") *out = 0x724bf568;
        else if (key == "build/world.material_guids") *out = offsetof(Editor, guids);
        else if (key == "build/world.material_map") *out = offsetof(Editor, map);
        else if (key == "content/hmap.bits") *out = offsetof(MaterialMap, bits);
        else if (key == "content/hmap.capacity") *out = offsetof(MaterialMap, capacity);
        else if (key == "content/hmap.count") *out = offsetof(MaterialMap, count);
        else if (key == "content/hmap.keys") *out = offsetof(MaterialMap, keys);
        else if (key == "content/hmap.values") *out = offsetof(MaterialMap, values);
        else return KILN_ERR_NOT_FOUND;
        return KILN_OK;
    };
    world.component = [](KilnEntity altar, uint32_t hash, uint32_t* n) -> const void* {
        assert(altar >= 10 && altar < 10 + active_bzs->count && hash == ecs_hash("Level"));
        *n = sizeof level;
        return have_level ? &level : nullptr;
    };
    kiln::gate::GameFunctionsEnv env{};
    env.resolve_symbol = [](void*, std::string_view, uintptr_t* out) {
        *out = 0x1234;
        return true;
    };
    env.feature_on = [](void*, std::string_view name) { return name != "build.voxel_save" || gate_on; };
    env.install_entry_hook = [](void*, uint32_t, uintptr_t, uint32_t, uint32_t, bool, KilnTypedFn, void*, KilnHandle* out) -> KilnResult {
        *out = 1;
        return KILN_OK;
    };
    kiln::gate::GameFunctionsCore core(env);
    gf::bind(core.table());
    auto fake = gf::build::voxelSaveRecord::set_fake([](void*, void*, const void*, const void*) -> uint8_t { return 1; });
    int decodes = 0;
    auto decoder = gf::build::baseBrickDecode::set_fake([&](void* result, void* dst, void* src) {
        struct Span { void* data; uint64_t count; } in, out;
        std::memcpy(&in, src, sizeof in);
        std::memcpy(&out, dst, sizeof out);
        assert(in.count == 1 && *static_cast<uint8_t*>(in.data) == 42 && out.count == 512);
        std::memset(out.data, 0, sizeof(Cells));
        *static_cast<uint8_t*>(result) = 0;
        ++decodes;
        return result;
    });
    assert(argc == 2);
    config_dir = argv[1];
    api.path = [](int32_t kind, char* dst, size_t cap, size_t* n) -> KilnResult {
        assert(kind == KILN_PATH_CONFIG && cap > config_dir.size());
        *n = config_dir.size();
        std::memcpy(dst, config_dir.c_str(), *n + 1);
        return KILN_OK;
    };
    const auto config = std::filesystem::path(config_dir) / "build.json";
    std::ofstream(config) << R"({"compactBaseTerrain":false,"fixBaseWaterSave":true})";
    voxel_save_install(true);
    assert(!installed && !warnings);
    std::filesystem::remove(config);
    gate_on = false;
    voxel_save_install(true);
    assert(!installed && warnings == 1);
    gate_on = true;
    voxel_save_install(false);
    assert(!installed && warnings == 1);
    voxel_save_install(true);
    assert(installed);
    F.zones = F.persist = true;
    L.bzs_bases = L.world_store = 0;
    L.level = 6;
    L.zone_entity = 64;
    L.zone_abandoned = 70;
    void* store = &grid;
    editor.store = store;
    uint64_t bits = 9;
    Id keys[4] = {{7},{},{},{3}};
    uint8_t values[4] = {2,0,0,1};
    editor.map = {&bits, 4, keys, values, 2};
    editor.guids[1] = keys[3];
    editor.guids[2] = keys[0];
    grid.voxels = reinterpret_cast<uintptr_t>(&editor);
    grid.tile[0] = grid.tile[1] = 256;
    grid.tiles[0] = grid.tiles[1] = 80;
    Region base{{42}, {{-40,-40,-40}, {40,40,40}}};
    Array<Region> list{&base, 1, 1};
    zones[0].abandoned = 1;
    zones[1].id = base.id;
    zones[1].altar = 10;
    for (int i = 0; i < 3; ++i) {
        zones[1].lo[i] = -(40LL << 32);
        zones[1].hi[i] = 40LL << 32;
    }
    Bytes original(header_size + 72);
    original[0] = 6;
    std::memcpy(original.data() + 1, editor.guids.data(), sizeof editor.guids);
    original[header_size] = 64;
    original[header_size + 6] = 6;
    original[header_size + 8] = 1;
    Array<uint8_t> blob{};
    const void* materials = editor.guids.data();
    auto save = [&](bool compacted, const Bytes* replacement = nullptr) {
        auto data = original;
        blob = {data.data(), data.size(), data.size()};
        auto call = gf::build::voxelSaveRecord::invoke_for_test(&blob, store, &base.box, materials);
        assert(call.ok() && call.value == 1 && blob.data == data.data() && blob.capacity == original.size());
        if (replacement) {
            assert(blob.count == replacement->size() && std::equal(replacement->begin(), replacement->end(), data.begin()));
        } else assert(data == original && blob.count == (compacted ? header_size : original.size()));
    };
    auto prepare = [&] { voxel_save_begin(&list, &bzs); };
    prepare();
    save(true); // original level 1, despite 80 m effective size
    save(false); // extra Kiln box outside the captured prefix
    assert(reads == 1);
    original[header_size + 8] = 3;
    baked_cell = 0xff02;
    values[0] = 1; // identical forward table, loader remaps slot 2 to slot 1
    prepare();
    save(false);
    values[0] = 2;
    bits = 8; // unknown GUID would load as air
    prepare();
    save(false);
    bits = 9;
    original[17] ^= 1;
    prepare();
    save(false); // header differs from the game argument
    materials = original.data() + 1;
    prepare();
    save(false); // argument and header agree with one another, but differ from the baked world's table
    materials = editor.guids.data();
    original[17] ^= 1;
    // Even a table identical to the world's can have a duplicate GUID that loads into another slot.
    editor.guids[2] = editor.guids[1];
    std::memcpy(original.data() + 1, editor.guids.data(), sizeof editor.guids);
    prepare();
    save(false);
    editor.guids[2] = keys[0];
    std::memcpy(original.data() + 1, editor.guids.data(), sizeof editor.guids);
    original[header_size + 8] = 1;
    baked_cell = 0;
    original[0] = 5;
    const int before = warnings;
    for (int i = 0; i < 2; ++i) {
        prepare();
        save(false);
    }
    assert(warnings == before + 1);
    original[0] = 6;
    have_level = false;
    prepare();
    save(false);
    have_level = true;
    zones[1].altar = 0;
    prepare();
    save(false);
    zones[1].altar = 10;
    prepare();
    voxel_save_reset(); // another list builder ran, without a qualified world-save caller
    save(false);
    prepare();
    ++step;
    save(false);
    L.level = 5;
    prepare();
    save(false);
    L.level = 6;
    grid.tile[0] = 64;
    grid.tiles[0] = 1;
    prepare();
    save(false); // edge of grid, even if the adapter would return matching cells
    grid.tile[0] = 256;
    grid.tiles[0] = 80;
    original[header_size + 2] = 0xe0; // Y = -32 cells, no baked brick below the floor
    original[header_size + 3] = 0xff;
    prepare();
    save(false);
    original[header_size + 2] = 0;
    original[header_size + 3] = 0x20; // Y = 8192 cells, past the grid ceiling
    prepare();
    save(false);
    original[header_size + 2] = original[header_size + 3] = 0;
    level.current = 2;
    prepare();
    save(false); // stock level 2
    level.current = 0;
    prepare();
    save(false);
    level.current = 1;
    ++base.id[0];
    prepare();
    save(false);
    --base.id[0];
    prepare();
    ++world_id;
    save(false);
    prepare();
    ++base.box.lo[0];
    save(false);
    --base.box.lo[0];
    on_tick = false;
    prepare();
    on_tick = true;
    save(false);
    assert(reads == 1);
    missing = true;
    prepare();
    save(false);
    missing = false;
    // The v6 length includes two trailing check bytes. Only the intervening byte goes to the fake codec.
    auto tag = original.begin() + header_size + 8;
    *tag = 0xc0;
    original.insert(tag + 1, {3, 42, 0x41, 0x79}); // low 16 bits of XXH3 over 1024 zero bytes
    prepare();
    save(true);
    assert(reads == 3 && decodes == 1);
    // A kept edit alongside a cleared descriptor means publication changes bytes as well.
    original[header_size + 13] = 2;
    prepare();
    fail_once = &blob.count; // publishing the new size fails, forcing rollback
    save(false);
    assert(reads == 5 && decodes == 2 && !fail_once);
    auto kept = original;
    kept[header_size + 8] = 0;
    kept.erase(kept.begin() + header_size + 9, kept.begin() + header_size + 13);
    prepare();
    save(true, &kept);
    voxel_save_reset(); // clear cache so the cold-path mid-read session switch runs
    const auto prior = reads;
    switch_world = true;
    prepare();
    save(false); // reader changed session after admission
    assert(reads > prior);
    switch_world = false;
    // Actual gate, all altar levels and a fractional 239 m box. Slot two's mapping now agrees.
    for (int i = 0; i < 3; ++i) {
        zones[1].lo[i] = -(239LL << 31);
        zones[1].hi[i] = 239LL << 31;
        base.box.lo[i] = -119.5f;
        base.box.hi[i] = 119.5f;
    }
    original.resize(header_size + 72);
    std::fill(original.begin() + header_size + 8, original.end(), 0);
    original[header_size] = 192; // x = 96 m, outside every stock size
    original[header_size + 8] = 3;
    baked_cell = 0xff02;
    for (level.current = 1; level.current <= 5; ++level.current) {
        prepare();
        save(true);
    }
    level.current = 5;
    voxel_save_reset(); // clear cache so the cold-path mid-read material remap runs
    remap_during_read = true;
    prepare();
    save(false);
    assert(values[0] == 1); // changed inside the reader, caught by the second map check
    remap_during_read = false;
    values[0] = 2;

    // Stock-size zones (160 m at levels 4-5), even when a world has > 16 bases, are never compacted
    // and never trigger baked reads or warnings.
    constexpr size_t many = 35;
    std::array<Zone, many> stock_zones{};
    std::array<Region, many> stock_regions{};
    for (size_t i = 0; i < many; ++i) {
        stock_regions[i].id = {uint8_t(i + 1)};
        stock_zones[i].id = stock_regions[i].id;
        stock_zones[i].altar = 10 + i;
        for (int a = 0; a < 3; ++a) {
            // Distinct bounds, each containing the synthetic brick at x = 96 m.
            const int64_t center = a == 0 ? 24 + i : 0;
            stock_zones[i].lo[a] = (center - 80) * (1LL << 32);
            stock_zones[i].hi[a] = (center + 80) * (1LL << 32);
            stock_regions[i].box.lo[a] = float(center - 80);
            stock_regions[i].box.hi[a] = float(center + 80);
        }
    }
    Array<Zone> stock_bzs{stock_zones.data(), many, many};
    Array<Region> stock_list{stock_regions.data(), many, many};
    active_bzs = &stock_bzs;
    const int reads_before_stock = reads;
    const int warnings_before_stock = warnings;
    for (uint32_t lvl : {4u, 5u}) {
        level.current = lvl;
        voxel_save_begin(&stock_list, &stock_bzs);
        // Prior refusal tests have already consumed one-shot warnings. A rejected
        // list must not pass this check merely by leaving the bytes untouched.
        assert(plan.records.size() == many && plan.next == 0);
        for (size_t i = 0; i < many; ++i) {
            assert(plan.records[i].altar == stock_zones[i].altar && !plan.records[i].stock);
            auto data = original;
            blob = {data.data(), data.size(), data.size()};
            auto call = gf::build::voxelSaveRecord::invoke_for_test(&blob, store, &stock_regions[i].box, materials);
            assert(plan.next == i + 1);
            assert(call.ok() && call.value == 1 && blob.count == original.size() && data == original);
        }
    }
    assert(reads == reads_before_stock && warnings == warnings_before_stock);
    // Same list, with the last zone enlarged. Earlier stock entries must not
    // suppress or shift the one eligible writer after them.
    stock_zones.back() = zones[1];
    stock_zones.back().altar = 10 + many - 1;
    stock_zones.back().id = stock_regions.back().id;
    stock_regions.back().box = base.box;
    voxel_save_reset(); // cold baseline for the enlarged tail entry
    voxel_save_begin(&stock_list, &stock_bzs);
    assert(plan.records.size() == many && plan.records.back().stock);
    for (size_t i = 0; i < many; ++i) {
        auto data = original;
        blob = {data.data(), data.size(), data.size()};
        auto call = gf::build::voxelSaveRecord::invoke_for_test(&blob, store, &stock_regions[i].box, materials);
        assert(call.ok() && call.value == 1 && data == original);
        assert(blob.count == (i + 1 == many ? header_size : original.size()));
    }
    assert(reads == reads_before_stock + 1 && warnings == warnings_before_stock);
    active_bzs = &bzs;

    // ---- Session-scoped compaction cache hook integration tests ----
    {
        voxel_save_reset();
        level.current = 1; // stock 40 m inside 239 m box; x=64 (32 m) and x=192 (96 m) are both in ring
        baked_cell = 0;
        const auto append_chunk = [](Bytes& dst, int16_t x, std::initializer_list<Bytes> blocks) {
            const int16_t key[4] = {x, 0, 0, 6};
            const auto* kp = reinterpret_cast<const uint8_t*>(key);
            dst.insert(dst.end(), kp, kp + sizeof key);
            for (const auto& blk : blocks) dst.insert(dst.end(), blk.begin(), blk.end());
            dst.insert(dst.end(), 64 - blocks.size(), 0);
        };
        const Bytes compressed_zero{0xc0, 3, 42, 0x41, 0x79};

        // Two-chunk enlarged record: chunk x=64 (block 0 compressed zero, block 1 uniform air -> both cleared)
        // and chunk x=192 (block 0 compressed zero -> cleared).
        original.assign(header_size, 0);
        original[0] = 6;
        std::memcpy(original.data() + 1, editor.guids.data(), sizeof editor.guids);
        append_chunk(original, 64, {compressed_zero, {1}});
        append_chunk(original, 192, {compressed_zero});

        // Save 1 (cold): compacts both chunks, reads=3, decodes=2, logs INFO (record + pass summary).
        int r0 = reads, d0 = decodes, i0 = infos;
        prepare();
        save(true);
        assert(reads == r0 + 3 && decodes == d0 + 2);
        assert(infos == i0 + 2); // compacted record + pass finished summary

        // Save 2 (identical enlarged blob): Tier 1 exact cache hit -> 0 reads, 0 decodes, 0 INFO logs!
        r0 = reads; d0 = decodes; i0 = infos;
        const int dbg0 = debugs;
        ++step;
        prepare();
        save(true);
        assert(reads == r0 && decodes == d0);
        assert(infos == i0 && debugs > dbg0);

        // Save 3 (edit ONLY chunk x=192 block 0 to uniform {3} != baked_cell 0):
        // Tier 2 incremental -> chunk x=64 reused (0 reads, 0 decodes!), ONLY chunk x=192 rebuilt (1 read, 0 decodes).
        original.assign(header_size, 0);
        original[0] = 6;
        std::memcpy(original.data() + 1, editor.guids.data(), sizeof editor.guids);
        append_chunk(original, 64, {compressed_zero, {1}});
        append_chunk(original, 192, {{3}});
        Bytes expected_edited(header_size, 0);
        expected_edited[0] = 6;
        std::memcpy(expected_edited.data() + 1, editor.guids.data(), sizeof editor.guids);
        append_chunk(expected_edited, 192, {{3}});
        r0 = reads; d0 = decodes; i0 = infos;
        ++step;
        prepare();
        save(true, &expected_edited);
        assert(reads == r0 + 1 && decodes == d0);
        assert(infos == i0 + 2); // incremental compacted record + pass finished summary

        // Save 4 (repeat Save 3 bytes): Tier 1 hit publishes exact edited compacted blob with 0 reads/decodes/INFO!
        r0 = reads; d0 = decodes; i0 = infos;
        ++step;
        prepare();
        save(true, &expected_edited);
        assert(reads == r0 && decodes == d0 && infos == i0);

        // voxel_save_reset_plan() clears only the pending plan, preserving the session cache across autosaves.
        prepare();
        voxel_save_reset_plan();
        save(false); // plan was cleared so this save call is ignored
        r0 = reads; d0 = decodes; i0 = infos;
        prepare();
        save(true, &expected_edited); // still hits Tier 1 cache!
        assert(reads == r0 && decodes == d0 && infos == i0);

        // voxel_save_reset() clears BOTH plan and cache -> next save runs cold (reads all 3 ring blocks again).
        voxel_save_reset();
        r0 = reads; d0 = decodes;
        prepare();
        save(true, &expected_edited);
        assert(reads == r0 + 3 && decodes == d0 + 1);

        // voxel_save_world_closed() clears cache -> next save runs cold.
        voxel_save_world_closed();
        r0 = reads; d0 = decodes;
        prepare();
        save(true, &expected_edited);
        assert(reads == r0 + 3 && decodes == d0 + 1);

        // Unchanged enlarged record: Save A runs cold (reads=1), Save B hits Tier 1 (0 reads, 0 INFO).
        voxel_save_reset();
        original.assign(header_size, 0);
        original[0] = 6;
        std::memcpy(original.data() + 1, editor.guids.data(), sizeof editor.guids);
        append_chunk(original, 192, {{3}});
        r0 = reads; d0 = decodes; i0 = infos;
        prepare();
        save(false); // Unchanged
        assert(reads == r0 + 1 && decodes == d0);
        assert(infos == i0 + 1); // pass finished summary (cold == 1)
        r0 = reads; d0 = decodes; i0 = infos;
        ++step;
        prepare();
        save(false); // Tier 1 Unchanged hit
        assert(reads == r0 && decodes == d0 && infos == i0);

        // Scope change (world_id) clears cache.
        ++world_id;
        r0 = reads;
        prepare();
        save(false);
        assert(reads == r0 + 1);

        // Scope change (columns_x via grid.tiles[0]) clears cache.
        grid.tiles[0] = 79;
        r0 = reads;
        prepare();
        save(false);
        assert(reads == r0 + 1);
        grid.tiles[0] = 80;

        // Failed publish() does not populate cache.
        voxel_save_reset();
        original.assign(header_size, 0);
        original[0] = 6;
        std::memcpy(original.data() + 1, editor.guids.data(), sizeof editor.guids);
        append_chunk(original, 192, {compressed_zero});
        r0 = reads; d0 = decodes;
        prepare();
        fail_once = &blob.count;
        save(false); // publish failed -> not cached
        assert(reads == r0 + 1 && decodes == d0 + 1 && !fail_once);
        r0 = reads; d0 = decodes;
        prepare();
        save(true); // must run cold because failed publish was not cached
        assert(reads == r0 + 1 && decodes == d0 + 1);

        // Multi-record pass where the final record is stock-size still logs the pass summary for earlier rebuilt records.
        voxel_save_reset();
        std::array<Zone, 2> mixed_zones{};
        std::array<Region, 2> mixed_regions{};
        mixed_zones[0] = zones[1];
        mixed_zones[0].altar = 10;
        mixed_zones[0].id = {1};
        mixed_regions[0] = {mixed_zones[0].id, base.box};
        // Zone 1 is stock-size 40m at level 1.
        mixed_zones[1].altar = 11;
        mixed_zones[1].id = {2};
        mixed_regions[1].id = mixed_zones[1].id;
        for (int a = 0; a < 3; ++a) {
            mixed_zones[1].lo[a] = -(20LL << 32);
            mixed_zones[1].hi[a] = (20LL << 32);
            mixed_regions[1].box.lo[a] = -20.0f;
            mixed_regions[1].box.hi[a] = 20.0f;
        }
        Array<Zone> mixed_bzs{mixed_zones.data(), 2, 2};
        Array<Region> mixed_list{mixed_regions.data(), 2, 2};
        active_bzs = &mixed_bzs;
        i0 = infos;
        voxel_save_begin(&mixed_list, &mixed_bzs);
        for (size_t idx = 0; idx < 2; ++idx) {
            auto data = original;
            blob = {data.data(), data.size(), data.size()};
            auto call = gf::build::voxelSaveRecord::invoke_for_test(&blob, store, &mixed_regions[idx].box, materials);
            assert(call.ok() && call.value == 1);
            assert(blob.count == (idx == 0 ? header_size : original.size()));
        }
        assert(infos == i0 + 2); // 1 for compacted record 0 + 1 pass summary on final (stock) record 1

        // Multi-record pass where the final record hits an early warn() skip STILL logs the pass summary once.
        voxel_save_reset();
        mixed_zones[1] = zones[1];
        mixed_zones[1].altar = 11;
        mixed_zones[1].id = {2};
        mixed_zones[1].lo[0] += 4LL << 32;
        mixed_zones[1].hi[0] += 4LL << 32;
        mixed_regions[1] = {mixed_zones[1].id, base.box};
        mixed_regions[1].box.lo[0] += 4.0f;
        mixed_regions[1].box.hi[0] += 4.0f;
        i0 = infos;
        voxel_save_begin(&mixed_list, &mixed_bzs);
        for (size_t idx = 0; idx < 2; ++idx) {
            missing = (idx == 1); // record 0 compacts cold; final record 1 returns early with Skip::Baked
            auto data = original;
            blob = {data.data(), data.size(), data.size()};
            auto call = gf::build::voxelSaveRecord::invoke_for_test(&blob, store, &mixed_regions[idx].box, materials);
            assert(call.ok() && call.value == 1);
            assert(blob.count == (idx == 0 ? header_size : original.size()));
        }
        missing = false;
        assert(infos == i0 + 2); // 1 for compacted record 0 + 1 pass summary even though final record warned
        active_bzs = &bzs;

        // Cross-thread voxel_save_reset() invalidates the tick thread's thread_local plan AND clears the cache.
        voxel_save_reset();
        r0 = reads; d0 = decodes;
        prepare();
        save(true); // seed cache
        assert(reads == r0 + 1 && decodes == d0 + 1);
        prepare(); // sets tick thread's thread_local plan
        const int w0 = warnings;
        std::thread([] { voxel_save_reset(); }).join();
        r0 = reads; d0 = decodes;
        save(false); // must silently ignore invalidated plan (0 reads, 0 warnings)
        assert(reads == r0 && decodes == d0 && warnings == w0);
        r0 = reads; d0 = decodes;
        prepare();
        save(true); // cache was also cleared by the other thread -> runs cold
        assert(reads == r0 + 1 && decodes == d0 + 1);

        // Cross-thread voxel_save_world_closed() mid-compaction aborts publish, clears plan, and prevents stale commit.
        voxel_save_reset();
        r0 = reads; d0 = decodes; i0 = infos;
        prepare();
        close_from_thread_during_read = true;
        save(false); // mid-read world_closed on another thread rejects publication & commit
        assert(!close_from_thread_during_read && reads == r0 + 1 && decodes == d0 + 1);
        assert(infos == i0); // aborted pass emits no summary
        assert(plan.records.empty());
        r0 = reads; d0 = decodes;
        prepare();
        save(true); // must run cold (stale mid-compaction result was NOT committed)
        assert(reads == r0 + 1 && decodes == d0 + 1);
    }

    // ---- Native hold attribution & slow-note tests (kiln.internal.tickstats.host v2 + v1 fallback) ----
    {
        auto reset_ts = [&] {
            ts_enters = ts_leaves = ts_depth = ts_notes = 0;
            ts_next_tok = 1;
            ts_active_tok = 0;
            ts_tokens_ok = true;
            ts_active_name.clear();
            ts_observed_in_read.clear();
            ts_last_note_name.clear();
            ts_last_note_ms = 0.0f;
            sleep_in_read_ms = 0;
        };

        KilnTickStatsHostApi ts_v2{};
        ts_v2.header = {sizeof ts_v2, KILN_TICKSTATS_HOST_VERSION};
        ts_v2.note_slow = [](const char* name, size_t len, float ms) {
            ++ts_notes;
            ts_last_note_name.assign(name, len);
            ts_last_note_ms = ms;
        };
        ts_v2.enter_hold = [](const char* name, size_t len) -> uint64_t {
            ++ts_enters;
            ++ts_depth;
            ts_active_tok = ts_next_tok++;
            ts_active_name.assign(name, len);
            return ts_active_tok;
        };
        ts_v2.leave_hold = [](uint64_t tok) {
            ++ts_leaves;
            if (tok != ts_active_tok || ts_depth <= 0) ts_tokens_ok = false;
            --ts_depth;
            ts_active_tok = 0;
            ts_active_name.clear();
        };

        active_ts_table = &ts_v2;

        // 1. Fast enlarged compaction: enters & leaves "kiln-build voxel save" around read/compaction, no note_slow.
        reset_ts();
        voxel_save_reset();
        level.current = 1;
        prepare();
        save(true);
        assert(ts_observed_in_read == "kiln-build voxel save");
        assert(ts_enters == 1 && ts_leaves == 1 && ts_depth == 0 && ts_tokens_ok);
        assert(ts_notes == 0);

        // 2. Slow enlarged compaction (>= 50 ms): enters/leaves hold AND calls note_slow ONCE (no duplicate pass call).
        reset_ts();
        voxel_save_reset();
        sleep_in_read_ms = 60;
        prepare();
        save(true);
        sleep_in_read_ms = 0;
        assert(ts_observed_in_read == "kiln-build voxel save");
        assert(ts_enters == 1 && ts_leaves == 1 && ts_depth == 0 && ts_tokens_ok);
        assert(ts_notes == 1 && ts_last_note_name == "kiln-build voxel save" && ts_last_note_ms >= 50.0f);

        // 2b. Multi-record pass where each record is < 50 ms (~15 ms) but total pass >= 50 ms (~60 ms) reports once.
        reset_ts();
        voxel_save_reset();
        std::array<Zone, 4> slow_zones{};
        std::array<Region, 4> slow_regions{};
        for (size_t idx = 0; idx < slow_zones.size(); ++idx) {
            slow_zones[idx] = zones[1];
            slow_zones[idx].altar = 10 + static_cast<uint32_t>(idx);
            slow_zones[idx].id = {uint8_t(idx + 10)};
            slow_zones[idx].lo[0] += static_cast<int64_t>(idx * 4) << 32;
            slow_zones[idx].hi[0] += static_cast<int64_t>(idx * 4) << 32;
            slow_regions[idx] = {slow_zones[idx].id, base.box};
            slow_regions[idx].box.lo[0] += static_cast<float>(idx * 4);
            slow_regions[idx].box.hi[0] += static_cast<float>(idx * 4);
        }
        Array<Zone> slow_bzs{slow_zones.data(), slow_zones.size(), slow_zones.size()};
        Array<Region> slow_list{slow_regions.data(), slow_regions.size(), slow_regions.size()};
        active_bzs = &slow_bzs;
        sleep_in_read_ms = 15;
        voxel_save_begin(&slow_list, &slow_bzs);
        for (size_t idx = 0; idx < slow_zones.size(); ++idx) {
            auto data = original;
            blob = {data.data(), data.size(), data.size()};
            auto call = gf::build::voxelSaveRecord::invoke_for_test(&blob, store, &slow_regions[idx].box, materials);
            assert(call.ok() && call.value == 1 && blob.count == header_size);
        }
        sleep_in_read_ms = 0;
        active_bzs = &bzs;
        assert(ts_enters == 4 && ts_leaves == 4 && ts_depth == 0 && ts_tokens_ok);
        assert(ts_notes == 1 && ts_last_note_name == "kiln-build voxel save" && ts_last_note_ms >= 50.0f);

        // 3. Early-warn abort path (Skip::Baked) still leaves the hold cleanly (no leaked hold).
        reset_ts();
        voxel_save_reset();
        missing = true;
        prepare();
        save(false);
        missing = false;
        assert(ts_observed_in_read == "kiln-build voxel save");
        assert(ts_enters == 1 && ts_leaves == 1 && ts_depth == 0 && ts_tokens_ok);

        // 4. Stock-size base does NOT enter the voxel-save hold.
        reset_ts();
        voxel_save_reset();
        Region stock_base{{42}, {{-80, -80, -80}, {80, 80, 80}}};
        Zone stock_zone = zones[1];
        for (int a = 0; a < 3; ++a) {
            stock_zone.lo[a] = -(80LL << 32);
            stock_zone.hi[a] = 80LL << 32;
        }
        Array<Zone> one_stock_bzs{&stock_zone, 1, 1};
        Array<Region> one_stock_list{&stock_base, 1, 1};
        active_bzs = &one_stock_bzs;
        level.current = 4; // 160m stock at level 4 -> not enlarged
        voxel_save_begin(&one_stock_list, &one_stock_bzs);
        {
            auto data = original;
            blob = {data.data(), data.size(), data.size()};
            auto call = gf::build::voxelSaveRecord::invoke_for_test(&blob, store, &stock_base.box, materials);
            assert(call.ok() && call.value == 1 && blob.count == original.size());
        }
        assert(ts_enters == 0 && ts_leaves == 0 && ts_depth == 0 && ts_notes == 0);
        active_bzs = &bzs;
        level.current = 1;

        // 5. Smaller v1 table (header + note_slow only): skips v2 enter_hold/leave_hold safely and still calls note_slow.
        struct TickStatsV1 {
            KilnServiceHeader header;
            void(KILN_CALL* note_slow)(const char* name, size_t len, float ms);
        };
        TickStatsV1 ts_v1{{sizeof(TickStatsV1), 1u}, ts_v2.note_slow};
        active_ts_table = &ts_v1;
        reset_ts();
        voxel_save_reset();
        sleep_in_read_ms = 60;
        prepare();
        save(true);
        sleep_in_read_ms = 0;
        assert(ts_enters == 0 && ts_leaves == 0 && ts_depth == 0);
        assert(ts_notes == 1 && ts_last_note_name == "kiln-build voxel save" && ts_last_note_ms >= 50.0f);

        // 5b. Version 0 table header is rejected cleanly.
        TickStatsV1 ts_v0{{sizeof(TickStatsV1), 0u}, ts_v2.note_slow};
        active_ts_table = &ts_v0;
        reset_ts();
        voxel_save_reset();
        sleep_in_read_ms = 60;
        prepare();
        save(true);
        sleep_in_read_ms = 0;
        assert(ts_enters == 0 && ts_notes == 0);

        // 6. Null api.service on minimal mock KilnApi works cleanly without crashing.
        active_ts_table = nullptr;
        auto saved_service = api.service;
        reset_ts();
        voxel_save_reset();
        prepare();
        api.service = nullptr;
        save(true);
        api.service = saved_service;
        assert(ts_enters == 0 && ts_notes == 0);
    }

    std::puts("voxel save: simulated world save, level selection, refusal paths, rollback, cache and hold attribution passed");
}

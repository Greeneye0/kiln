// SPDX-License-Identifier: MIT
// Run the actual save handler through the generated function gate. No game or player data.
#include "../voxel_save.cpp"
#include "../../../plugins/emf/tests/fake_game_types.h"
#include "services/game_functions_core.h"
#include <cassert>
#include <cstdio>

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
Level level{0x724bf568, 8, 1, 2, 1, 5};
uint64_t world_id = 1;
bool on_tick = true, missing = false;
void* fail_once = nullptr;
int reads = 0;
}
const KilnApi* g_api = &api;
const KilnWorldApi* g_world = &world;
KilnOwner g_owner = 1;
Layout L;
Features F;
void logf(int, const char*, ...) {}
bool tick_thread() { return on_tick; }
uintptr_t server_world() { return 1; }
const VoxelWorld* vox() { return &grid; }
bool block_base_available() { return true; }
void block_base_fault() { std::abort(); }
int block_base_brick(uintptr_t editor, const int32_t brick[3], KilnVoxel* cells, KilnOwner) {
    assert(editor == grid.voxels && (brick[0] == 8 || brick[0] == 9) && !brick[1] && !brick[2]);
    ++reads;
    if (missing) return 0;
    std::fill_n(cells, 512, 0);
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

int main() {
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
        const char json[] = R"({"table":true,"original":{"sizes":[[],[40,40,40],[80,80,80]]},"effective":{"sizes":[[],[80,80,80],[80,80,80]]}})";
        assert(cap >= sizeof json);
        *n = sizeof json - 1;
        std::memcpy(dst, json, sizeof json);
        return KILN_OK;
    };
    api.service = [](KilnStr name, uint32_t) -> const void* {
        if (sv(name) == KILN_TYPES_SERVICE) return &types;
        if (sv(name) == KILN_BASE_RULES_SERVICE) return &rules;
        return nullptr;
    };
    api.session = [](KilnSessionInfo* info) -> KilnResult {
        info->lifecycle = 1;
        info->worlds[KILN_WORLD_SERVER] = 1;
        info->sessions[KILN_WORLD_SERVER] = world_id;
        return KILN_OK;
    };
    api.singleton = [](uintptr_t, KilnStr name) {
        assert(sv(name) == "BuildZoneSystem");
        return reinterpret_cast<uintptr_t>(&bzs);
    };
    api.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        assert(sv(name) == "players/attr.level");
        *out = 0x724bf568;
        return KILN_OK;
    };
    world.component = [](KilnEntity altar, uint32_t hash, uint32_t* n) -> const void* {
        assert(altar == 10 && hash == ecs_hash("Level"));
        *n = sizeof level;
        return &level;
    };
    kiln::gate::GameFunctionsEnv env{};
    env.resolve_symbol = [](void*, std::string_view, uintptr_t* out) {
        *out = 0x1234;
        return true;
    };
    env.feature_on = [](void*, std::string_view) { return true; };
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
    voxel_save_install(true);
    assert(installed);
    F.zones = F.persist = true;
    L.bzs_bases = L.world_store = 0;
    L.level = 6;
    L.zone_entity = 64;
    L.zone_abandoned = 70;
    void* store = &grid;
    grid.voxels = reinterpret_cast<uintptr_t>(&store);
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
    original[header_size] = 64;
    original[header_size + 6] = 6;
    original[header_size + 8] = 1;
    Array<uint8_t> blob{};
    auto save = [&](bool compacted) {
        auto data = original;
        blob = {data.data(), data.size(), data.size()};
        auto call = gf::build::voxelSaveRecord::invoke_for_test(&blob, store, &base.box, original.data() + 1);
        assert(call.ok() && call.value == 1 && blob.data == data.data() && blob.capacity == original.size());
        assert(data == original && blob.count == (compacted ? header_size : original.size()));
    };
    auto prepare = [&] { voxel_save_begin(&list, &bzs); };
    prepare();
    save(true); // original level 1, despite 80 m effective size
    save(false); // extra Kiln box outside the captured prefix
    assert(reads == 1);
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
    std::puts("voxel save: simulated world save, level selection, refusal paths and rollback passed");
}

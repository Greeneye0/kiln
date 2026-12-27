// SPDX-License-Identifier: MIT
#include "services/game_functions_core.h"
#include "../entities.cpp"

#include <cstdio>
#include <cstdlib>
#include <memory>

namespace kw {
const KilnApi* g_api;
KilnOwner g_owner = 1;
Layout L;
Features F;
std::atomic<uintptr_t> g_world{0};
thread_local bool t_in_program = false;
bool in_system = false;
uint32_t KILN_CALL in_program() { return t_in_program || in_system; }

const void* blocked_address = nullptr;
uint32_t failed_component = 0;
const int64_t xyz[] = {1ll << 32, 2ll << 32, 3ll << 32};
bool seh_copy(void* out, const void* source, size_t size) {
    if (source == blocked_address) return false;
    std::memcpy(out, source, size);
    return true;
}
void logf(int, const char*, ...) {}
}

namespace {
struct Map {
    uint64_t capacity;
    const uint64_t* bits;
    const uint32_t* keys;
    const void* values;
    uint32_t count;
};
struct Registry { Map components; };
struct Storage { const Registry* registry; Map entities; };
struct World { Storage storage; };
struct Row { const uint64_t* layout; uint32_t id; };

void check(bool condition, const char* message) {
    if (condition) return;
    std::fprintf(stderr, "%s\n", message);
    std::exit(1);
}

// world.getComponent through the Gate's game functions (as kiln.world calls it): entity 1 has the component, any
// other entity has none, and kw::failed_component faults (the engine call did not complete).
std::unique_ptr<kiln::gate::GameFunctionsCore> g_gf;
void init_gf() {
    kiln::gate::functions::bind(nullptr);
    kiln::gate::GameFunctionsEnv env{};
    env.side = KILN_SIDE_SERVER;
    env.resolve_symbol = [](void*, std::string_view, uintptr_t* out) -> bool {
        *out = 0x2000;
        return true;
    };
    env.install_entry_hook = [](void*, uint32_t, uintptr_t, uint32_t, uint32_t, bool, KilnTypedFn, void*, KilnHandle* out) -> KilnResult {
        *out = 1;
        return KILN_OK;
    };
    g_gf = std::make_unique<kiln::gate::GameFunctionsCore>(env);
    kiln::gate::functions::bind(g_gf->table());
    KilnHandle fake = 0;
    g_gf->set_fake(
        kiln::gate::functions::world::getComponent::kStableId,
        [](KilnCallFrame* frame, void*) -> KilnResult {
            const auto entity = static_cast<uint32_t>(frame->gpr[3]);
            if (entity == kw::failed_component) return KILN_GF_ERR_FAULTED;
            auto* out = reinterpret_cast<kw::Slice*>(frame->gpr[0]);
            *out = entity == 1 ? kw::Slice{kw::xyz, sizeof kw::xyz} : kw::Slice{};
            frame->rax = frame->gpr[0];
            return KILN_OK;
        },
        nullptr, &fake);
}
}

int main() {
    init_gf();
    const uint64_t present = 1, absent = 0, occupied = 3, one_key = 2;
    const uint32_t ids[] = {1, 2}, component_keys[] = {0, 1};
    const uint16_t component_types[] = {0, 0};
    const Row first{&present, 1}, second{&absent, 2};
    const Row* records[] = {&first, &second};
    Registry registry{{64, &one_key, component_keys, component_types, 1}};
    World world{{&registry, {64, &occupied, ids, records, 2}}};
    KilnApi api{};
    api.on_tick_thread = [] { return true; };
    kw::g_api = &api;
    kw::L.map = {offsetof(Map, bits), offsetof(Map, capacity), offsetof(Map, keys), offsetof(Map, values), offsetof(Map, count)};
    kw::L.world_storage = offsetof(World, storage);
    kw::L.storage_entities = offsetof(Storage, entities);
    kw::L.reg_components = offsetof(Registry, components);
    kw::L.entity_layout = offsetof(Row, layout);
    kw::L.entity_id = offsetof(Row, id);
    kw::F.find = kw::F.entities = true;
    kw::g_world.store(reinterpret_cast<uintptr_t>(&world));

    kw::g_transform_source = {{0, 8, 16}};
    KilnVec3 at{};
    check(kw::position(1, &at) == KILN_OK && at.x == 1 && at.y == 2 && at.z == 3,
          "a position-only component is readable");
    kw::blocked_address = kw::xyz;
    at.x = 99;
    check(kw::position(1, &at) == KILN_ERR_NOT_FOUND && at.x == 99,
          "an unreadable position leaves the output unchanged");
    kw::blocked_address = nullptr;

    KilnEntity out[3]{};
    uint32_t count = 9;
    kw::t_in_program = true;
    check(kw::find(1, out, 2, &count, 64) == KILN_ERR_WRONG_THREAD && !count,
          "a program on the tick thread cannot scan a changing entity map");
    kw::t_in_program = false;
    kw::in_system = true;
    count = 9;
    check(kw::find(1, out, 2, &count, 64) == KILN_ERR_WRONG_THREAD && !count,
          "a system callback cannot scan a changing entity map");
    kw::in_system = false;
    check(kw::find(1, out, 2, &count, 64) == KILN_OK && count == 1 && out[0] == 1,
          "the bounded scan excludes an entity with a known absent component");
    records[1] = nullptr;
    check(kw::find(1, out, 2, &count, 64) == KILN_ERR_NOT_FOUND && count == 0,
          "an occupied row without a readable entity record is not a complete scan");
    check(kw::find(1, out, 2, &count) == KILN_OK && count == 1,
          "legacy Find retains its best-effort behavior");
    records[1] = &second;
    kw::failed_component = 2;
    check(kw::find(1, out, 2, &count, 64) == KILN_ERR_NOT_FOUND && count == 0,
          "a faulted component lookup must not be treated as absence");
    kw::failed_component = 0;
    kw::blocked_address = &ids[1];
    check(kw::find(1, out, 2, &count, 64) == KILN_ERR_NOT_FOUND && count == 0,
          "an unreadable occupied key must not be omitted");
    kw::blocked_address = nullptr;
    world.storage.entities.count = 3;
    check(kw::find(1, out, 3, &count, 64) == KILN_ERR_NOT_FOUND && count == 0,
          "count and occupancy disagreement makes the scan incomplete");
    world.storage.entities.count = 2;
    check(kw::find(1, out, 2, &count, 32) == KILN_ERR_BUFFER_TOO_SMALL && count == 0,
          "a scan rejects a map beyond its slot limit");
    registry.components.capacity = 128;
    check(kw::find(1, out, 2, &count, 64) == KILN_ERR_BUFFER_TOO_SMALL && count == 0,
          "the component registry obeys the same slot limit");
    registry.components.capacity = 64;
    check(kw::find(2, out, 2, &count, 64) == KILN_ERR_NOT_FOUND && count == 0,
          "unknown component membership cannot prove an empty scan");
    const auto live = kw::g_world.load();
    check(kw::find_layout_matches(live, 1, 0) && !kw::find_layout_matches(live, 1, 1),
          "combat may use only the verified bitset column");
    kw::blocked_address = &component_types[1];
    check(!kw::find_layout_matches(live, 1, 0), "an unreadable registry must fall back");
    kw::blocked_address = nullptr;
    kw::g_find_mode.store(0);
    records[1] = &first;  // entity 2 appears to have the component by layout, but not by GetComponent
    check(!kw::find_layout_matches(live, 1, 0) &&
              kw::find(1, out, 2, &count) == KILN_OK && count == 1 && kw::g_find_mode.load() == 2 &&
              !kw::find_layout_matches(live, 1, 0),
          "unchecked and rejected bitsets must not be used for combat");
    std::puts("bounded placement find: passed");
}

// SPDX-License-Identifier: MIT
#include "../entities.cpp"

#include <cstdio>
#include <cstdlib>

namespace kw {
const KilnApi* g_api;
Fns fn;
Layout L;
Features F;
std::atomic<uintptr_t> g_world{0};
thread_local bool t_in_program = false;

const void* blocked_address = nullptr;
uint32_t failed_component = 0;
bool seh_copy(void* out, const void* source, size_t size) {
    if (source == blocked_address) return false;
    std::memcpy(out, source, size);
    return true;
}
bool seh_get_component(uintptr_t, uint32_t, uint32_t entity, Slice* out) {
    if (entity == failed_component) return false;
    static const uint64_t sample = 0;
    *out = entity == 1 ? Slice{&sample, sizeof sample} : Slice{};
    return true;
}
bool seh_get_transform(uintptr_t, uint32_t, const void**) { return false; }
bool seh_get_template_component(uintptr_t, uint32_t, uint32_t, const void**) { return false; }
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
}

int main() {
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

    KilnEntity out[3]{};
    uint32_t count = 0;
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
    std::puts("bounded placement find: passed");
}

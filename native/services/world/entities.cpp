// SPDX-License-Identifier: MIT
// gate: binder frame (kiln.world: the Gate's frame back-end and frame kind; component reads, tracked writes, CAS, programs and wraps are its engine side: gate_frame.h)
// Entity access on the tick thread: components through the game's GetComponent / GetEntityTransform (core symbols),
// "every entity with component X" by walking the world's entity map and testing each entity's archetype bitset.
// Map and record layouts: docs/re/world.md ("Entity map").
#include <bit>
#include <functional>
#include <cmath>

#include "ecs_lookup.h"
#include "game_functions/world.g.h"
#include "transform_layout.h"
#include "world_internal.h"
#include "wraps.h"

namespace kw {
namespace {

namespace gf = kiln::gate::functions;

const uint32_t kCurrentTransform = 0x027ac564u;  // FNV-1a("keen::ecs::CurrentTransform")

// Fast-path self check: the first find() of each component compares the archetype-bitset answer with GetComponent.
std::atomic<int> g_find_mode{0};  // 0 = unchecked, 1 = bitset verified, 2 = bitset disagreed (GetComponent per entity)

template <class T>
T rd(uintptr_t a) {
    T v;
    std::memcpy(&v, reinterpret_cast<const void*>(a), sizeof v);
    return v;
}

bool has_by_layout(uintptr_t rec, uint16_t type) {
    const uintptr_t layout = rd<uintptr_t>(rec + L.entity_layout);
    if (!layout) return false;
    const uint64_t word = rd<uint64_t>(layout + (type >> 6) * 8);
    return (word >> (type & 63)) & 1;
}

bool has_by_call(uintptr_t world, uint32_t hash, uint32_t e) {
    Slice s{};
    return gf::world::getComponent::call(g_owner, &s, reinterpret_cast<void*>(world), hash, e).ok() && s.ptr;
}

template <class T>
bool read_at(uintptr_t base, uint64_t offset, T& value) {
    return base && offset <= UINTPTR_MAX - base &&
           seh_copy(&value, reinterpret_cast<const void*>(base + offset), sizeof value);
}

// A component's number in one of the registry's maps (`map_at` in the registry): KILN_OK with it, NOT_FOUND when that map
// has no such component or cannot be read.
KilnResult component_number(uintptr_t storage, int64_t map_at, uint32_t hash, uint32_t max_slots, uint16_t* number) {
    uintptr_t registry = 0;
    if (!read_at(storage, 0, registry) || !registry || map_at < 0) return KILN_ERR_NOT_FOUND;
    const uintptr_t map = registry + map_at;
    uint64_t slots = 0;
    uintptr_t bits = 0, keys = 0, values = 0;
    if (!read_at(map, L.map.cap, slots)) return KILN_ERR_NOT_FOUND;
    if (slots > max_slots) return KILN_ERR_BUFFER_TOO_SMALL;
    if (!slots || (slots & (slots - 1)) || !read_at(map, L.map.bits, bits) ||
        !read_at(map, L.map.keys, keys) || !read_at(map, L.map.values, values)) return KILN_ERR_NOT_FOUND;
    uint64_t slot = hash & (slots - 1);
    for (uint64_t probe = 0; probe < slots; ++probe) {
        uint64_t occupied = 0;
        uint32_t key = 0;
        if (!read_at(bits, (slot >> 6) * sizeof occupied, occupied) || !((occupied >> (slot & 63)) & 1) ||
            !read_at(keys, slot * sizeof key, key)) return KILN_ERR_NOT_FOUND;
        if (key == hash) return read_at(values, slot * sizeof *number, *number) ? KILN_OK : KILN_ERR_NOT_FOUND;
        slot = (slot + 1) & (slots - 1);
    }
    return KILN_ERR_NOT_FOUND;
}

// Placement can call a scan complete only after reading every occupied row. Probe the component through the
// guarded engine call so an archetype-layout mismatch or a fault cannot become a successful empty overlap.
KilnResult find_complete(uintptr_t world, uint32_t hash, KilnEntity* out, uint32_t capacity,
                         uint32_t* out_count, uint32_t max_slots) {
    if (!L.map.ok() || L.world_storage < 0 || L.storage_entities < 0 || L.entity_id < 0) return KILN_ERR_UNAVAILABLE;
    const uintptr_t storage = storage_of(world);
    uint16_t type = 0;
    if (const auto rc = component_number(storage, L.reg_components, hash, max_slots, &type); rc != KILN_OK) return rc;
    const uintptr_t map = storage + L.storage_entities;
    uint64_t slots = 0;
    uint32_t expected = 0;
    if (!read_at(map, L.map.cap, slots) || !read_at(map, L.map.count, expected)) return KILN_ERR_NOT_FOUND;
    if (slots > max_slots || expected > capacity) return KILN_ERR_BUFFER_TOO_SMALL;
    if (!slots || (slots & (slots - 1)) || expected > slots) return KILN_ERR_NOT_FOUND;

    uintptr_t bits = 0, keys = 0, values = 0;
    if (!read_at(map, L.map.bits, bits) || !read_at(map, L.map.keys, keys) || !read_at(map, L.map.values, values))
        return KILN_ERR_NOT_FOUND;
    uint32_t visited = 0, found = 0;
    for (uint64_t w = 0; w < (slots + 63) / 64; ++w) {
        uint64_t word = 0;
        if (!read_at(bits, w * sizeof word, word)) return KILN_ERR_NOT_FOUND;
        while (word) {
            const uint64_t slot = w * 64 + std::countr_zero(word);
            word &= word - 1;
            uint32_t entity = 0, named = 0;
            uintptr_t record = 0;
            if (slot >= slots || ++visited > expected ||
                !read_at(keys, slot * sizeof entity, entity) || !entity ||
                !read_at(values, slot * sizeof record, record) ||
                !read_at(record, L.entity_id, named) || named != entity) return KILN_ERR_NOT_FOUND;
            Slice value{};
            if (!gf::world::getComponent::call(g_owner, &value, reinterpret_cast<void*>(world), hash, entity).ok())
                return KILN_ERR_NOT_FOUND;  // a failed lookup proves nothing: the bounded scan gives no answer
            if (value.ptr) out[found++] = entity;
        }
    }
    if (visited != expected) return KILN_ERR_NOT_FOUND;
    if (out_count) *out_count = found;
    return KILN_OK;
}

}  // namespace

bool map_find_u16(uintptr_t map, uint32_t key, uint16_t* value) {
    if (!map || !L.map.ok()) return false;
    if (rd<uint32_t>(map + L.map.count) == 0) return false;
    const uint64_t cap = rd<uint64_t>(map + L.map.cap);
    if (cap == 0 || (cap & (cap - 1))) return false;
    const uintptr_t bits = rd<uintptr_t>(map + L.map.bits);
    const uintptr_t keys = rd<uintptr_t>(map + L.map.keys);
    const uintptr_t values = rd<uintptr_t>(map + L.map.values);
    if (!bits || !keys || !values) return false;
    uint64_t i = key & (cap - 1);
    for (uint64_t probes = 0; probes < cap; ++probes) {
        if (!((rd<uint64_t>(bits + (i >> 6) * 8) >> (i & 63)) & 1)) return false;
        if (rd<uint32_t>(keys + i * 4) == key) {
            if (value) *value = rd<uint16_t>(values + i * 2);
            return true;
        }
        i = (i + 1 == cap) ? 0 : i + 1;
    }
    return false;
}

void map_each_u16(uintptr_t map, const std::function<void(uint32_t key, uint16_t value)>& fn) {
    if (!map || !L.map.ok()) return;
    const uint64_t cap = rd<uint64_t>(map + L.map.cap);
    if (cap == 0 || (cap & (cap - 1)) || cap > (1u << 20)) return;
    const uintptr_t bits = rd<uintptr_t>(map + L.map.bits);
    const uintptr_t keys = rd<uintptr_t>(map + L.map.keys);
    const uintptr_t values = rd<uintptr_t>(map + L.map.values);
    if (!bits || !keys || !values) return;
    for (uint64_t i = 0; i < cap; ++i)
        if ((rd<uint64_t>(bits + (i >> 6) * 8) >> (i & 63)) & 1) fn(rd<uint32_t>(keys + i * 4), rd<uint16_t>(values + i * 2));
}

int64_t m_to_fixed(double m) { return static_cast<int64_t>(std::llround(m * 4294967296.0)); }

bool may_touch_world() { return t_in_program || g_api->on_tick_thread(); }

const void* component(KilnEntity entity, uint32_t hash, uint32_t* out_size) {
    if (out_size) *out_size = 0;
    return may_touch_world() ? component_in_step(entity, hash, out_size) : nullptr;
}

const void* component_in_step(KilnEntity entity, uint32_t hash, uint32_t* out_size) {
    if (out_size) *out_size = 0;
    const uintptr_t world = g_world.load(std::memory_order_acquire);
    if (!F.entities || !world || !entity || !hash) return nullptr;
    Slice s{};
    if (!gf::world::getComponent::call(g_owner, &s, reinterpret_cast<void*>(world), hash, entity).ok() || !s.ptr)
        return nullptr;
    if (out_size) *out_size = static_cast<uint32_t>(s.size);
    return s.ptr;
}

// ---- template values ----

namespace {
// What is known of each component a template value was asked of, by its name hash: its size (kiln.types, asked once), and
// whether a bad value of it is in the log already. Filled and read on the tick thread and on the game's workers.
constexpr uint32_t kKinds = 1024;             // kiln.types knows 634 components on the supported builds
constexpr uint32_t kKindProbe = 16;           // full there: the hash is looked up every time
constexpr uint64_t kKindLogged = 1ull << 31;  // over the size, under the hash
std::atomic<uint64_t> g_kinds[kKinds];

std::atomic<uint64_t>* kind_of(uint32_t hash) {
    for (uint32_t i = 0; i < kKindProbe; ++i) {
        auto& cell = g_kinds[(hash + i) % kKinds];
        const uint64_t held = cell.load(std::memory_order_acquire);
        if (!held || held >> 32 == hash) return &cell;
    }
    return nullptr;
}

// An entity's record: the engine's own lookup in the world's entity map, 0 when it isn't there.
uintptr_t record_of(uintptr_t storage, uint32_t entity) {
    const uintptr_t map = storage + L.storage_entities;
    uint64_t slots = 0;
    uintptr_t bits = 0, keys = 0, values = 0;
    if (!read_at(map, L.map.cap, slots) || !slots || (slots & (slots - 1)) || !read_at(map, L.map.bits, bits) ||
        !read_at(map, L.map.keys, keys) || !read_at(map, L.map.values, values)) return 0;
    uint64_t slot = ecs::engine::id_hash(entity) & (slots - 1);
    for (uint64_t probe = 0; probe < slots; ++probe, slot = (slot + 1) & (slots - 1)) {
        uint64_t occupied = 0;
        uint32_t key = 0, named = 0;
        uintptr_t record = 0;
        if (!read_at(bits, (slot >> 6) * sizeof occupied, occupied) || !((occupied >> (slot & 63)) & 1) ||
            !read_at(keys, slot * sizeof key, key)) return 0;
        if (key == entity)
            return read_at(values, slot * sizeof record, record) && read_at(record, L.entity_id, named) && named == entity ? record : 0;
    }
    return 0;
}

// The value the entity's template gives it of that component (`value`), from the template's own list, which the game fills
// an entity's slots from when it creates it; false when the list has none. GetTemplateComponent doesn't ask that: it
// tests the archetype's one component bitset, which a component's per-entity half sets as well. A component without a
// template part (DefaultInventory and 472 others of 634) has no column of slots, and the "slot" it reads is the chunk's
// own header or its list of entities. A component with both parts that was added to an entity later has in its slot
// whatever stands at place `number` of the list, because there the game takes the component's number for its place
// (`misread`: that address). docs/re/world.md "Template values".
struct Given { uintptr_t value = 0, misread = 0; };
bool template_gives(uintptr_t world, uint32_t hash, uint32_t entity, Given* out) {
    constexpr uint64_t kMost = 4096;      // more values than there are components: not a list
    struct Span { uintptr_t at; uint64_t count; } values{};
    uint16_t type = 0;
    uintptr_t info = 0;
    const uintptr_t storage = storage_of(world);
    if (component_number(storage, L.reg_templates, hash, 1u << 20, &type) != KILN_OK) return false;
    const uintptr_t record = record_of(storage, entity);
    if (!record || !read_at(record, L.entity_template, info) || !read_at(info, L.template_values, values) ||
        !values.at || values.count > kMost) return false;
    const uint64_t stride = 1ull << L.template_value_shift;
    uint8_t block[1024];                  // the entry {u16 component, .., the value's address at +8}
    for (uint64_t i = 0, n = sizeof block / stride; i < values.count; i += n) {
        n = std::min(n, values.count - i);
        if (!seh_copy(block, reinterpret_cast<const void*>(values.at + i * stride), n * stride)) return false;
        for (uint64_t k = 0; k < n; ++k)
            if (uint16_t listed; std::memcpy(&listed, block + k * stride, sizeof listed), listed == type) {
                std::memcpy(&out->value, block + k * stride + 8, sizeof out->value);
                out->misread = values.at + type * stride + 8;
                return true;
            }
    }
    return false;
}

bool readable(const void* at, uint32_t size) {
    const auto from = reinterpret_cast<uintptr_t>(at);
    uint8_t byte;
    for (uint64_t offset = 0; offset < size; offset += 4096)
        if (!read_at(from, offset, byte)) return false;
    return read_at(from, size - 1, byte);
}
}  // namespace

bool template_values_known() {
    return L.map.ok() && L.world_storage >= 0 && L.storage_entities >= 0 && L.reg_templates >= 0 && L.entity_id >= 0 &&
           L.entity_template >= 0 && L.template_values >= 0 && L.template_value_shift >= 4 && L.template_value_shift < 8;
}

// The template value of a component (GetTemplateComponent returns a bare pointer): its size is the reflected size of the
// type with that hash in kiln.types; no kiln.types or an unknown hash reads nothing.
static uint32_t reflected_size(uint32_t hash) {
    static std::atomic<const KilnTypesApi*> g_types{nullptr};  // a program update may call this on a game worker
    const KilnTypesApi* types = g_types.load(std::memory_order_acquire);
    if (!types && g_api && g_api->service) {
        const auto* t = static_cast<const KilnTypesApi*>(
            g_api->service(KilnStr{KILN_TYPES_SERVICE, sizeof(KILN_TYPES_SERVICE) - 1}, KILN_TYPES_VERSION));
        if (t && t->header.size >= offsetof(KilnTypesApi, type_info) + sizeof(void*) && t->type_by_hash && t->type_info) {
            types = t;
            g_types.store(t, std::memory_order_release);
        }
    }
    if (!types) return 0;
    const KilnType* t = types->type_by_hash(hash);
    KilnTypeInfo info{};
    info.size = sizeof info;
    return t && types->type_info(t, &info) == KILN_OK && info.hash == hash ? info.type_size : 0;
}

const void* template_component(KilnEntity entity, uint32_t hash, uint32_t* out_size) {
    if (out_size) *out_size = 0;
    const uintptr_t world = g_world.load(std::memory_order_acquire);
    if (!F.entities || !world || !entity || !hash || !may_touch_world() || !template_values_known()) return nullptr;
    std::atomic<uint64_t>* kind = kind_of(hash);
    uint64_t held = kind ? kind->load(std::memory_order_acquire) : 0;
    uint32_t size = held >> 32 == hash ? static_cast<uint32_t>(held & (kKindLogged - 1)) : 0;
    if (!size) {
        size = reflected_size(hash);
        if (!size || size >= kKindLogged) return nullptr;
        // another thread may take the cell for its component meanwhile: then this one is asked again next time
        if (held = 0; kind && !kind->compare_exchange_strong(held, uint64_t{hash} << 32 | size) && held >> 32 != hash) kind = nullptr;
    }
    Given given;
    if (!template_gives(world, hash, entity, &given)) return nullptr;
    const auto res = gf::world::getTemplateComponent::call(g_owner, reinterpret_cast<void*>(world), hash, entity);
    if (!res.ok() || !res.value) return nullptr;
    // Another pointer than the template's is one creature's own copy, or what the game misread as it put the component back.
    const void* value = res.value;
    if (uintptr_t misread = 0; reinterpret_cast<uintptr_t>(value) != given.value && read_at(given.misread, 0, misread) &&
                               misread == reinterpret_cast<uintptr_t>(value))
        value = reinterpret_cast<const void*>(given.value);
    if (!readable(value, size)) {
        if (kind && !(kind->fetch_or(kKindLogged) & kKindLogged))
            KW_W("entity %u: the game's own pointer to its template's component 0x%08x (%u bytes) leads nowhere; it reads "
                 "as none (said once for each component)", entity, hash, size);
        return nullptr;
    }
    if (out_size) *out_size = size;
    return value;
}

KilnResult template_read(KilnEntity entity, uint32_t hash, void* out, uint32_t capacity, uint32_t* out_size) {
    if (out_size) *out_size = 0;
    if (!entity || !hash || (capacity && !out)) return KILN_ERR_INVALID_ARGUMENT;
    if (!may_touch_world()) return KILN_ERR_WRONG_THREAD;
    if (!F.entities || !g_world.load(std::memory_order_acquire) || !template_values_known()) return KILN_ERR_UNAVAILABLE;
    uint32_t size = 0;
    const void* value = template_component(entity, hash, &size);
    if (!value || (capacity && !seh_copy(out, value, std::min(capacity, size)))) return KILN_ERR_NOT_FOUND;
    if (out_size) *out_size = size;
    return KILN_OK;
}

bool exists(KilnEntity entity) {
    const uintptr_t world = g_world.load(std::memory_order_acquire);
    if (!F.entities || !world || !entity || !may_touch_world()) return false;
    const auto res = gf::world::getEntityTransform::call(g_owner, reinterpret_cast<void*>(world), entity);
    return res.ok() && res.value != nullptr;
}

KilnResult transform(KilnEntity entity, KilnTransform* out) {
    if (!out || !entity) return KILN_ERR_INVALID_ARGUMENT;
    if (!F.entities || !g_transform_source.complete(kTransformMinSize)) return KILN_ERR_UNAVAILABLE;
    if (!may_touch_world()) return KILN_ERR_WRONG_THREAD;
    if (!g_world.load()) return KILN_ERR_UNAVAILABLE;
    uint32_t size = 0;
    const auto* p = component(entity, kCurrentTransform, &size);
    uint8_t bytes[kTransformMinSize];
    if (!p || size < sizeof bytes || !seh_copy(bytes, p, sizeof bytes)) return KILN_ERR_NOT_FOUND;
    return transform_decode(bytes, sizeof bytes, out) ? KILN_OK : KILN_ERR_NOT_FOUND;
}

KilnResult position(KilnEntity entity, KilnVec3* out) {
    if (!out || !entity) return KILN_ERR_INVALID_ARGUMENT;
    if (!F.entities || !g_transform_source.positions(kTransformMinSize)) return KILN_ERR_UNAVAILABLE;
    if (!may_touch_world()) return KILN_ERR_WRONG_THREAD;  // the same order as transform()
    if (!g_world.load()) return KILN_ERR_UNAVAILABLE;
    uint32_t size = 0;
    const auto* p = component(entity, kCurrentTransform, &size);
    uint8_t bytes[kTransformMinSize];
    const auto length = std::min(size, kTransformMinSize);
    if (!p || !g_transform_source.positions(length) || !seh_copy(bytes, p, length)) return KILN_ERR_NOT_FOUND;
    return transform_position(bytes, length, out) ? KILN_OK : KILN_ERR_NOT_FOUND;
}

KilnResult find(uint32_t hash, KilnEntity* out, uint32_t capacity, uint32_t* out_count, uint32_t max_slots) {
    if (out_count) *out_count = 0;
    if (!hash || (capacity && !out)) return KILN_ERR_INVALID_ARGUMENT;
    if (!F.find || !F.entities) return KILN_ERR_UNAVAILABLE;
    // A complete placement scan needs the drained tick edge, even when a
    // program or system callback happens to execute on the tick thread.
    if (!may_touch_world() || (max_slots && in_program())) return KILN_ERR_WRONG_THREAD;
    const uintptr_t world = g_world.load(std::memory_order_acquire);
    if (!world) return KILN_ERR_UNAVAILABLE;
    if (max_slots) return find_complete(world, hash, out, capacity, out_count, max_slots);
    uint16_t type = 0;
    if (!map_find_u16(registry_of(world) + L.reg_components, hash, &type)) return KILN_ERR_NOT_FOUND;
    const uintptr_t map = storage_of(world) + L.storage_entities;
    const uint64_t cap = rd<uint64_t>(map + L.map.cap);
    const uintptr_t bits = rd<uintptr_t>(map + L.map.bits);
    const uintptr_t keys = rd<uintptr_t>(map + L.map.keys);
    const uintptr_t values = rd<uintptr_t>(map + L.map.values);
    if (!cap || !bits || !keys || !values) return KILN_ERR_UNAVAILABLE;

    int mode = g_find_mode.load(std::memory_order_relaxed);
    uint32_t n = 0, checked = 0, disagree = 0;
    for (uint64_t w = 0; w < (cap + 63) / 64; ++w) {
        uint64_t word = rd<uint64_t>(bits + w * 8);
        while (word) {
            const unsigned b = static_cast<unsigned>(std::countr_zero(word));
            word &= word - 1;
            const uint64_t i = w * 64 + b;
            if (i >= cap) break;
            const uint32_t e = rd<uint32_t>(keys + i * 4);
            const uintptr_t rec = rd<uintptr_t>(values + i * 8);
            if (!e || !rec) continue;
            bool has;
            if (mode == 2) {
                has = has_by_call(world, hash, e);
            } else {
                has = has_by_layout(rec, type);
                if (mode == 0 && checked < 256) {
                    ++checked;
                    if (has != has_by_call(world, hash, e)) ++disagree;
                }
            }
            if (!has) continue;
            if (n < capacity) out[n] = e;
            ++n;
        }
    }
    if (mode == 0 && checked > 0) {
        if (disagree) {
            g_find_mode.store(2);
            KW_E("find: the archetype bitset disagreed with GetComponent for %u of %u entities; using GetComponent "
                 "per entity from now on",
                 disagree, checked);
            return find(hash, out, capacity, out_count);
        }
        g_find_mode.store(1);
        KW_I("find: archetype bitset agrees with GetComponent (%u entities checked)", checked);
    }
    if (out_count) *out_count = n;
    return n > capacity ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

// A filtered transform batch must follow find's decision to distrust the archetype bits. Also check
// that the live hash map used by find names the same column as the registration catalog.
bool find_layout_matches(uintptr_t world, uint32_t hash, uint32_t index) {
    if (!F.find || !F.entities || g_find_mode.load(std::memory_order_relaxed) != 1) return false;
    uint16_t type = 0;
    return component_number(storage_of(world), L.reg_components, hash, 65536, &type) == KILN_OK && type == index;
}

uint32_t entity_count() {
    const uintptr_t world = g_world.load(std::memory_order_acquire);
    if (!F.find || !world || !may_touch_world()) return 0;
    return rd<uint32_t>(storage_of(world) + L.storage_entities + L.map.count);
}

}  // namespace kw

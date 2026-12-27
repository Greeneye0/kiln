// SPDX-License-Identifier: MIT
// gate: binder inventoryState (the entity storage's own map, for the binders that include this)
// kiln.items: which template an entity was made from, read from the entity storage's own map (server 0x650c50). Shared by
// the crafting-stock overlay (basestock.cpp) and the containers' item filters (containers.cpp). Reads game memory without a
// guard: the caller has one. No game code runs.
#pragma once
#include <cstddef>
#include <cstdint>
#include <cstring>

namespace kitems {

struct EntityMapLayout {  // sigdb's spawn/* and items/hmap.* constants
    int64_t entity_map = 0, entity_cap = 0, entity_records = 0, rec_id = 0, rec_template = 0, hmap_bits = 0, hmap_keys = 0,
            hmap_count = 0;
    bool sane() const {
        return entity_cap > entity_map && entity_records > entity_map && hmap_keys > 0 && hmap_bits > 0 && hmap_count > 0 &&
               rec_id >= 0 && rec_template > 0;
    }
};

inline uint32_t entity_id_hash(uint32_t k) {  // the entity map's hash (ecs_lookup.h)
    uint32_t x = ((k >> 16) ^ k) * 0x45d9f3bu;
    x = ((x >> 16) ^ x) * 0x45d9f3bu;
    return (x >> 16) ^ x;
}

template <typename T>
T entity_map_read(const void* p, int64_t off) {
    T v;
    std::memcpy(&v, static_cast<const uint8_t*>(p) + off, sizeof v);
    return v;
}

// The entity's template info (it starts with the template's 16 GUID bytes), or 0: no entity, gone, or its record disagrees.
inline uintptr_t entity_template_info(const EntityMapLayout& l, uintptr_t storage, uint32_t id) {
    const auto* s = reinterpret_cast<const uint8_t*>(storage);
    if (!s || !id) return 0;
    const uint8_t* map = s + l.entity_map;
    const uint64_t cap = entity_map_read<uint64_t>(s, l.entity_cap);
    if (cap == 0 || (cap & (cap - 1)) != 0 || cap > (1ull << 26) || entity_map_read<uint32_t>(map, l.hmap_count) == 0) return 0;
    const auto* bits = entity_map_read<const uint64_t*>(map, l.hmap_bits);
    const auto* keys = entity_map_read<const uint32_t*>(map, l.hmap_keys);
    const auto* recs = entity_map_read<const uint8_t* const*>(s, l.entity_records);
    if (!bits || !keys || !recs) return 0;
    uint64_t i = entity_id_hash(id) & (cap - 1);
    for (uint64_t steps = 0; steps < cap && steps < 8192; ++steps) {
        if (!((bits[i >> 6] >> (i & 63)) & 1)) return 0;
        if (keys[i] == id) {
            const uint8_t* rec = recs[i];
            return rec && entity_map_read<uint32_t>(rec, l.rec_id) == id ? entity_map_read<uintptr_t>(rec, l.rec_template) : 0;
        }
        i = (i + 1) & (cap - 1);
    }
    return 0;
}

}  // namespace kitems

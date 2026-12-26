// SPDX-License-Identifier: MIT
// gate: binder creatureState (an entity's record and a template slot of it, through anim_time.cpp's guarded reader; nothing is written)
// An entity's record and one template slot of it, by guarded reads of the world's own tables alone.
//
// seh.cpp asks the game's own find for the record, and the gate lets that call through on the tick thread only. A player
// who plays alone or hosts has the server's world and the screen's world in one game, each stepped on its own thread: on
// the screen's thread the call is refused, so a read of the screen's world does without it. kiln.world finds its records
// the same way (entities.cpp).
//
// Nothing but the standard library: every byte comes through `read(address, out, bytes)`, so the native test runs this
// code on Linux, over plain memory.
#pragma once
#include <cstddef>
#include <cstdint>

namespace kcr::record_read {

struct Layout {
    uint64_t storage = 0, entities = 0;                // the world's entity storage; in it, the map from entity id to record
    uint64_t bits = 0, cap = 0, keys = 0, values = 0;  // the game's hash map
    uint64_t archetype = 0, chunk = 0, index = 0;      // the record
    uint64_t columns = 0;                              // the archetype's u16 column of each component
};

constexpr uint32_t kRecordId = 0x10;  // the entity's own id in its record, as in seh.cpp
constexpr uint64_t kMaxProbe = 8192;  // kiln.world's bound on the same search (ecs_lookup.h)

// The hash of the game's entity map (docs/re/spawn.md "entity map find").
inline uint32_t id_hash(uint32_t id) {
    uint32_t h = ((id >> 16) ^ id) * 0x45d9f3bu;
    h = ((h >> 16) ^ h) * 0x45d9f3bu;
    return (h >> 16) ^ h;
}

// The record of `entity` in the world at `world`, or 0: not there, or it does not read. The record must name the entity.
template <class Read>
uintptr_t record_of(const Read& read, const Layout& L, uintptr_t world, uint32_t entity) {
    const uintptr_t map = world + L.storage + L.entities;
    uint64_t cap = 0;
    uintptr_t bits = 0, keys = 0, values = 0;
    if (!read(map + L.cap, &cap, sizeof cap) || !cap || (cap & (cap - 1)) || !read(map + L.bits, &bits, sizeof bits) || !bits ||
        !read(map + L.keys, &keys, sizeof keys) || !keys || !read(map + L.values, &values, sizeof values) || !values)
        return 0;
    uint64_t slot = id_hash(entity) & (cap - 1);
    for (uint64_t probe = 0; probe < cap && probe < kMaxProbe; ++probe, slot = (slot + 1) & (cap - 1)) {
        uint64_t used = 0;
        uint32_t key = 0, named = 0;
        uintptr_t record = 0;
        if (!read(bits + (slot >> 6) * 8, &used, sizeof used) || !((used >> (slot & 63)) & 1) ||
            !read(keys + slot * 4, &key, sizeof key))
            return 0;
        if (key != entity) continue;
        return read(values + slot * 8, &record, sizeof record) && record && read(record + kRecordId, &named, sizeof named) &&
                       named == entity
                   ? record
                   : 0;
    }
    return 0;
}

// Where the record's entity keeps the address of its template's component number `type`: seh_template_slot's steps. False:
// it does not read. *slot 0: its template has no such component (a component without a column has no slot either).
template <class Read>
bool template_slot(const Read& read, const Layout& L, uintptr_t record, uint16_t type, uintptr_t* slot) {
    *slot = 0;
    uintptr_t archetype = 0, chunk = 0;
    uint64_t has = 0;
    if (!read(record + L.archetype, &archetype, sizeof archetype) || !archetype ||
        !read(archetype + static_cast<uint64_t>(type >> 6) * 8, &has, sizeof has))
        return false;
    if (!((has >> (type & 63)) & 1)) return true;
    uint16_t column = 0;
    uint32_t index = 0;
    if (!read(archetype + L.columns + static_cast<uint64_t>(type) * 2, &column, sizeof column) ||
        !read(record + L.chunk, &chunk, sizeof chunk) || !chunk || !read(record + L.index, &index, sizeof index))
        return false;
    if (column) *slot = chunk + column + static_cast<uint64_t>(index) * 8;
    return true;
}

}  // namespace kcr::record_read

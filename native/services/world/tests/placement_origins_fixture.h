// SPDX-License-Identifier: MIT
// A synthetic entity map of any size laid out as the typed origin scan reads it (placement_origins_scan.h): a power-of-
// two occupancy bitmap, key and record arrays, one archetype with CurrentTransform and one without, and one chunk of
// 56-byte transforms. Positions are signed 32.32 fixed point, as in the game.
#pragma once

#include "../placement_origins_scan.h"

#include <cassert>
#include <cstring>
#include <vector>

namespace origin_fixture {
using kw::placement::Layout;

template<class T>
uintptr_t address_of(std::vector<T>& v) { return reinterpret_cast<uintptr_t>(v.data()); }

template<class T>
void put(unsigned char* base, size_t at, T value) { std::memcpy(base + at, &value, sizeof value); }

struct BigWorld {
    // world_storage, map cap/bits/keys/values/count; entity id/layout/storage/row; column stride/offset; index, size
    Layout layout{0, 0, 8, 16, 24, 32, 16, 24, 32, 48, 128, 64, 7, 56};
    std::vector<unsigned char> map = std::vector<unsigned char>(40);
    std::vector<uint64_t> occupied;
    std::vector<uint32_t> keys;
    std::vector<uintptr_t> slots;
    std::vector<unsigned char> with = std::vector<unsigned char>(256), without = std::vector<unsigned char>(256);
    std::vector<unsigned char> chunk;
    std::vector<unsigned char> records;
    uint32_t count{};

    static constexpr size_t kRecord = 64;
    static constexpr uint32_t kFirstId = 100000;

    // `entities` occupied entries spread over a map twice their size (at least 128 slots); every 16th entity has no
    // CurrentTransform. All transforms start at (0, -500, 0), away from any test box.
    explicit BigWorld(uint32_t entities) : count(entities) {
        uint64_t cap = 128;
        while (cap < uint64_t{entities} * 2) cap <<= 1;
        occupied.assign((cap + 63) / 64, 0);
        keys.assign(cap, 0);
        slots.assign(cap, 0);
        chunk.assign(size_t{entities} * layout.runtime_size + 8, 0);
        records.assign(size_t{entities} * kRecord, 0);
        put<uint64_t>(map.data(), 0, cap);
        put<uintptr_t>(map.data(), 8, address_of(occupied));
        put<uintptr_t>(map.data(), 16, address_of(keys));
        put<uintptr_t>(map.data(), 24, address_of(slots));
        put<uint32_t>(map.data(), 32, entities);
        put<uint64_t>(with.data(), 0, uint64_t{1} << layout.index);
        put<uint16_t>(with.data(), layout.column_stride + layout.index * 2, layout.runtime_size);
        put<uint16_t>(with.data(), layout.column_offset + layout.index * 2, 0);
        for (uint32_t n = 0; n < entities; ++n) {
            const uint64_t slot = slot_of(n);
            unsigned char* record = records.data() + size_t{n} * kRecord;
            occupied[slot >> 6] |= uint64_t{1} << (slot & 63);
            keys[slot] = kFirstId + n;
            slots[slot] = reinterpret_cast<uintptr_t>(record);
            put<uint32_t>(record, layout.entity_id, kFirstId + n);
            put<uintptr_t>(record, layout.entity_layout, n % 16 == 15 ? address_of(without) : address_of(with));
            put<uintptr_t>(record, layout.entity_storage, address_of(chunk));
            put<uint32_t>(record, layout.entity_row, n);
            position(n, 0, -500, 0);
        }
    }

    uint64_t slot_of(uint32_t n) const { return (uint64_t{n} * 2 + (n & 1)) & (keys.size() - 1); }
    uintptr_t world() { return address_of(map); }
    uint32_t transforms() const { return count - count / 16; }

    void position(uint32_t n, double x, double y, double z) {
        constexpr double units = 4294967296.0;
        const size_t at = size_t{n} * layout.runtime_size;
        put<int64_t>(chunk.data(), at, static_cast<int64_t>(x * units));
        put<int64_t>(chunk.data(), at + 8, static_cast<int64_t>(y * units));
        put<int64_t>(chunk.data(), at + 16, static_cast<int64_t>(z * units));
    }

    void set_count(uint32_t value) { put<uint32_t>(map.data(), 32, value); }
};
}  // namespace origin_fixture

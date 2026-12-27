// SPDX-License-Identifier: MIT
// gate: binder frame (kiln.world: bounded read-only CurrentTransform column scan behind kiln.internal.world_origin_scan)
// CurrentTransform columns of the live server entity map. The caller verifies the profile, clock and registration
// and confirms a world-safe phase outside any ECS or system callback.
#pragma once

#include "placement_origins_api.h"
#include "services/kiln_window_clock.h"

#include <array>
#include <bit>
#include <chrono>
#include <cmath>
#include <cstring>

namespace kw::placement {
using Timer = std::chrono::steady_clock;

// The scan's bounds. One call visits at most kMaxRecords occupied map entries in a map of at most kMaxSlots slots; a
// larger map is refused (KILN_WORLD_ORIGIN_LIMIT) before any entry is read. The caller's deadline is checked while
// traversing, so a map inside the bounds that cannot finish in time defers (KILN_WORLD_ORIGIN_BUDGET), never "clear".
// kMaxRecords was 16,384 until the dedicated 27054986 lab reached 22,498 entities after one bot joined; the measured
// per-entry cost behind 65,536 is in out/scanner-limit/REPORT.md (dev.33).
inline constexpr uint64_t kMaxSlots = 4 * 1024 * 1024;
inline constexpr uint32_t kMaxRecords = 65536;

class ScanQuota {
public:
    bool take(const KilnWindowStateV1& state) {
        if (!state.world_epoch || !state.step || (state.world_epoch == epoch_ && state.step == step_)) return false;
        epoch_ = state.world_epoch;
        step_ = state.step;
        return true;
    }
private:
    uint64_t epoch_ = 0, step_ = 0;
};

struct Map {
    uint64_t slots{};
    uintptr_t occupancy{}, keys{}, records{};
    uint32_t count{};
    bool operator==(const Map&) const = default;
};

struct Layout {
    size_t world_storage{}, map_cap{}, map_bits{}, map_keys{}, map_values{}, map_count{};
    size_t entity_id{}, entity_layout{}, entity_storage{}, entity_row{}, column_stride{}, column_offset{};
    uint16_t index{}, runtime_size{};
};

struct Answer {
    uint32_t status{KILN_WORLD_ORIGIN_UNREADABLE};
    uint32_t visited{}, rows{}, hits{}, columns{};
};

template<class T>
T load(uintptr_t address) {
    T value;
    std::memcpy(&value, reinterpret_cast<const void*>(address), sizeof value);
    return value;
}

inline Map map_of(uintptr_t world, const Layout& layout) {
    const uintptr_t manager = world + layout.world_storage;
    return {load<uint64_t>(manager + layout.map_cap), load<uintptr_t>(manager + layout.map_bits),
            load<uintptr_t>(manager + layout.map_keys), load<uintptr_t>(manager + layout.map_values),
            load<uint32_t>(manager + layout.map_count)};
}

struct Column {
    uintptr_t archetype{};
    uint16_t offset{}, stride{};
};

struct FilteredRows {
    uint32_t component;
    KilnWorldOriginRow* rows;
    uint32_t capacity;
};

// Occupancy is copied in bounded 1 KiB batches. CurrentTransform column offsets and strides are confirmed once for
// every layout used by the current map, then each live record's verified column and row identify its position.
// Clock is the deadline's clock (host tests drive a counting clock through every deadline check).
template<class Clock = Timer, bool Collect = false>
Answer scan(uintptr_t world, const Layout& layout, const KilnVec3& center, const KilnVec3& half,
            typename Clock::time_point expires, const FilteredRows* filter = nullptr) {
    Answer answer{};
    if constexpr (Collect)
        if (!filter || filter->component >= 1024 || !filter->rows) return answer;
    const auto timed_out = [&]() { return Clock::now() >= expires; };
    const auto pending = [&]() { answer.status = KILN_WORLD_ORIGIN_BUDGET; return answer; };
    if (timed_out()) return pending();
    const Map map = map_of(world, layout);
    if (map.slots > kMaxSlots || map.count > kMaxRecords) {
        answer.status = KILN_WORLD_ORIGIN_LIMIT;
        return answer;
    }
    if (!map.slots || (map.slots & (map.slots - 1)) ||
        map.count > map.slots || !map.occupancy || !map.keys || !map.records ||
        map.occupancy > UINTPTR_MAX - ((map.slots + 63) / 64) * sizeof(uint64_t) ||
        map.keys > UINTPTR_MAX - map.slots * sizeof(uint32_t) ||
        map.records > UINTPTR_MAX - map.slots * sizeof(uintptr_t)) return answer;

    std::array<Column, 2048> columns{};
    std::array<uint64_t, 128> words;
    constexpr uint64_t row_limit = uint64_t{1} << 24;
    constexpr double units = 4294967296.0;
    const auto word_count = (map.slots + 63) / 64;
    const size_t info_size = layout.entity_row + sizeof(uint32_t);
    for (uint64_t block = 0; block < word_count; block += words.size()) {
        if (timed_out()) return pending();
        const uint64_t length = (word_count - block < words.size()) ? word_count - block : words.size();
        const uintptr_t bytes = map.occupancy + block * sizeof(uint64_t);
        std::memcpy(words.data(), reinterpret_cast<const void*>(bytes), length * sizeof(uint64_t));
        for (uint64_t i = 0; i < length; ++i) {
            for (auto set = words[i]; set; set &= set - 1) {
                const uint64_t slot = (block + i) * 64 + std::countr_zero(set);
                if (slot >= map.slots || ++answer.visited > map.count) return answer;
                if ((answer.visited & 127u) == 0 && timed_out()) return pending();

                const auto id = load<uint32_t>(map.keys + slot * sizeof(uint32_t));
                const auto record = load<uintptr_t>(map.records + slot * sizeof(uintptr_t));
                if (!id || !record || record > UINTPTR_MAX - info_size ||
                    load<uint32_t>(record + layout.entity_id) != id) return answer;
                const uintptr_t archetype = load<uintptr_t>(record + layout.entity_layout);
                const uintptr_t storage = load<uintptr_t>(record + layout.entity_storage);
                const uint32_t row = load<uint32_t>(record + layout.entity_row);
                if (!archetype || !storage || row > row_limit) return answer;

                if constexpr (Collect) {
                    const size_t word = (filter->component / 64) * sizeof(uint64_t);
                    if (archetype > UINTPTR_MAX - word - sizeof(uint64_t)) return answer;
                    if (!((load<uint64_t>(archetype + word) >> (filter->component % 64)) & 1)) continue;
                }
                const size_t mask = columns.size() - 1;
                size_t at = (archetype >> 4 ^ archetype >> 17) & mask;
                for (size_t probes = 0; columns[at].archetype && columns[at].archetype != archetype; ++probes) {
                    if (probes >= mask) return answer;
                    at = (at + 1) & mask;
                }
                auto& column = columns[at];
                if (!column.archetype) {
                    if (archetype > UINTPTR_MAX - layout.column_stride - size_t{layout.index} * 2 - 8) return answer;
                    const auto bits = load<uint64_t>(archetype + (layout.index / 64) * sizeof(uint64_t));
                    if ((bits >> (layout.index % 64)) & 1) {
                        column.offset = load<uint16_t>(archetype + layout.column_offset + layout.index * 2);
                        column.stride = load<uint16_t>(archetype + layout.column_stride + layout.index * 2);
                        if (column.stride != layout.runtime_size) return answer;
                    }
                    column.archetype = archetype;
                    ++answer.columns;
                }
                if (!column.stride) continue;
                const uint64_t delta = column.offset + static_cast<uint64_t>(row) * column.stride;
                if (storage > UINTPTR_MAX - delta - column.stride) return answer;

                ++answer.rows;
                const uintptr_t position = storage + delta;
                const double x = load<int64_t>(position) / units;
                const double y = load<int64_t>(position + 8) / units;
                const double z = load<int64_t>(position + 16) / units;
                if constexpr (Collect) {
                    if (answer.rows > filter->capacity) return answer;
                    filter->rows[answer.rows - 1] = {id, {x, y, z}};
                    continue;
                }
                if (std::fabs(x - center.x) <= half.x && std::fabs(y - center.y) <= half.y &&
                    std::fabs(z - center.z) <= half.z) ++answer.hits;
            }
        }
        if (std::memcmp(words.data(), reinterpret_cast<const void*>(bytes), length * sizeof(uint64_t)) != 0)
            return answer;
    }
    if (answer.visited != map.count || map_of(world, layout) != map) return answer;
    if (timed_out()) return pending();
    answer.status = answer.hits ? KILN_WORLD_ORIGIN_OCCUPIED : KILN_WORLD_ORIGIN_CLEAR;
    return answer;
}
}

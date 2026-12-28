// SPDX-License-Identifier: MIT
// How Kiln's cook marks a swinging line that has a wind (tools/modelcook/cook/chains.py WIND_MARK, the same bytes): three bytes of
// keen::RenderModelChain2 the game reads nothing from, after its first field, a bool the game reads as one byte. The line's strength is its
// dragCoefficient, which the game's own solver reads. kiln.assets looks for the mark in the models mods register, kiln.visuals in the
// models the game draws.
#pragma once
#include <cstddef>
#include <cstdint>
#include <cstring>

namespace kiln::line_wind {

constexpr uint8_t kMark[3] = {'K', 'W', '1'};
constexpr size_t kMarkAt = 1;

inline bool marked(const uint8_t* line) { return std::memcmp(line + kMarkAt, kMark, sizeof kMark) == 0; }

// How many lines of an encoded keen::RenderModel have the mark. Any bytes: nothing outside [data, data + size) is read.
inline size_t count(const void* data, size_t size) {
    // kiln-game-value: sigdb models/data.chain, models/chain.lines, models/chain.line_bytes: the layout the cook wrote the marked lines in
    // (it writes none for a game whose reflected types differ, tools/modelcook/cook/rendermodel.py PHYSICS_LAYOUTS)
    constexpr int64_t kChain = 0xe0, kLines = 8, kLine = 140;
    const auto* bytes = static_cast<const uint8_t*>(data);
    const auto end = static_cast<int64_t>(size < INT64_MAX ? size : INT64_MAX);
    int32_t rel = 0;
    uint32_t n = 0;
    if (!bytes || end < kChain + 4) return 0;
    std::memcpy(&rel, bytes + kChain, 4);
    const int64_t list = kChain + rel + kLines;
    if (!rel || list < kLines || list > end - 8) return 0;  // the chain itself must start inside the model
    std::memcpy(&rel, bytes + list, 4);
    std::memcpy(&n, bytes + list + 4, 4);
    const int64_t first = list + rel;
    if (!rel || first < 0 || first > end || n > UINT16_MAX || n > static_cast<uint64_t>(end - first) / kLine) return 0;
    size_t found = 0;
    for (uint32_t i = 0; i < n; ++i) found += marked(bytes + first + i * kLine);
    return found;
}

}  // namespace kiln::line_wind

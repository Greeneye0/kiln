// SPDX-License-Identifier: MIT
// The game's v6 voxel record, docs/re/build.md §§12 and 16. Pure transform over owned bytes.
// The reader supplies the game's block decoder and copies baked bricks on the saving thread.
#pragma once
#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <optional>
#include <set>
#include <span>
#include <vector>
#define XXH_INLINE_ALL
#include "../../third_party/xxhash/xxhash.h"

namespace kb::voxel_save {
using Bytes = std::vector<uint8_t>;
using View = std::span<const uint8_t>;
using Brick = std::array<int32_t, 3>; // 8-cell brick coordinates
using Cells = std::array<uint16_t, 512>;
using Sizes = std::array<std::array<float, 3>, 6>; // original.sizes, indexed by altar level
constexpr size_t header_size = 1 + 256 * 16;

struct Box {
    float lo[4], hi[4]; // fourth lanes are padding
    bool touches(const Brick& brick) const {
        for (int a = 0; a < 3; ++a) {
            const int start = brick[a] * 4;
            if (start > hi[a] || start + 4 < lo[a]) return false;
        }
        return true;
    }
    bool same(const Box& other) const {
        for (int a = 0; a < 3; ++a)
            if (lo[a] != other.lo[a] || hi[a] != other.hi[a]) return false;
        return true;
    }
};

inline std::optional<Box> original_zone(const Box& zone, const Sizes& sizes, uint32_t level) {
    if (!level || level >= sizes.size()) return {};
    Box stock{};
    for (int a = 0; a < 3; ++a) {
        const float side = sizes[level][a];
        if (!(side > 0) || !std::isfinite(side) || !std::isfinite(zone.lo[a]) || !std::isfinite(zone.hi[a]) ||
            !(zone.lo[a] < zone.hi[a])) return {};
        const double centre = (static_cast<double>(zone.lo[a]) + zone.hi[a]) / 2;
        stock.lo[a] = static_cast<float>(centre - side / 2);
        stock.hi[a] = static_cast<float>(centre + side / 2);
    }
    return stock;
}

enum class Status { Invalid, Unresolved, Unchanged, Compacted };
struct Result {
    Status status = Status::Invalid;
    Bytes bytes; // only a validated replacement is returned
    size_t before = 0, after = 0;
};

struct Chunk {
    View key;
    Brick first;
    std::array<View, 64> blocks;
    uint64_t present = 0;
    Brick brick(unsigned i) const {
        return {first[0] + int(i & 3), first[1] + int((i >> 2) & 3), first[2] + int(i >> 4)};
    }
};

inline bool read_chunk(View& input, Chunk& chunk) {
    if (input.size() < 8) return false;
    int16_t key[4];
    std::memcpy(key, input.data(), sizeof key);
    if (key[3] != 6) return false;
    for (int a = 0; a < 3; ++a) {
        if (key[a] % 32) return false;
        chunk.first[a] = key[a] / 8;
    }
    chunk.key = input.first(8);
    input = input.subspan(8);
    chunk.present = 0;
    for (unsigned i = 0; i < 64; ++i) {
        if (input.empty()) return false;
        const uint8_t tag = input[0];
        size_t n = 1;
        if (tag >= 0xc0) {
            if (input.size() < 2) return false;
            // v6 has 14 length bits, including the trailing check. The loader accepts at most 2048 bytes (§16).
            const size_t payload = (size_t(tag & 0x3f) << 8) | input[1];
            n = 2 + payload;
            if (payload <= 2 || payload > 2048 || n > input.size()) return false;
        } else if (tag > 0x80) return false; // no known uniform encoding above material 127
        chunk.blocks[i] = input.first(n);
        if (tag) chunk.present |= uint64_t{1} << i;
        input = input.subspan(n);
    }
    return true;
}

template<class Reader>
bool decode(View block, Cells& cells, Reader& reader) {
    if (block[0] >= 0xc0) {
        // The codec excludes the trailing little-endian check. The v6 loader checks it
        // against the decoded bytes before material remapping (docs/re/build.md §16).
        if (!reader.decode(block.subspan(2, block.size() - 4), cells)) return false;
        const auto check = block[block.size() - 2] | (block.back() << 8);
        return static_cast<uint16_t>(XXH3_64bits(cells.data(), sizeof cells)) == check;
    }
    if (!block[0]) return false;
    cells.fill(block[0] == 1 ? 0 : static_cast<uint16_t>(0xff00 | (block[0] - 1)));
    return true;
}

inline bool identical(View a, View b) {
    return a.size() == b.size() && std::equal(a.begin(), a.end(), b.begin());
}

// Re-parse both complete records. 'cleared' is the independent evidence of which nonzero blocks
// compared equal to baked. A missing chunk is legal only when no block is left in that chunk.
template<class Reader>
bool validate(View original, View candidate, const Box& stock, const std::vector<uint64_t>& cleared, Reader& reader) {
    if (candidate.size() < header_size || candidate.size() > original.size() ||
        !identical(candidate.first(header_size), original.first(header_size))) return false;
    original = original.subspan(header_size);
    candidate = candidate.subspan(header_size);
    for (const auto mask : cleared) {
        Chunk src, dst;
        if (!read_chunk(original, src) || (mask & ~src.present)) return false;
        const uint64_t kept = src.present & ~mask;
        if (kept && (!read_chunk(candidate, dst) || !identical(src.key, dst.key) || dst.present != kept)) return false;
        for (unsigned i = 0; i < 64; ++i) {
            const uint64_t bit = uint64_t{1} << i;
            if ((mask & bit) && stock.touches(src.brick(i))) return false;
            if (!(kept & bit)) continue;
            Cells before, after;
            if (!identical(src.blocks[i], dst.blocks[i]) || !decode(src.blocks[i], before, reader) ||
                !decode(dst.blocks[i], after, reader) || before != after) return false;
        }
    }
    return original.empty() && candidate.empty();
}

template<class Reader>
Result compact(View original, const Box& stock, Reader& reader) {
    if (original.size() < header_size || original[0] != 6) return {};
    Bytes out;
    out.reserve(original.size());
    out.insert(out.end(), original.begin(), original.begin() + header_size);
    View input = original.subspan(header_size);
    std::vector<uint64_t> cleared;
    std::set<Brick> seen;
    size_t remaining = 0;
    bool changed = false;
    while (!input.empty()) {
        Chunk chunk;
        if (cleared.size() == 4096 || !read_chunk(input, chunk) || !seen.insert(chunk.first).second) return {};
        uint64_t mask = 0;
        for (unsigned i = 0; i < 64; ++i) {
            const uint64_t bit = uint64_t{1} << i;
            if (!(chunk.present & bit)) continue;
            const Brick brick = chunk.brick(i);
            if (stock.touches(brick)) continue;
            Cells saved, base;
            if (!decode(chunk.blocks[i], saved, reader)) return {};
            if (!reader.baked(brick, base)) return {Status::Unresolved, {}};
            if (saved == base) mask |= bit;
        }
        cleared.push_back(mask);
        if (mask || !chunk.present) changed = true;
        if (!(chunk.present & ~mask)) continue;
        ++remaining;
        out.insert(out.end(), chunk.key.begin(), chunk.key.end());
        for (unsigned i = 0; i < 64; ++i) {
            const View block = chunk.blocks[i];
            if (mask & (uint64_t{1} << i)) out.push_back(0);
            else out.insert(out.end(), block.begin(), block.end());
        }
    }
    if (!changed) return {Status::Unchanged, {}};
    if (!validate(original, out, stock, cleared, reader)) return {};
    return {Status::Compacted, std::move(out), cleared.size(), remaining};
}
} // namespace kb::voxel_save

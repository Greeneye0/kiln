// SPDX-License-Identifier: MIT
#pragma once

#include "snapshot.h"

namespace kcc {

struct GroundJumpLayout {
    uint32_t input_size = 456;
    uint32_t type = 0x179;
    uint32_t time = 0x180;
    uint8_t invalid = 0;
    uint8_t ordinary = 1;
};

inline bool write_ground_jump(uint8_t* input, uint32_t size, const GroundJumpLayout& layout, uint64_t flags, int64_t now) {
    constexpr uint64_t grounded = uint64_t{1};
    constexpr uint64_t ready = uint64_t{1} << 50;
    constexpr uint64_t excluded = (uint64_t{1} << 1) | (uint64_t{1} << 7) |
                                  (uint64_t{1} << 9) | (uint64_t{1} << 39); // Jumping, Dead, Sitting, Flying
    if (!input || size < layout.input_size || now <= 0 || (flags & (grounded | ready | excluded)) != (grounded | ready) ||
        input[layout.type] != layout.invalid) return false;
    std::memcpy(input + layout.time, &now, sizeof now);
    input[layout.type] = layout.ordinary;
    return true;
}

inline bool pending_ground_jump(const uint8_t* input, uint32_t size, const GroundJumpLayout& layout, int64_t now) {
    if (!input || size < layout.input_size || input[layout.type] != layout.ordinary) return false;
    int64_t timestamp;
    std::memcpy(&timestamp, input + layout.time, sizeof timestamp);
    return timestamp == now;
}

}  // namespace kcc

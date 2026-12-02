// SPDX-License-Identifier: MIT
#include <array>
#include <cassert>
#include <cstring>
#include <limits>

#include "ground.h"
#include "ground_jump.h"

int main() {
    using namespace kcc;
    assert(current_ground_command(20, 20) && current_ground_command(20, 21));
    assert(!current_ground_command(20, 19) && !current_ground_command(20, 22) && !current_ground_command(0, 1));
    GroundCommand move{};
    assert(!prepare_ground(0, std::numeric_limits<float>::infinity(), 0, 0, KILN_GROUND_WALK, &move));
    assert(!prepare_ground(0, 1, 0, 1, 7, &move));
    assert(prepare_ground(1, 1, 2, 0, KILN_GROUND_SPRINT, &move));
    const GroundLayout layout{};
    std::array<uint8_t, 456> input{};
    input.fill(0xcc);
    assert(!write_ground(input.data(), 455, layout, move));
    assert(input[0x1c4] == 0xcc);
    assert(write_ground(input.data(), input.size(), layout, move));
    auto read = [&](uint32_t at) {
        float f;
        std::memcpy(&f, input.data() + at, sizeof(f));
        return f;
    };
    assert(read(0x198) > 0.70f && read(0x198) < 0.71f);
    assert(read(0x1a0) == read(0x198));
    assert(read(0x1b8) == 1 && read(0x1bc) == 0 && read(0x1c0) == 0);
    assert(read(0x18c) == -read(0x198) && read(0x194) == read(0x198));
    assert(input[0x1c4] == 4);
    assert(input[0x1c5] == 0xcc && input[0x1b7] == 0xcc);
    assert(write_ground(input.data(), input.size(), layout, GroundCommand{}));
    assert(read(0x198) == 0 && read(0x18c) == 0 && input[0x1c4] == 0);
    assert(read(0x1b8) == 1);
    const GroundJumpLayout jump{};
    constexpr uint64_t ready = uint64_t{1} << 50;
    constexpr uint64_t grounded = uint64_t{1};
    input[jump.type] = 0;
    assert(!write_ground_jump(input.data(), input.size(), jump, ready, 123456));
    assert(!write_ground_jump(input.data(), input.size(), jump, ready | grounded, 0));
    assert(input[jump.type] == 0);
    assert(write_ground_jump(input.data(), input.size(), jump, ready | grounded, 123456));
    int64_t time;
    std::memcpy(&time, input.data() + jump.time, sizeof time);
    assert(time == 123456 && input[jump.type] == 1);
    assert(!write_ground_jump(input.data(), input.size(), jump, ready | grounded, 123457));
    assert(pending_ground_jump(input.data(), input.size(), jump, 123456));
    assert(!pending_ground_jump(input.data(), input.size(), jump, 123457));
    input[jump.type] = jump.invalid;
    assert(!pending_ground_jump(input.data(), input.size(), jump, 123456));
}

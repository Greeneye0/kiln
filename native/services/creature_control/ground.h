// SPDX-License-Identifier: MIT
#pragma once

#include <algorithm>
#include <cmath>
#include <unordered_map>

#include "services/kiln_creature_control.h"
#include "snapshot.h"

namespace kcc {

struct GroundLayout {
    InputLayout input;
    uint32_t look = 0x1b8;
};

struct GroundCommand {
    float move_x = 0, move_z = 0, look_x = 0, look_z = 0;
    uint8_t speed = 0;
    float pivot = 0;  // metres along the body
};

struct GroundFeed {
    KilnOwner owner;
    KilnControlBodyKey body;
    KilnHandle lease;
    uint64_t sequence;
    uint64_t submitted;
    GroundCommand command;
    bool jump;
};

using GroundFeeds = std::unordered_map<KilnEntity, GroundFeed>;

template <class Drive, class Owns>
void settle_ground_feeds(GroundFeeds& next, const GroundFeeds& applied, Drive drive, Owns owns) {
    std::erase_if(next, [&](const auto& item) { return !drive(item.second); });
    for (const auto& [entity, prev] : applied) {
        if (next.contains(entity) || !owns(prev)) continue;
        auto stop = prev;
        stop.command = GroundCommand{};
        stop.jump = false;
        // Retain an outstanding stop while this transition still owns input. Eligibility can recover later.
        if (!drive(stop) && owns(stop)) next.emplace(entity, stop);
    }
}

// A submission made after the world's update also has one chance on the following step.
inline bool current_ground_command(uint64_t submitted, uint64_t step) {
    return submitted && submitted <= step && step - submitted <= 1;
}

inline bool prepare_ground(float mx, float mz, float lx, float lz, uint32_t gait, GroundCommand* out) {
    if (!std::isfinite(mx) || !std::isfinite(mz) || !std::isfinite(lx) || !std::isfinite(lz) ||
        gait > KILN_GROUND_SPRINT) return false;
    const double move_length = std::hypot(static_cast<double>(mx), static_cast<double>(mz));
    const double look_length = std::hypot(static_cast<double>(lx), static_cast<double>(lz));
    const double move_scale = std::max(1.0, move_length);
    *out = GroundCommand{static_cast<float>(mx / move_scale), static_cast<float>(mz / move_scale),
                         look_length ? static_cast<float>(lx / look_length) : 0,
                         look_length ? static_cast<float>(lz / look_length) : 0,
                         move_length ? static_cast<uint8_t>(gait + 2) : uint8_t{0}};
    return true;
}

inline bool write_ground(uint8_t* p, uint32_t n, const GroundLayout& layout, const GroundCommand& command) {
    const auto& in = layout.input;
    if (!p || n < in.size) return false;
    const float world[] = {command.move_x, 0, command.move_z};
    float look[] = {command.look_x, 0, command.look_z};
    if (look[0] || look[2]) {
        std::memcpy(p + layout.look, look, sizeof look);
    } else {
        std::memcpy(look, p + layout.look, sizeof look);
        const double length = std::hypot(static_cast<double>(look[0]), static_cast<double>(look[2]));
        if (std::isfinite(length) && length > 0) {
            look[0] = static_cast<float>(look[0] / length);
            look[2] = static_cast<float>(look[2] / length);
        } else {
            look[0] = 0;
            look[2] = 1;
        }
    }
    const float local[] = {world[0] * look[2] - world[2] * look[0], 0, world[0] * look[0] + world[2] * look[2]};
    std::memcpy(p + in.local_move, local, sizeof local);
    std::memcpy(p + in.world_move, world, sizeof world);
    p[in.speed] = command.speed;
    return true;
}

}  // namespace kcc

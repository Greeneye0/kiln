// SPDX-License-Identifier: MIT
#pragma once

#include <numbers>

#include "flight_math.h"

namespace kcc {

struct MomentumTuning {
    float deceleration_mps2, turn_degrees_per_second;
};

inline bool valid_momentum(const MomentumTuning& v) {
    return positive(v.deceleration_mps2) && positive(v.turn_degrees_per_second);
}

inline float momentum_approach(float current, float target, float acceleration, float deceleration, float dt) {
    if (current * target < 0) {
        const float braking_time = std::abs(current) / deceleration;
        if (braking_time < dt) {
            const float remaining = acceleration * (dt - braking_time);
            return std::clamp(target, -remaining, remaining);
        }
    }
    const bool growing = std::abs(target) > std::abs(current) && current * target >= 0;
    const float delta = (growing ? acceleration : deceleration) * dt;
    return current + std::clamp(target - current, -delta, delta);
}

inline FlightVector momentum_velocity(const FlightVector& velocity, const FlightVector& input,
                                       const FlightTuning& limits, const MomentumTuning& tuning, float dt, float clearance,
                                       bool coasting = false) {
    if (clearance < 0 || dt <= 0) return {};
    const float input_length = std::hypot(input.x, input.z);
    const float measured_speed = std::hypot(velocity.x, velocity.z);
    const float current_speed = coasting ? measured_speed : std::min(measured_speed, limits.horizontal_mps);
    const float target_speed = input_length * limits.horizontal_mps;
    const float speed = momentum_approach(current_speed, target_speed, limits.acceleration_mps2, tuning.deceleration_mps2, dt);
    float heading = measured_speed > 0 ? std::atan2(velocity.z, velocity.x) : std::atan2(input.z, input.x);
    if (input_length > 0 && measured_speed > 0) {
        constexpr float pi = std::numbers::pi_v<float>;
        const float goal = std::atan2(input.z, input.x);
        const float turn = tuning.turn_degrees_per_second * (pi / 180) * dt;
        heading += std::clamp(std::remainder(goal - heading, 2 * pi), -turn, turn);
    }
    const float y = momentum_approach(velocity.y, input.y * limits.climb_mps, limits.acceleration_mps2, tuning.deceleration_mps2, dt);
    const float up = std::max(0.0f, (limits.ceiling_metres - clearance) / dt);
    const float rise = coasting ? std::max(limits.climb_mps, velocity.y) : limits.climb_mps;
    const float sink = coasting ? std::max(limits.climb_mps, -velocity.y) : limits.climb_mps;
    return {speed * std::cos(heading), std::clamp(y, -sink, std::min(up, rise)), speed * std::sin(heading)};
}

}  // namespace kcc

// SPDX-License-Identifier: MIT
#include <cassert>
#include <cmath>
#include <limits>

#include "flight_math.h"
#include "flight_landing.h"
#include "flight_momentum.h"
#include "flight_profiles.h"

int main() {
    using namespace kcc;
    FlightVector input;
    const FlightVector still{};
    const MomentumTuning coast{2, 90};
    const FlightTuning limits{6, 4, 20, 14};
    const auto staged_profiles = R"({"staged":true,"entries":{"kiln:hover":{"accelerationMultiplier":0.5},"kiln:momentum":{"accelerationMultiplier":2,"deceleration":3,"turnRate":90}}})";
    DeclaredFlightProfile declared{};
    assert(read_declared_flight_profile(staged_profiles, false, true, &declared));
    assert(declared.acceleration_multiplier == 0.5f && declared.momentum.deceleration_mps2 == 0);
    assert(read_declared_flight_profile(staged_profiles, true, true, &declared));
    assert(declared.acceleration_multiplier == 2 && declared.momentum.deceleration_mps2 == 3 &&
           declared.momentum.turn_degrees_per_second == 90);
    const auto base_profiles = R"({"staged":false,"entries":{"kiln:hover":{"accelerationMultiplier":1}}})";
    assert(read_declared_flight_profile(base_profiles, false, false, &declared));
    assert(!read_declared_flight_profile(base_profiles, false, true, &declared));
    assert(!read_declared_flight_profile(base_profiles, true, false, &declared));
    const auto wide_turn = R"({"staged":true,"entries":{"kiln:momentum":{"accelerationMultiplier":5,"deceleration":80,"turnRate":721}}})";
    assert(read_declared_flight_profile(wide_turn, true, true, &declared));
    assert(declared.acceleration_multiplier == 5 && declared.momentum.deceleration_mps2 == 80 &&
           declared.momentum.turn_degrees_per_second == 721);
    const auto nonpositive_turn = R"({"staged":true,"entries":{"kiln:momentum":{"accelerationMultiplier":2,"deceleration":3,"turnRate":0}}})";
    assert(!read_declared_flight_profile(nonpositive_turn, true, true, &declared));
    const auto nonpositive_scale = R"({"staged":true,"entries":{"kiln:hover":{"accelerationMultiplier":0}}})";
    assert(!read_declared_flight_profile(nonpositive_scale, false, true, &declared));
    const auto invalid_scale = R"({"staged":true,"entries":{"kiln:hover":{"accelerationMultiplier":1e999}}})";
    assert(!read_declared_flight_profile(invalid_scale, false, true, &declared));
    assert(valid_momentum(coast));
    assert(!valid_momentum({0, 90}));
    assert(std::abs(momentum_velocity({6, 0, 0}, {}, limits, coast, 1, 8).x - 4) < 0.001f);
    // Reverse vertical direction: fast braking ends at zero. The rest of the
    // step may accelerate into the new direction only at the acceleration limit.
    assert(std::abs(momentum_approach(1, -4, 2, 20, 0.1f) + 0.1f) < 0.00001f);
    assert(std::abs(momentum_approach(-1, 4, 2, 20, 0.1f) - 0.1f) < 0.00001f);
    assert(momentum_velocity({6, 0, 0}, {0, 0, 1}, limits, coast, 0.25f, 8).z < 2.4f);
    assert(momentum_velocity({0, 4, 0}, {0, 1, 0}, limits, coast, 0.25f, 14).y == 0);
    assert(momentum_velocity({6, 0, 0}, {1, 0, 0}, limits, coast, 0.25f, -1).x == 0);

    assert(land_approach(0, 8, 0, still, 0.65f, 4).move.y == -0.75f);
    assert(!land_approach(0, 8, 0, still, 0.65f, 4).stop);
    assert(land_approach(1, 3, 0, still, 0.65f, 4).move.y == 0);
    const auto far_offset = land_approach(6, 3, 8, still, 0.65f, 4);
    assert(std::hypot(far_offset.move.x, far_offset.move.z) <= 1.0001f && !far_offset.stop);
    assert(land_approach(0, 0.55f, 0, still, 0.65f, 4).stop);
    assert(land_approach(0, 0.01f, 0, still, 0.65f, 4).stop);
    assert(land_approach(0, 0.0f, 0, still, 0.65f, 4).stop);
    assert(!land_approach(0, 0.55f, 0, {1, -0.9f, 0}, 0.65f, 4).stop);
    assert(!land_approach(0, -0.2f, 0, still, 0.65f, 4).stop);
    assert(!recent_flight_store(2, 0));
    assert(recent_flight_store(2, 1));
    assert(!recent_flight_store(3, 1));
    assert(!recent_flight_store(1, 2));
    FlightStoreWitness witness;
    witness.record(10, ActiveStore);
    assert(!witness.ready(11));
    witness.record(11, NeutralStore);
    assert(witness.ready(12));
    witness.record(12, ActiveStore);
    assert(witness.ready(13));
    witness.record(13, 0);
    assert(!witness.ready(14));
    witness.record(14, ActiveStore);
    assert(!witness.ready(15));
    witness.record(15, NeutralStore);
    assert(witness.ready(16));
    witness.record(18, ActiveStore);
    assert(!witness.ready(19));
    assert(!flight_input({0, std::numeric_limits<float>::infinity(), 0}, &input));
    assert(flight_input({1, 2, 1}, &input));
    assert(input.y == 1 && input.x == input.z && std::abs(input.x - 0.707106f) < 0.00001f);
    FlightTuning tuning{10, 6, 20, 50};
    FlightVector velocity = hover_velocity({}, {1, 0, 0}, tuning, 0.1f, 20, true);
    assert(velocity.x == 2 && velocity.y == 0);
    velocity = hover_velocity(velocity, {}, tuning, 0.1f, 20, true);
    assert(velocity.x == 0 && velocity.y == 0);
    velocity = hover_velocity({0, 6, 0}, {0, 1, 0}, tuning, 0.1f, 49.8f, true);
    assert(velocity.y <= 2.001f);
    velocity = hover_velocity({1, 3, 1}, {1, 1, 1}, tuning, 0.1f, 0, false);
    assert(velocity.x == 0 && velocity.y == 0 && velocity.z == 0);
    assert(flight_phase(false, true, false, false, 0.1f) == FlightPhase::Grounded);
    assert(flight_phase(false, true, true, true, 0.1f) == FlightPhase::TakingOff);
    assert(flight_phase(true, false, true, true, 0.1f) == FlightPhase::TakingOff);
    assert(flight_phase(true, false, false, true, 0.1f) == FlightPhase::Airborne);
    assert(flight_phase(false, false, false, true, 12.0f) == FlightPhase::TimedOut);
    // kiln: a pivot past what a float velocity can hold (finite, so taken with a warning) gives no turn part, never inf
    {
        const float up[4] = {0, 0, 0, 1};
        const float s = std::sin(0.05f), c = std::cos(0.05f);
        const float turned[4] = {0, s, 0, c};  // 0.1 rad about y
        const float near[3] = {0, 0, -0.8f}, far[3] = {0, 3e38f, 3e38f};
        const FlightVector t = turn_velocity(up, turned, near, 1.0 / 30);
        assert(std::isfinite(t.x) && std::abs(t.x) > 0.5f);  // a near pivot still turns
        const FlightVector huge = turn_velocity(up, turned, far, 1.0 / 30);
        assert(std::isfinite(huge.x) && std::isfinite(huge.y) && std::isfinite(huge.z));
    }
}

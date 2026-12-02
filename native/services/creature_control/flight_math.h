// SPDX-License-Identifier: MIT
#pragma once

#include <algorithm>
#include <cmath>
#include <cstdint>

namespace kcc {

struct FlightVector {
    float x = 0, y = 0, z = 0;
};

struct FlightTuning {
    float horizontal_mps, climb_mps, acceleration_mps2, ceiling_metres;
};

enum class FlightPhase : uint32_t { Grounded, TakingOff, Airborne, Landing, TimedOut, LostAuthority };

inline bool recent_flight_store(uint64_t step, uint64_t observed) {
    return observed && observed < step && step - observed == 1;
}

enum FlightStore : uint32_t { ActiveStore = 1, NeutralStore = 2 };

struct FlightStoreWitness {
    uint64_t previous = 0;
    bool neutral_seen = false;

    void record(uint64_t step, uint32_t stores) {
        neutral_seen = (stores & NeutralStore) || (stores && ready(step));
        previous = stores ? step : 0;
    }

    bool ready(uint64_t step) const { return neutral_seen && recent_flight_store(step, previous); }
};

inline bool flight_input(const FlightVector& v, FlightVector* out) {
    if (!std::isfinite(v.x) || !std::isfinite(v.y) || !std::isfinite(v.z)) return false;
    const auto horizontal = std::hypot(static_cast<double>(v.x), static_cast<double>(v.z));
    const double scale = std::max(1.0, horizontal);
    *out = {static_cast<float>(v.x / scale), std::clamp(v.y, -1.0f, 1.0f), static_cast<float>(v.z / scale)};
    return true;
}

inline bool valid_tuning(const FlightTuning& v) {
    const auto within = [](float n, float lo, float hi) { return n >= lo && n <= hi; };
    return within(v.horizontal_mps, 0.5f, 60) && within(v.climb_mps, 0.5f, 20) &&
           within(v.acceleration_mps2, 0.5f, 60) && within(v.ceiling_metres, 2, 200);
}

inline FlightVector hover_velocity(const FlightVector& velocity, const FlightVector& input, const FlightTuning& tuning,
                                   float dt, float clearance, bool floor_known) {
    // An unreadable column cannot establish either the ceiling or clearance for descent.
    if (!floor_known || dt <= 0) return {};
    const FlightVector target{tuning.horizontal_mps * input.x, tuning.climb_mps * input.y, tuning.horizontal_mps * input.z};
    const FlightVector delta{target.x - velocity.x, target.y - velocity.y, target.z - velocity.z};
    const float n = std::hypot(delta.x, delta.y, delta.z);
    const float factor = n > 0 ? std::min(1.0f, tuning.acceleration_mps2 * dt / n) : 0;
    FlightVector next{velocity.x + delta.x * factor, velocity.y + delta.y * factor, velocity.z + delta.z * factor};
    const float cap = std::hypot(next.x, next.z);
    if (cap > tuning.horizontal_mps) {
        next.x *= tuning.horizontal_mps / cap;
        next.z *= tuning.horizontal_mps / cap;
    }
    const float up = std::max(0.0f, (tuning.ceiling_metres - clearance) / dt);
    next.y = std::clamp(next.y, -tuning.climb_mps, std::min(up, tuning.climb_mps));
    return next;
}

inline FlightPhase flight_phase(bool flying, bool grounded, bool action, bool requested, float elapsed) {
    if (flying && (!requested || !action)) return FlightPhase::Airborne;
    if (requested) return elapsed >= 10.0f ? FlightPhase::TimedOut : FlightPhase::TakingOff;
    return grounded ? FlightPhase::Grounded : FlightPhase::LostAuthority;
}

}  // namespace kcc

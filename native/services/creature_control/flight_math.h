// SPDX-License-Identifier: MIT
#pragma once

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <limits>

namespace kcc {

struct FlightVector {
    float x = 0, y = 0, z = 0;
};

struct FlightTuning {
    float horizontal_mps, climb_mps, acceleration_mps2, ceiling_metres;
};

enum class FlightPhase : uint32_t { Grounded, TakingOff, Airborne, Landing, TimedOut, LostAuthority, Falling };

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

// Kiln has no limits of its own (since 0.2.0-dev.33.28): any finite value above zero, and an infinite ceiling for none.
inline bool positive(float n) { return std::isfinite(n) && n > 0; }

inline bool valid_tuning(const FlightTuning& v) {
    return positive(v.horizontal_mps) && positive(v.climb_mps) && positive(v.acceleration_mps2) &&
           (positive(v.ceiling_metres) || v.ceiling_metres == std::numeric_limits<float>::infinity());
}

// `coasting`: the body is faster than the mode's limits on purpose (a velocity order, a flyer taken over), so the mode
// brakes it from the speed it has instead of cutting it down to them in one step.
inline FlightVector hover_velocity(const FlightVector& velocity, const FlightVector& input, const FlightTuning& tuning,
                                   float dt, float clearance, bool floor_known, bool coasting = false) {
    // An unreadable column cannot establish either the ceiling or clearance for descent.
    if (!floor_known || dt <= 0) return {};
    const FlightVector target{tuning.horizontal_mps * input.x, tuning.climb_mps * input.y, tuning.horizontal_mps * input.z};
    const FlightVector delta{target.x - velocity.x, target.y - velocity.y, target.z - velocity.z};
    const float n = std::hypot(delta.x, delta.y, delta.z);
    const float factor = n > 0 ? std::min(1.0f, tuning.acceleration_mps2 * dt / n) : 0;
    FlightVector next{velocity.x + delta.x * factor, velocity.y + delta.y * factor, velocity.z + delta.z * factor};
    const float limit = coasting ? std::max(tuning.horizontal_mps, std::hypot(velocity.x, velocity.z)) : tuning.horizontal_mps;
    const float cap = std::hypot(next.x, next.z);
    if (cap > limit) {
        next.x *= limit / cap;
        next.z *= limit / cap;
    }
    const float up = std::max(0.0f, (tuning.ceiling_metres - clearance) / dt);
    const float rise = coasting ? std::max(tuning.climb_mps, velocity.y) : tuning.climb_mps;
    const float sink = coasting ? std::max(tuning.climb_mps, -velocity.y) : tuning.climb_mps;
    next.y = std::clamp(next.y, -sink, std::min(up, rise));
    return next;
}

inline FlightPhase flight_phase(bool flying, bool grounded, bool action, bool requested, float elapsed) {
    if (flying && (!requested || !action)) return FlightPhase::Airborne;
    if (requested) return elapsed >= 10.0f ? FlightPhase::TimedOut : FlightPhase::TakingOff;
    return grounded ? FlightPhase::Grounded : FlightPhase::LostAuthority;
}

}  // namespace kcc

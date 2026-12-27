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

// A vector of a body's own axes in the world. `q`: x, y, z, w, of length 1.
inline FlightVector rotated(const float (&q)[4], const float (&v)[3]) {
    const double x = q[0], y = q[1], z = q[2], w = q[3];
    const double tx = 2 * (y * v[2] - z * v[1]), ty = 2 * (z * v[0] - x * v[2]), tz = 2 * (x * v[1] - y * v[0]);
    return {static_cast<float>(v[0] + w * tx + y * tz - z * ty), static_cast<float>(v[1] + w * ty + z * tx - x * tz),
            static_cast<float>(v[2] + w * tz + x * ty - y * tx)};
}

// How fast the feet have to move in a step of `seconds` for a body that turns from one rotation to the other to keep
// `point` (in its own axes, from the feet) where it is.
inline FlightVector turn_velocity(const float (&from)[4], const float (&to)[4], const float (&point)[3], double seconds) {
    if (!(seconds > 0)) return {};
    const FlightVector was = rotated(from, point), is = rotated(to, point);
    const double x = (was.x - is.x) / seconds, y = (was.y - is.y) / seconds, z = (was.z - is.z) / seconds;
    // A pivot so far that the speed is past a float (finite, so taken with a warning) gives no turn part, never inf or NaN.
    constexpr double kMost = std::numeric_limits<float>::max();
    if (!(std::abs(x) <= kMost && std::abs(y) <= kMost && std::abs(z) <= kMost)) return {};
    return {static_cast<float>(x), static_cast<float>(y), static_cast<float>(z)};
}

// What Kiln gave the engine in one step, and how much of it only turned the body about a point of it.
struct FlightTurn {
    FlightVector given, turn;
};

// A measured velocity without the turn's part. Where the game cut the speed at a surface, that part is cut as much.
inline FlightVector without_turn(const FlightVector& measured, const FlightTurn& last) {
    const FlightVector& t = last.turn;
    const double size = std::sqrt(double{t.x} * t.x + double{t.y} * t.y + double{t.z} * t.z);
    if (!(size > 1e-6)) return measured;
    const double x = t.x / size, y = t.y / size, z = t.z / size;
    const double gave = last.given.x * x + last.given.y * y + last.given.z * z;
    const double is = measured.x * x + measured.y * y + measured.z * z;
    const double left = std::abs(gave) > 1e-3 ? std::clamp(is / gave, 0.0, 1.0) : 1;
    const double change = (gave - size) * left - is;
    return {static_cast<float>(measured.x + x * change), static_cast<float>(measured.y + y * change),
            static_cast<float>(measured.z + z * change)};
}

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

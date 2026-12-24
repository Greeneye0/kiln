// SPDX-License-Identifier: MIT
#pragma once

#include <cstdio>
#include <string>
#include <string_view>

#include "flight_momentum.h"
#include "nlohmann/json.hpp"

namespace kcc {

struct DeclaredFlightProfile {
    float acceleration_multiplier;
    MomentumTuning momentum;
};

// A registry snapshot gives every leaf of the selected profile from one generation.
inline bool read_declared_flight_profile(std::string_view text, bool momentum, bool require_staged, DeclaredFlightProfile* out,
                                         std::string* warning = nullptr) {
    const auto doc = nlohmann::json::parse(text.begin(), text.end(), nullptr, false);
    if (!doc.is_object()) return false;
    const auto staged = doc.find("staged");
    if (require_staged && (staged == doc.end() || !staged->is_boolean() || !staged->get<bool>())) return false;
    const auto entries = doc.find("entries");
    if (entries == doc.end() || !entries->is_object()) return false;
    const auto entry = entries->find(momentum ? "kiln:momentum" : "kiln:hover");
    if (entry == entries->end() || !entry->is_object()) return false;

    const auto number = [&](const char* field, float* value) {
        const auto it = entry->find(field);
        if (it == entry->end() || !it->is_number()) return false;
        *value = it->get<float>();
        return std::isfinite(*value);
    };
    DeclaredFlightProfile candidate{};
    if (!number("accelerationMultiplier", &candidate.acceleration_multiplier) ||
        !(candidate.acceleration_multiplier > 0.0f)) return false;
    if (momentum && (!number("deceleration", &candidate.momentum.deceleration_mps2) ||
        !number("turnRate", &candidate.momentum.turn_degrees_per_second) || !valid_momentum(candidate.momentum)))
        return false;
    if (warning) {
        warning->clear();
        auto note = [&](const char* field, float val, const char* range) {
            char buf[160];
            std::snprintf(buf, sizeof buf, "%s=%.6g outside tested %s", field, val, range);
            if (!warning->empty()) *warning += "; ";
            *warning += buf;
        };
        if (candidate.acceleration_multiplier < 0.1f || candidate.acceleration_multiplier > 4.0f)
            note("accelerationMultiplier", candidate.acceleration_multiplier, "0.1..4");
        if (momentum) {
            if (candidate.momentum.deceleration_mps2 < 0.1f || candidate.momentum.deceleration_mps2 > 60.0f)
                note("deceleration", candidate.momentum.deceleration_mps2, "0.1..60 m/s^2");
            if (candidate.momentum.turn_degrees_per_second < 5.0f || candidate.momentum.turn_degrees_per_second > 720.0f)
                note("turnRate", candidate.momentum.turn_degrees_per_second, "5..720 deg/s");
        }
    }
    *out = candidate;
    return true;
}

}  // namespace kcc

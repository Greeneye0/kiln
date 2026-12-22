// SPDX-License-Identifier: MIT
// Which creatures are in the air (kiln.internal.world.airborne, kiln_world_airborne_internal.h): the flight controller
// tells kiln.world, and a forced end of a ride reads it (rider_recovery.cpp). The same table answers the riding switches
// of kiln.json. Host test: tests/rider_airborne_test.cpp.
#pragma once

#include "kiln_world_airborne_internal.h"

#include <cstddef>
#include <cstdint>
#include <unordered_map>

namespace kw::airborne {

// Server tick thread. The last word for a (body, incarnation) holds; a body never told about is on the ground. A body
// that disappears in the air is not told again: it stays "in the air" (the rider it leaves behind falls) until the book
// grows past SweepAt and drops the bodies that are gone. A later body with the same ID has another incarnation.
class Book {
public:
    static constexpr size_t SweepAt = 256;

    // gone(body, incarnation): that body no longer exists.
    template <typename Gone>
    void set(KilnEntity body, uint32_t incarnation, bool in_air, Gone&& gone) {
        const auto at = air_.find(body);
        if (!in_air) {
            if (at != air_.end() && at->second == incarnation) air_.erase(at);
            return;
        }
        if (at != air_.end()) {
            at->second = incarnation;
            return;
        }
        if (air_.size() >= SweepAt)
            std::erase_if(air_, [&](const auto& entry) { return gone(entry.first, entry.second); });
        air_.emplace(body, incarnation);
    }

    bool in_air(KilnEntity body, uint32_t incarnation) const {
        const auto at = air_.find(body);
        return at != air_.end() && at->second == incarnation;
    }

    size_t size() const { return air_.size(); }
    void clear() { air_.clear(); }

private:
    std::unordered_map<KilnEntity, uint32_t> air_;  // body -> the incarnation in the air
};

// The internal table's entries (kiln_world_airborne_internal.h).
KilnResult KILN_CALL set(KilnEntity body, uint32_t incarnation, uint32_t in_air);
uint32_t KILN_CALL riding();

// Server tick thread: what kiln.world's own rider recovery asks.
bool in_air(KilnEntity body, uint32_t incarnation);
// The switches as kiln.world read them when it started (KILN_WORLD_RIDING_* bits).
void set_riding(uint32_t bits);
// The server world stopped: no body is in the air.
void world_stopping();
// kiln.world's start: registers the internal table.
void publish();

}  // namespace kw::airborne

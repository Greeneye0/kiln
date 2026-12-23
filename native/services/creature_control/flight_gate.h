// SPDX-License-Identifier: MIT
#pragma once

#include <atomic>
#include "../world/kiln_world_lifetime_internal.h"

namespace kcc {

// Since 0.2.0-dev.33.20 scripted flight can run outside the lab. Since 0.2.0-dev.33.28 a player flies on a creature too: that is a
// server setting (kiln.world's riding switches), not a lab session.
inline constexpr bool kFlightUnderLedger = true;

class FlightGate {
    std::atomic<bool> scripted_{false};

public:
    // At init and each server Pre. Inside a world program only the snapshot and the broker's per-write
    // incarnation check are safe.
    void refresh(const KilnWorldLifetimeInternalApi* lifetime, bool flight_marker, bool (*lab_available)(),
                 bool under_ledger = kFlightUnderLedger) {
        const bool ready = lifetime && lifetime->ready(nullptr, 0) == KILN_OK;
        const bool lab = ready && flight_marker && lab_available();
        scripted_.store(ready && (under_ledger || lab), std::memory_order_release);
    }

    bool scripted() const { return scripted_.load(std::memory_order_acquire); }
};

}  // namespace kcc

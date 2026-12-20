// SPDX-License-Identifier: MIT
#pragma once

#include <atomic>
#include "../world/kiln_world_lifetime_internal.h"

namespace kcc {

// Since 0.2.0-dev.33.20 scripted flight can run outside the lab. Ridden flight still needs its own lab session.
inline constexpr bool kFlightUnderLedger = true;

class FlightGate {
    static constexpr unsigned Scripted = 1, Ridden = 2;
    std::atomic<unsigned> permissions_{0};

public:
    // At init and each server Pre. Inside a world program only the snapshot and the broker's per-write
    // incarnation check are safe. Publish both permissions together, including on loss of the ledger.
    void refresh(const KilnWorldLifetimeInternalApi* lifetime, bool flight_marker, bool ridden_marker,
                 bool (*lab_available)(), bool under_ledger = kFlightUnderLedger) {
        const bool ready = lifetime && lifetime->ready(nullptr, 0) == KILN_OK;
        const bool lab = ready && (flight_marker || ridden_marker) && lab_available();
        const unsigned scripted = ready && (under_ledger || lab) ? Scripted : 0;
        permissions_.store(scripted | (lab && ridden_marker ? Ridden : 0), std::memory_order_release);
    }

    bool scripted() const { return (permissions_.load(std::memory_order_acquire) & Scripted) != 0; }
    bool ridden() const { return (permissions_.load(std::memory_order_acquire) & Ridden) != 0; }
};

}  // namespace kcc

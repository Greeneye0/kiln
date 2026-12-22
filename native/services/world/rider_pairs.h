// SPDX-License-Identifier: MIT
// Who sits on whom in the server world: the players whose seat is in the engine at the start of the step. The
// attachment code publishes it on the server tick thread, in Pre and at STOPPING, when no job of that world runs; the
// jobs of the step only read it. A job that is not in the server world asks nothing but any(): the same entity ids mean
// other things in a client's world. Host test: tests/rider_pairs_test.cpp.
#pragma once

#include <cstddef>
#include <span>

#include "kiln_api.h"

namespace kw::pairs {

struct Pair {
    KilnEntity rider, mount;
    // The seat is less than 0.1 m above the top of the mount's collision shape: the mount collides with this rider on
    // the ground and in a jump too, not only in flight. False when the mount's data cannot be read.
    bool low = false;
};

inline constexpr size_t Max = 1024;  // the attachment graph holds no more links

// Replaces the table. Tick thread, no job of the server world running. What is past Max is left out.
void publish(std::span<const Pair> pairs);
// Whether anybody sits at all: one atomic read, from any thread.
bool any();
// The riders of this body, ordered by their entity id; none for a body nobody sits on. Valid until the next publish.
std::span<const Pair> riders_of(KilnEntity mount);

}  // namespace kw::pairs

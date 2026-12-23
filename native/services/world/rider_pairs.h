// SPDX-License-Identifier: MIT
// Who sits on whom in the server world: the players whose seat is in the engine at the start of the step. The
// attachment code publishes it on the server tick thread, in Pre and at STOPPING, when no job of that world runs; the
// jobs of the step only read it. A job that is not in the server world asks nothing but any(): the same entity ids mean
// other things in a client's world. Host test: tests/rider_pairs_test.cpp.
#pragma once

#include <cstddef>
#include <limits>
#include <span>

#include "kiln_api.h"

namespace kw::pairs {

struct Pair {
    KilnEntity rider, mount;
    // How high the seat lies above the mount's origin, in metres. Whether that is low is up to the shape the mount's
    // movement step moves (rider_mount_contact.cpp). Infinite where the height is not known, which is never low: a seat
    // on an animation point, or a mount whose scale cannot be read.
    float seat = std::numeric_limits<float>::infinity();
};

inline constexpr size_t Max = 1024;  // the attachment graph holds no more links

// Replaces the table. Tick thread, no job of the server world running. What is past Max is left out.
void publish(std::span<const Pair> pairs);
// Whether anybody sits at all: one atomic read, from any thread.
bool any();
// The riders of this body, ordered by their entity id; none for a body nobody sits on. Valid until the next publish.
std::span<const Pair> riders_of(KilnEntity mount);

}  // namespace kw::pairs

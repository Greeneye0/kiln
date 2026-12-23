// SPDX-License-Identifier: MIT
// The seated riders a teleport may take away in the step about to run (since 0.2.0-dev.33.28).
//
// In a step the game applies the teleports first and puts everybody on their seats afterwards. A teleported rider was
// back on the creature in the same step: the teleport was used up and nobody was told. So a seat lets go at the moment
// the game has moved its rider, and not before: until the step begins a mod can still cancel the teleport
// (TeleportEvent), and the game can wait some steps for ground at the target. Until then the rider simply stays seated.
//
// The attachment code lists the riders in Pre, when no job of the server world runs, and asks in the next Pre who is
// gone. In between the wrapped teleport program (teleport.cpp) calls waiting() before the game's own update and let_go()
// after it, from any of its jobs. The components are looked up there: a later Pre can still move them in memory, the
// step itself doesn't. Host test: tests/rider_departures_test.cpp.
#pragma once

#include <array>
#include <cstdint>
#include <span>
#include <vector>

#include "kiln_api.h"

namespace kw::departures {

struct Rider {
    KilnEntity rider = 0;
    KilnEntity parent = 0;  // whom the seat's component names now
    bool point = false;     // on an animation point of the parent, not on its root
};
// What a rider's components hold in the engine; null: not there.
struct Seat {
    uint8_t* applied = nullptr;    // the teleport's: 0 until the rider has been moved
    KilnEntity* parent = nullptr;  // the seat's
};
using Find = Seat (*)(const Rider&);

inline constexpr size_t Max = 32;  // more than there can be riders

// Replaces the list and forgets who was gone. Tick thread, no job of the server world running.
void publish(std::span<const Rider> riders, Find find);
// The listed riders whose teleport is still to be applied, one bit each, with their components.
struct Waiting {
    uint32_t riders = 0;
    std::array<Seat, Max> seats;
};
void waiting(Waiting& out);
// Of these, the ones who have been teleported now lose their seat: its component gets `nobody` as the parent, once.
void let_go(const Waiting& waited, KilnEntity nobody);
// Who lost their seat in the last step.
std::vector<KilnEntity> gone();

}  // namespace kw::departures

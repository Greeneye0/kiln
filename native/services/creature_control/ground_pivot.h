// SPDX-License-Identifier: MIT
// kiln.creature_control: a body on the ground turns about a point along itself (KilnGroundDriveCommand.pivot). The game
// turns every body about its own middle. Kiln's stage right after that step moves the body by what puts the point back
// where it was, before the game's own collider sweep, so a wall stops this move like any other. A second stage, after the
// game has worked out how far the body moved, takes the part that came from turning out again: a creature that turns on
// the spot isn't walking.
#pragma once

#include <cstdint>

#include "services/kiln_world.h"

namespace kcc {

// Metres, either way: beyond any body, near enough that one step can't sweep the body across the world. As for a flight's
// pivot (flight.cpp kFarthestPoint).
constexpr float kMaxPivot = 16;

void ground_pivot_init(const KilnWorldApi* world, bool layout_ok);
// Every Pre: the orders of the last step hold in this one. epoch 0: no usable server world.
void ground_pivot_pre(uint64_t epoch, const KilnTickInfo* tick);
// Tick thread. The first call in a world asks for the two stages: without one, nothing of the game is wrapped.
bool ground_pivot_ready();
// From the ground drive program, with the input it wrote: for the next step only.
void ground_pivot_order(KilnEntity entity, float metres);
void ground_pivot_reset_for_test();

}  // namespace kcc

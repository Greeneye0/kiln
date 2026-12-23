// SPDX-License-Identifier: MIT
// The body's pitch and roll in flight. The engine's actor_rotation rebuilds the rotation every step and takes the nose
// back, so an order's attitude is written by a stage right after it. Kiln remembers each body it has tilted and takes
// the tilt out again itself, also after the lease or the mod is gone, until the body is upright or it or its world is.
#pragma once

#include <cstdint>

#include "../world/kiln_world_lifetime_internal.h"
#include "services/kiln_world.h"

namespace kcc {

// Finite, and |length squared - 1| <= 0.002. Managed code refuses beyond 0.001, so rounding between the two can't make
// this refuse what it let through.
bool unit_rotation(const float (&q)[4]);
void normalize_rotation(float (&q)[4]);

// At flight_register. `layout_ok`: CurrentTransform.orientation is where the guard table says.
void attitude_init(const KilnWorldApi* world, bool layout_ok);
// Once in each server Pre, before this step's orders: forgets upright and gone bodies; the others are levelled in this
// step unless an order follows. `tick` null: no world steps.
void attitude_pre(uint64_t epoch, const KilnTickInfo* tick, const KilnWorldLifetimeInternalApi* ledger);
// This step the body gets `q` (of length 1) instead.
void attitude_order(KilnEntity entity, uint32_t incarnation, const float (&q)[4]);
// After the Pre's orders: puts the stage on actor_rotation when a world's first attitude asked for it.
void attitude_commit();
// An order for the next step has an attitude, so the stage can be there before it.
void attitude_want();
// Whether an attitude ordered now turns the body in this step.
bool attitude_turns();
// The body's rotation into `out`; left as it is when there is nothing to read.
void attitude_read(KilnEntity entity, float (&out)[4]);
// The rotation it has in this step, after the Pre's orders and attitude_commit: the ordered one, else as attitude_read.
void attitude_next(KilnEntity entity, float (&out)[4]);
void attitude_reset_for_test();

}  // namespace kcc

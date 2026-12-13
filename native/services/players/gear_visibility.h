// SPDX-License-Identifier: MIT
// Internal entry points for kiln.playerstate's per-slot gear visibility read/write path.
#pragma once

#include "kiln_api.h"
#include "services/kiln_playerstate.h"

namespace kiln::playerstate::gear {

void ready(const KilnApi* api, KilnOwner owner);

KilnResult KILN_CALL read(KilnEntity entity, KilnPlayerGearVisibility* out);
KilnResult KILN_CALL write(KilnOwner owner, KilnEntity entity, const KilnPlayerInputSession* session,
                           uint32_t mask, uint32_t hidden, KilnPlayerGearWriteFn callback, void* user,
                           uint64_t* ticket);

}  // namespace kiln::playerstate::gear

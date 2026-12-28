// SPDX-License-Identifier: MIT
// Internal wiring between items.cpp (kiln-items.dll) and gather.cpp (kiln.gather v1, since 1.0).
#pragma once

#include "kiln_api.h"

namespace kitems {

void gather_ready();
void gather_publish();
void gather_pre();
void gather_world_stop();
void gather_cancel_owner(KilnOwner owner);

}  // namespace kitems

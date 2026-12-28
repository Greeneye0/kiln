// SPDX-License-Identifier: MIT
#pragma once
#include "kiln_api.h"
#include "saves_furniture_internal.h"

namespace ksaves::furniture {

// kiln.saves' start: what the running build has for it (the row saves.furniture). Hooks nothing.
const KilnSavesFurnitureInternalApi* start(const KilnApi* api, KilnOwner owner);
void new_world();

}  // namespace ksaves::furniture

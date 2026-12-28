// SPDX-License-Identifier: MIT
// The breeze on swinging lines (capability visuals.line_wind): line_wind.cpp is the game's side of line_wind_core.h.
#pragma once
#include "kiln_api.h"
#include "services/kiln_caps.h"

namespace klw {
void wind_init(const KilnApi* api, KilnOwner owner);
void wind_ready(const KilnCapsApi* caps);
void wind_unload();
}  // namespace klw

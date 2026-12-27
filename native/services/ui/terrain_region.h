// SPDX-License-Identifier: MIT
#pragma once
#include "services/kiln_render.h"

namespace kui::region {
KilnResult KILN_CALL request(KilnOwner, KilnHandle, const KilnTerrainRequest*, KilnHandle*);
KilnResult KILN_CALL read(KilnOwner, KilnHandle, KilnTerrainSnapshot*, uint8_t*, size_t);
void ready(bool cleanup);
void retire(KilnOwner);
void shutdown();
} // namespace kui::region

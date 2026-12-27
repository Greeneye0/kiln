// SPDX-License-Identifier: MIT
#pragma once

#include "kiln_api.h"

// Private change counter for cached game_wrap_info state. Per-slice statistics are deliberately excluded.
// Sample before inspecting handles. A concurrent change will then be observed no later than the next Pre.
inline constexpr char kWorldWrapRevision[] = "kiln.internal.world.wrap_revision";
struct KilnWorldWrapRevisionApi {
    KilnServiceHeader header;
    uint64_t(KILN_CALL* read)();
};

// SPDX-License-Identifier: MIT
// Process-internal bridge from kiln.playeranim to kiln.gamedata's ActionSequenceRegistry binder.
#pragma once
#include "kiln_api.h"

namespace kiln::animation {
inline constexpr char service[] = "kiln.internal.gamedata.boot_sequences";
struct Bridge {
    KilnServiceHeader header;
    // Queue a resource pinned by kiln.playeranim, before the engine creates a world.
    KilnResult(KILN_CALL* stage)(const uint8_t guid[16]);
    // Verify insertion into this live world's action registry.
    bool(KILN_CALL* ready)(uint32_t id, uintptr_t world);
};
}

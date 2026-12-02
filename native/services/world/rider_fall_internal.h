// SPDX-License-Identifier: MIT
// These tables are private to trusted, build-matched Kiln services.
#pragma once

#include "kiln_api.h"

#define KILN_RIDER_FALL_SERVICE "kiln.internal.rider_fall"
#define KILN_RIDER_FALL_VERSION 1u
#define KILN_RIDER_FALL_COMBAT_SERVICE "kiln.internal.rider_fall.combat"

struct KilnRiderFallApi {
    KilnServiceHeader header;
    // Tick thread only. Acquire before board. Pass the exact child key opened for this server world.
    KilnResult(KILN_CALL* begin)(uint64_t world, KilnEntity child, uint32_t generation, uint64_t player_session,
                                KilnHandle* protection);
    bool(KILN_CALL* valid)(KilnHandle protection);
    // Release after verifying a bounded recovery or the old session's end. A stale token cannot release a successor.
    KilnResult(KILN_CALL* release)(KilnHandle protection);
    // Worker-side check for the exact generation's fall record captured by the most recent Pre.
    bool(KILN_CALL* suppress)(KilnEntity entity, uintptr_t world, const float* record, uint64_t step);
    bool(KILN_CALL* armed)();
};

struct KilnRiderFallCombatApi {
    KilnServiceHeader header;
    // Tick thread. True only after the installed infliction hook has bound the production guard.
    bool(KILN_CALL* ready)();
};

namespace kw::rider_fall {
void init();
void pre(const KilnTickInfo* tick);
void stopping();
}

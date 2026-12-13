// SPDX-License-Identifier: MIT
// These tables are private to trusted, build-matched Kiln services.
#pragma once
#include "kiln_api.h"
#include "services/kiln_attachments.h"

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
    // Tick thread. Ready to acquire a guard. While idle the infliction taps may still be asleep.
    bool(KILN_CALL* ready)();
    // Called with the reservation published. True only once both lazy fall taps are installed.
    bool(KILN_CALL* arm)();
};

namespace kw::rider_identity { struct LabRider; }

namespace kw::rider_fall {
// Attach the admitted synthetic identity to an existing fall hold exactly once.
bool bind_lab_rider(KilnHandle protection, const rider_identity::LabRider& bot);
void init();
void pre(const KilnTickInfo* tick);
void stopping();
// Lock-free at stock application, after the consuming step's fall reset.
bool current(KilnHandle protection, const KilnAttachmentKey& rider, uint64_t step);
}

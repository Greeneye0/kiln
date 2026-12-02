// SPDX-License-Identifier: MIT
#pragma once

#include "services/kiln_attachments.h"
#include "services/kiln_world.h"

inline constexpr char kRiderLandingService[] = "kiln.internal.rider_recovery.landing";
inline constexpr char kRiderLandingContinuityService[] = "kiln.internal.rider_recovery.landing_continuity";
inline constexpr uint32_t kRiderLandingVersion = 1;

struct RiderLandingCandidate {
    KilnAttachmentKey rider;
    KilnAttachmentKey pad;  // zero entity selects the nearby ground route
    int64_t feet[3];        // exact native coordinates, signed 32.32 metres
    uint64_t step;
    uint32_t realm;
};

struct RiderLandingProofRequest {
    RiderLandingCandidate candidate;
    KilnVec3 center;
    KilnVec3 half_extents;
};

struct RiderLandingContinuityApi {
    KilnServiceHeader header;
    // Capture the before-read identity of the exact support and body volume. A proof must
    // additionally cover this rider's retained fall protection and live body dimensions.
    bool(KILN_CALL* capture)(const RiderLandingProofRequest*, uint64_t protection, uint64_t* proof);
    // A lock-free check must accept a proof that is still current after the Pre queries and
    // immediately before the worker's stock transform write. An old step or unknown proof fails.
    bool(KILN_CALL* current)(const RiderLandingProofRequest*, uint64_t protection, uint64_t proof);
};

struct RiderLandingApi {
    KilnServiceHeader header;
    // Server Pre only. A non-null, live pad selects the exact engine-supported alternate.
    bool(KILN_CALL* candidate)(const KilnAttachmentKey* rider, const KilnAttachmentKey* pad, RiderLandingCandidate*);
    // Rechecks support and volume on the exact step the stock program consumes this move.
    // The callback reports stock displacement. The core must still confirm ordinary standing.
    KilnResult(KILN_CALL* move)(const RiderLandingCandidate*, uint64_t protection, KilnTeleportFn, void*, uint64_t*);
    bool(KILN_CALL* standing)(const RiderLandingCandidate*);
};

namespace kw {
void rider_landing_ready();
void rider_landing_stop();
}

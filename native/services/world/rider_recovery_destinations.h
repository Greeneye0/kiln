// SPDX-License-Identifier: MIT
// Trusted Kiln-internal engine seam for mortal rider recovery. Calls run between server world steps and may not
// reenter the attachment provider.
#pragma once

#include "services/kiln_attachments.h"
#include "rider_recovery.h"

inline constexpr char kRiderRecoveryDestinationsService[] = "kiln.internal.rider_recovery.destinations";
inline constexpr uint32_t kRiderRecoveryDestinationsVersion = 2u;

struct RiderRecoveryDestinationsApi {
    KilnServiceHeader header;
    // Mortal admission for the exact player and seat. The production provider refuses every request while the
    // Beta 1 owner decision is pending: no switch on a player's server opens it. Only a disposable lab opens it
    // (kiln.labbot available and the lab-only marker present when kiln.world started; docs/re/rider-recovery.md).
    bool(KILN_CALL* seat)(const KilnAttachmentRequest* request);
    kw::recover::Live(KILN_CALL* live)(const KilnAttachmentKey* rider);
    // Cheap current readiness of the services a recovery needs. Repeated every Pre while mounted.
    bool(KILN_CALL* qualified)(const KilnAttachmentKey* rider);
    // Look ahead for a voluntary exit. The rider is still attached at this point. Submits nothing; only Nearby can
    // answer true.
    bool(KILN_CALL* can_place)(const KilnAttachmentKey* rider, kw::recover::Destination route, uint32_t clock);
    // One bounded step of the route's candidate search. Accepted means exactly one guarded displacement was
    // submitted; its final revalidation runs in the Pre of the step that consumes it. Refused leaves the rider
    // untouched and lets the core take the next rung.
    kw::recover::Place(KILN_CALL* place)(const KilnAttachmentKey* rider, kw::recover::Destination route,
                                         uint32_t exit_clock, KilnHandle protection);
    // Native verified standing at the last accepted destination: no positive overlap and grounded walkable contact,
    // sustained over consecutive steps.
    bool(KILN_CALL* settled)(const KilnAttachmentKey* rider);
    // The last accepted move ended without verified standing (refused, displaced, overlapping or never grounded).
    // False while it is still pending. True once per failure.
    bool(KILN_CALL* placement_refused)(const KilnAttachmentKey* rider);
    // Native verified standing where the rider is now, without a move. Used after placement is exhausted.
    bool(KILN_CALL* standing_here)(const KilnAttachmentKey* rider);
    // The core finished this rider's recovery; drop any per-rider state.
    void(KILN_CALL* forget)(const KilnAttachmentKey* rider);
};

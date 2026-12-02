// SPDX-License-Identifier: MIT
// Trusted Kiln-internal engine seam for mortal rider recovery. A build must qualify and publish this
// table before the attachment safety provider accepts any rider. Calls run between server world steps
// and may not reenter the attachment provider.
#pragma once

#include "services/kiln_attachments.h"
#include "rider_recovery.h"

inline constexpr char kRiderRecoveryDestinationsService[] = "kiln.internal.rider_recovery.destinations";
inline constexpr uint32_t kRiderRecoveryDestinationsVersion = 1u;

struct RiderRecoveryDestinationsApi {
    KilnServiceHeader header;
    // Qualifies the exact player and seat, two same-realm destinations and a safe terminal outcome.
    bool(KILN_CALL* seat)(const KilnAttachmentRequest* request);
    kw::recover::Live(KILN_CALL* live)(const KilnAttachmentKey* rider);
    // Cheap current readiness for this rider's realm, including the engine-supported destination and terminal.
    // Repeated every Pre while mounted. The geometry checks belong to can_place() and place().
    bool(KILN_CALL* qualified)(const KilnAttachmentKey* rider);
    // Look ahead for a voluntary exit. The rider is still attached at this point.
    bool(KILN_CALL* can_place)(const KilnAttachmentKey* rider, kw::recover::Destination route, uint32_t clock);
    // Rechecks the target, rider generation, session and realm before applying a displacement. If applying in a
    // later step, the backend owns a generation-pinned, realm-pinned proof at that write boundary. A true result
    // accepts exactly one displacement. A false result leaves the rider untouched.
    bool(KILN_CALL* place)(const KilnAttachmentKey* rider, kw::recover::Destination route, uint32_t clock,
                            KilnHandle protection);
    // A same-session ordinary standing state with clearance verified, or a qualified terminal transition.
    bool(KILN_CALL* settled)(const KilnAttachmentKey* rider);
    // The last accepted move ended without a safe standing result. Keep false while that move or
    // its standing confirmation remains pending. True lets the core try the other route.
    bool(KILN_CALL* placement_refused)(const KilnAttachmentKey* rider);
    // The bounded terminal route's result. May be polled until the already-admitted transition is verified.
    // False never grants permission to release protection. When still attached only a route that does
    // not displace the attached body may be used.
    bool(KILN_CALL* terminal)(const KilnAttachmentKey* rider, bool detached);
};

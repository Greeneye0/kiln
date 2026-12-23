// SPDX-License-Identifier: MIT
// Trusted Kiln-internal engine seam for mortal rider recovery. Calls run between server world steps and may not
// reenter the attachment provider.
#pragma once

#include "services/kiln_attachments.h"
#include "rider_recovery.h"

inline constexpr char kRiderRecoveryDestinationsService[] = "kiln.internal.rider_recovery.destinations";
inline constexpr uint32_t kRiderRecoveryDestinationsVersion = 3u;

struct RiderRecoveryDestinationsApi {
    KilnServiceHeader header;
    // Mortal admission for the exact player and seat, from the sources open now (attachment_rider.h): a real player
    // (player carry, on by default; kiln.json "riding": {"playerCarry": false} turns it off) or, on a disposable lab
    // (kiln.labbot available and the lab-only marker present when kiln.world started), the exact lab bot
    // (docs/re/rider-recovery.md "Who may ride").
    bool(KILN_CALL* seat)(const KilnAttachmentRequest* request);
    kw::recover::Live(KILN_CALL* live)(const KilnAttachmentKey* rider);
    // Cheap current readiness of the services a recovery needs. Repeated every Pre while mounted.
    bool(KILN_CALL* qualified)(const KilnAttachmentKey* rider);
    // Nearby probe retained for layout compatibility. Dismounts never call it.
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
    // Native verified standing where the rider is now, without a move. `left` is the creature it got off (null for a ride
    // that ended on the ground as in 0.2.0-dev.33.27, and for a drill): that body (that generation only) never counts against the rider. Ground contact on a creature in the air
    // is no ground, whoever's it is; left_in_air says so for `left` once that body is gone.
    bool(KILN_CALL* standing_here)(const KilnAttachmentKey* rider, const KilnAttachmentKey* left, bool left_in_air);
    // The core finished this rider's recovery; drop any per-rider state.
    void(KILN_CALL* forget)(const KilnAttachmentKey* rider);
    // The game has the rider on the ground, in water or holding on to something now (its own state flags, no Kiln check
    // of that ground; `left` as in standing_here; without it only the Grounded flag counts). A released rider's drop is over once this holds for a moment.
    bool(KILN_CALL* on_ground)(const KilnAttachmentKey* rider, const KilnAttachmentKey* left, bool left_in_air);
    // One look at the rider's own body box, without the rider, `left` and the `count` other riders who left it too: is
    // something inside it? Unknown while the answer isn't in, Busy when the step's one query was not to be had (ask
    // again in the next step after either).
    kw::recover::Body(KILN_CALL* look)(const KilnAttachmentKey* rider, const KilnAttachmentKey* left,
                                       const KilnAttachmentKey* others, uint32_t count);
};

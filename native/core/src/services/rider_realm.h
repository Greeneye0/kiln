// SPDX-License-Identifier: MIT
#pragma once

#include "services/kiln_attachments.h"

#define KILN_RIDER_REALM_SERVICE "kiln.internal.rider_realm"
#define KILN_RIDER_REALM_VERSION 1

// Trusted native relationship between the rider's current world and the Queries geometry in that world.
struct KilnRiderRealmApi {
    KilnServiceHeader header;

    // Server Pre only, outside a game program. Validate the exact rider and publish a proof for this native step.
    // The returned index is usable by kiln.queries. On false the output is unspecified.
    bool(KILN_CALL* resolve)(const KilnAttachmentKey* rider, uint32_t* realm);

    // The consuming worker may call without a lock or access to the game's mutable registries. A missing,
    // superseded or expired proof, or a different world, rider or realm, returns false.
    bool(KILN_CALL* current)(const KilnAttachmentKey* rider, uint32_t realm, uint64_t native_step);
};

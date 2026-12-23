// SPDX-License-Identifier: MIT
// Kiln-internal. A process-pinned, trusted service supplies mortal rider safety.
// Only valid may run inside an ECS program. Other calls are on the server tick outside an ECS program.
// No callback may call back into attachments.
#pragma once

#include "services/kiln_attachments.h"

#define KILN_ATTACHMENT_SAFETY_SERVICE "kiln.internal.attachments.safety"
#define KILN_ATTACHMENT_SAFETY_VERSION 1u

// A teleport took the rider off the seat: they come down where it put them, at the game's speed and protected as off a
// creature in the air, and are never moved.
inline constexpr uint32_t KILN_ATTACH_EXIT_TELEPORTED = ~0u;

struct KilnAttachmentSafetyApi {
    KilnServiceHeader header;
    // KILN_OK and a nonzero token only after protection and a qualified bounded recovery are secured.
    KilnResult(KILN_CALL* begin)(KilnOwner owner, KilnHandle relation, const KilnAttachmentRequest* request,
                                KilnHandle* protection);
    // A nonblocking snapshot of guard validity, safe on the program worker. False seals normal writes and forces
    // recovery. Protection remains in effect during teardown.
    bool(KILN_CALL* valid)(KilnHandle protection);
    // Accept the proposed offset only within the same protection and recovery envelope.
    bool(KILN_CALL* update)(KilnHandle protection, const KilnAttachmentRequest* request);
    // A voluntary exit may refuse without changing the protection. Forced exits revoke
    // control immediately. If recovery returns WRONG_THREAD during a system callback,
    // the next Pre retries the handoff before removing the relation.
    KilnResult(KILN_CALL* prepare_end)(KilnHandle protection, uint32_t reason);
    // The owned component has been verified removed, lost its exact child, or its world stopped.
    // This does not release recovery protection. The provider completes recovery under its own lifetime.
    void(KILN_CALL* complete_end)(KilnHandle protection, uint32_t reason);
    // The exit a mod chose (KILN_ATTACH_EXIT_*), in place of prepare_end(VOLUNTARY). As there, a refusal changes no
    // protection. Also takes KILN_ATTACH_EXIT_TELEPORTED. Appended to v1 (header.size tells).
    KilnResult(KILN_CALL* prepare_exit)(KilnHandle protection, uint32_t exit);
};

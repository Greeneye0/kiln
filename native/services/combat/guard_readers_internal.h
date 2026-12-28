// SPDX-License-Identifier: MIT
// Private to the build-matched kiln.world and kiln.combat services. Managed subscriptions can begin
// after the scheduler has closed. Give existing programs first choice of the shared slots at boot.
#pragma once
#include "kiln_api.h"

#define KILN_GUARD_READERS_SERVICE "kiln.internal.combat.guard_readers"

struct KilnGuardReadersApi {
    KilnServiceHeader header;
    // Once, during the first server world's setup, after its write program and before registration closes.
    void(KILN_CALL* register_readers)(bool hit_event, bool parry_event);
};

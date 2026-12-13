// SPDX-License-Identifier: MIT
// Lab-only drill for core-owned rider recovery. Registration requires <kiln data>/kiln.world/rider-recovery-drill
// when kiln.world starts. Each call requires the tick thread outside a program and an available kiln.labbot
// (policy "any" and a lab port).
#pragma once

#include "rider_landing.h"
#include "services/kiln_attachments.h"

inline constexpr char kRiderRecoveryDrillService[] = "kiln.internal.rider_recovery.drill";
inline constexpr uint32_t kRiderRecoveryDrillVersion = 1u;

struct RiderRecoveryDrillApi {
    KilnServiceHeader header;
    // Starts a core-owned recovery as an admitted ride followed by a forced attachment end would: the rider's fall
    // protection is acquired, carry authority revoked and, unless still_attached, the removal confirmed. The
    // production admission check (which refuses every mortal rider) is the only step this bypasses.
    KilnResult(KILN_CALL* start)(const KilnAttachmentKey* rider, uint32_t still_attached, KilnHandle* token);
    // Another forced end of the same recovery (repeated exit). It cannot extend the deadline.
    KilnResult(KILN_CALL* exit)(KilnHandle token, uint32_t reason);
    // The attachment service's removal confirmation, as after an owner unload.
    KilnResult(KILN_CALL* detached)(KilnHandle token);
    // kw::recover::Outcome so far, and accepted moves. On refusal, outcome returns None with zero moves
    // and faulted returns true.
    uint32_t(KILN_CALL* outcome)(KilnHandle token, uint32_t* moves);
    bool(KILN_CALL* faulted)();
    // Clears the admission seal a deliberate stranded fixture left; only with no recovery active.
    KilnResult(KILN_CALL* reset)();
    void(KILN_CALL* seam)(kw::landing::SeamFn fn, void* user);
    // One native verification where the rider stands (mode 0), or a raw self check (landing::lab_self modes 1-3).
    // Returns the landing::Verdict; why is a static string.
    uint32_t(KILN_CALL* probe)(const KilnAttachmentKey* rider, uint32_t mode, kw::landing::Probe* out, const char** why);
    // The next `count` final revalidations refuse as if the origin scan had no budget (a transient refusal).
    void(KILN_CALL* starve)(uint32_t count);
    // The recovery token an admitted ride's rider holds now (from admission to its terminal outcome), 0 when none:
    // a fixture follows a real ride's exit with outcome().
    KilnHandle(KILN_CALL* rider_token)(const KilnAttachmentKey* rider);
};

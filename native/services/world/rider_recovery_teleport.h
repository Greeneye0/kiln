// SPDX-License-Identifier: MIT
#pragma once

#include "services/kiln_attachments.h"
#include "services/kiln_world.h"

inline constexpr char kRiderRecoveryTeleportService[] = "kiln.internal.rider_recovery.teleport";
inline constexpr uint32_t kRiderRecoveryTeleportVersion = 1u;

struct RiderRecoveryTeleportRequest {
    uint32_t size;
    uint32_t realm;
    KilnAttachmentKey rider;
    int64_t target[3];  // exact stock target, signed 32.32 world metres, XYZ
    // Server Pre of stock application: recheck support, whole volume, realm and continuous protection
    // at this exact destination. Do not reenter teleport. The proof expires after this one step.
    bool(KILN_CALL* revalidate)(const RiderRecoveryTeleportRequest*, uint64_t step);
    // ECS worker or server job, immediately before the one-row stock update. Lock-free: recheck
    // current realm/protection and that the exact target's support and whole-volume proof stays valid.
    // A preceding Pre result alone does not establish continuity through concurrent physics/voxel edits.
    bool(KILN_CALL* current)(const RiderRecoveryTeleportRequest*, uint64_t step);
    KilnTeleportFn result;
    void* user;
};

struct RiderRecoveryTeleportApi {
    KilnServiceHeader header;
    // Lazy installation; returns true when the exact stock server update is guarded. Server tick only.
    bool(KILN_CALL* ready)();
    // One request outstanding. Callbacks and user data must remain live until result or server stop.
    KilnResult(KILN_CALL* submit)(const RiderRecoveryTeleportRequest*, uint64_t* request);
    // Captures the native spawn pad coordinates at yaw 0 for the exact rider and pad identity.
    // The caller still qualifies the pad's realm, standing support and volume before using the target.
    KilnResult(KILN_CALL* pad_target)(const KilnAttachmentKey* rider, const KilnAttachmentKey* pad, int64_t target[3]);
};

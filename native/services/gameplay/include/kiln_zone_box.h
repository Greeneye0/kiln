// SPDX-License-Identifier: MIT
// kiln.internal.zone_box (since 0.2.0-dev.33.26): kiln.gameplay's exact answer to "does a protection zone deny this
// somewhere in a box?", for kiln.build's RespectZones edits and Kiln.Build's water and site checks. Kiln-internal: the
// same build only, not in the ABI or the SDK (docs/kiln/services/README.md, "Kiln-internal tables").
#pragma once
#include <cstddef>
#include <cstdint>

#include "services/kiln_gameplay.h"

#define KILN_ZONE_BOX_SERVICE "kiln.internal.zone_box"
constexpr uint32_t KILN_ZONE_BOX_VERSION = 1;
constexpr uint32_t KILN_ZONE_BOX_UNDECIDED = 0xFFFFFFFFu;

struct KilnZoneBoxApi {
    KilnServiceHeader header;
    // The zone that denies `actor` one of `actions` (KILN_GAMEPLAY_DENY_BUILD, _BREAK, _TERRAFORM) somewhere in the box
    // from `lo` to `hi`, edges included; 0 = none; KILN_ZONE_BOX_UNDECIDED = too intricate to decide (refuse). The
    // answer is zone_denies' answer over every point of the box, but for one thing: where allowing SMALLEST_WINS zones
    // that share a face or a surface miss each other by up to 1 mm (rounding), that gap does not deny. A tolerance for
    // touching a zone is the caller's to take off the box.
    // Same threads as KilnGameplayApi::zone_denies_sphere (the published snapshot).
    uint32_t (KILN_CALL* check)(KilnEntity actor, KilnVec3 lo, KilnVec3 hi, uint32_t actions);
};
// Kiln.Gameplay reads it as GameplayNative.ZoneBoxTable (managed/services/Kiln.Gameplay/Native.cs)
static_assert(sizeof(KilnVec3) == 24 && sizeof(KilnZoneBoxApi) == 16 && offsetof(KilnZoneBoxApi, check) == 8);

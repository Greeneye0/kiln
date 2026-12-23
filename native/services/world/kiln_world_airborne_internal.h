/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): checked with the build stamp, never an ABI promise.
 *
 * kiln.internal.world.airborne v1 (0.2.0-dev.33.28): kiln.creature_control tells kiln.world when a creature it flies leaves the
 * ground and when it is on it again, so that a forced end of a ride in the air goes straight to a protected fall.
 * It also answers the riding switches kiln.world read from kiln.json.
 * Published by kiln-world.dll; resolved through the KilnApi of kiln/services DLLs only (the core's kiln.internal. rule).
 * A consumer takes the table only with header.version == KILN_WORLD_AIRBORNE_INTERNAL_VERSION and header.size covering
 * what it calls. Without it nothing is noted; flight works on.
 */
#pragma once
#include <cstdint>

#include "kiln_api.h"

#define KILN_WORLD_AIRBORNE_INTERNAL_SERVICE "kiln.internal.world.airborne"
#define KILN_WORLD_AIRBORNE_INTERNAL_VERSION 1u

/* Bits of riding(). Flying with a player in the saddle needs both. */
#define KILN_WORLD_RIDING_CARRY 1u  /* kiln.json riding.playerCarry: players may be carried on a mount */
#define KILN_WORLD_RIDING_FLIGHT 2u /* kiln.json riding.playerFlight: players may fly on a creature */

extern "C" {

typedef struct KilnWorldAirborneInternalApi {
    KilnServiceHeader header; /* { sizeof(KilnWorldAirborneInternalApi), KILN_WORLD_AIRBORNE_INTERNAL_VERSION } */
    /* Server tick thread. The body `body` is in the air (in_air 1) or on the ground (0). incarnation: the number the
     * world's lifetime ledger gives this body now (the KilnAttachmentKey.generation of the same body), never 0.
     * Called once at each change between ground and air of a body the flight controller flies. A body it stops flying
     * while in the air (lease lost, mod gone) stays as last told until the controller sees it on the ground, and is told
     * then; a body that disappears is not told again. The last call for a (body, incarnation) is what holds.
     * KILN_OK; KILN_ERR_INVALID_ARGUMENT for body 0, incarnation 0 or in_air above 1; KILN_ERR_WRONG_THREAD. */
    KilnResult(KILN_CALL* set)(KilnEntity body, uint32_t incarnation, uint32_t in_air);
    /* Any thread: the "riding" switches of kiln.json as kiln.world read them when it started (both set by default):
     * KILN_WORLD_RIDING_* bits. Read them for a server world; a section of this side replaces the top one, key by key. */
    uint32_t(KILN_CALL* riding)(void);
} KilnWorldAirborneInternalApi;

static_assert(sizeof(KilnWorldAirborneInternalApi) == sizeof(KilnServiceHeader) + 2 * sizeof(void*),
              "kiln.internal.world.airborne v1 layout");

}  // extern "C"

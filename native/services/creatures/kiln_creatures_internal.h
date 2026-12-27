/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): checked with the build stamp, never an ABI promise.
 *
 * kiln.internal.creatures v1 (0.2.0-dev.33.35): the speed a creature had before a mod's speed change on it, for the
 * limits kiln.creature_control takes from a creature that takes off without a profile.
 * Published by kiln-creatures.dll; resolved through the KilnApi of kiln/services DLLs only (the core's kiln.internal. rule).
 * A consumer takes the table only with header.version == KILN_CREATURES_INTERNAL_VERSION and header.size covering what
 * it calls. Without it the body's own speed is read as it stands.
 */
#pragma once
#include <cstdint>

#include "kiln_api.h"

#define KILN_CREATURES_INTERNAL_SERVICE "kiln.internal.creatures"
#define KILN_CREATURES_INTERNAL_VERSION 1u

extern "C" {

typedef struct KilnCreaturesInternalApi {
    KilnServiceHeader header; /* { sizeof(KilnCreaturesInternalApi), KILN_CREATURES_INTERNAL_VERSION } */
    /* Server tick thread. *metres_per_second = the creature's run speed from before the first speed change Kiln holds
     * on it (KILN_CF_SPEED of kiln.creatures, any owner).
     * KILN_OK; KILN_ERR_NOT_FOUND: Kiln holds none, so the body's Movement is its own; KILN_ERR_WRONG_THREAD;
     * KILN_ERR_UNAVAILABLE: no server world. */
    KilnResult(KILN_CALL* own_run_speed)(KilnEntity entity, float* metres_per_second);
} KilnCreaturesInternalApi;

static_assert(sizeof(KilnCreaturesInternalApi) == sizeof(KilnServiceHeader) + sizeof(void*),
              "kiln.internal.creatures v1 layout");

}  // extern "C"

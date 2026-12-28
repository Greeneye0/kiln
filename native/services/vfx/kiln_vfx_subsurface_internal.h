/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): checked with header.version and header.size, never an ABI promise.
 *
 * kiln.internal.vfx.subsurface v1 (light under the skin; docs/kiln/modding/materials.md): from kiln.vfx to kiln.ui.
 * kiln.vfx counts, while it builds this start's materials, those that ask for it. kiln.ui asks when the game creates its
 * lighting shader and its model shaders: 0 leaves every one of them the game's own. Published by kiln-vfx.dll in the game
 * client only; resolved through the KilnApi of kiln/services DLLs only (the core's kiln.internal. rule). Without the table
 * (another kiln.vfx) the shaders stay the game's.
 *  - wanted(): the number of this start's materials with light under the skin; 0 also before they are built. Any thread.
 *  - report(state, reason, why): kiln.ui's outcome, for the capability row vfx.subsurface (KILN_VFX_SUBSURFACE_*). With
 *    OFF, reason KILN_CAP_REASON_POLICY when a switch turned it off; any other is kept as KILN_CAP_REASON_FAULTED. The
 *    first OFF stays for the session. Any thread.
 */
#pragma once
#include <cstddef>
#include <cstdint>

#include "kiln_api.h"

#define KILN_VFX_SUBSURFACE_INTERNAL_SERVICE "kiln.internal.vfx.subsurface"
#define KILN_VFX_SUBSURFACE_INTERNAL_VERSION 1u

extern "C" {

/* report() states */
enum {
    KILN_VFX_SUBSURFACE_PATCHED = 1, /* patched shaders went to the driver; the lighting pipeline isn't made yet */
    KILN_VFX_SUBSURFACE_RUNS = 2,    /* the lighting pipeline was made with the patched shader */
    KILN_VFX_SUBSURFACE_OFF = 3,     /* the game's light stays (switched off, refused by the matcher or the driver) */
};

typedef struct KilnVfxSubsurfaceInternalApi {
    KilnServiceHeader header; /* { sizeof(KilnVfxSubsurfaceInternalApi), KILN_VFX_SUBSURFACE_INTERNAL_VERSION } */
    uint32_t(KILN_CALL* wanted)(void);
    void(KILN_CALL* report)(uint32_t state, uint32_t reason, const char* why);
} KilnVfxSubsurfaceInternalApi;

}  // extern "C"

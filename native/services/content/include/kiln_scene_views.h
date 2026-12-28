/* SPDX-License-Identifier: MIT
 * kiln.internal.scene_views v1: how many second views of the world this start of the game makes room for (limits.sceneViews,
 * since 1.0). Kiln-internal (docs/kiln/services/README.md "Kiln-internal tables"): NOT a public ABI, never in native/core/abi,
 * kiln-abi or the SDK. Published by kiln-content.dll (native/services/content/registry/stage_service.cpp) for one reader:
 * kiln.ui (native/services/ui/view_room.cpp), which makes the room. Clients only.
 *
 * Why: the game sizes its task system and its renderer before it reads a resource, so before the registry stage. This one field
 * is therefore composed once ahead of it, right before the game's own code runs, by the stage's own rules (which mods run here,
 * their order, their edits' order) from what is known by then: the mods' content files and what early code submitted. The stage
 * composes it again with everything; a number that differs by then came too late, and that edit is refused with why.
 *
 * Threads: any; settle() is for the one call before the game's entry point (kiln.internal.entry). */
#ifndef KILN_SCENE_VIEWS_H
#define KILN_SCENE_VIEWS_H
#include <stddef.h>
#include <stdint.h>

#include "kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_SCENE_VIEWS_SERVICE "kiln.internal.scene_views"
#define KILN_SCENE_VIEWS_VERSION 1u

typedef struct KilnSceneViews {
    uint32_t size;    /* set to sizeof(KilnSceneViews) before calling */
    uint32_t settled; /* 1: `start` is this start's number and stays it */
    uint32_t start;   /* what this start is made with; 0: nothing asked, or not settled */
    uint32_t now;     /* what the mods ask for by now: `start` until the registry stage has run */
    char mods[240];   /* who asked for `start`, in the order their edits count, ", " between them; cut to fit */
} KilnSceneViews;     /* 256 bytes */

typedef struct KilnSceneViewsApi {
    KilnServiceHeader header; /* { sizeof(KilnSceneViewsApi), KILN_SCENE_VIEWS_VERSION } */
    /* Settles this start's number at the first call and answers as read() does; later calls change nothing.
     * KILN_ERR_UNAVAILABLE on a server. */
    KilnResult(KILN_CALL* settle)(KilnSceneViews* out);
    KilnResult(KILN_CALL* read)(KilnSceneViews* out); /* never settles anything */
} KilnSceneViewsApi;

#ifdef __cplusplus
}
static_assert(sizeof(KilnSceneViews) == 256 && offsetof(KilnSceneViews, mods) == 16, "kiln.internal.scene_views v1");
static_assert(sizeof(KilnSceneViewsApi) == 24 && offsetof(KilnSceneViewsApi, settle) == 8, "kiln.internal.scene_views v1");
#endif
#endif

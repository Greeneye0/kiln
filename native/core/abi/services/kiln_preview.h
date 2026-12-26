/* SPDX-License-Identifier: MIT
 * kiln.preview v2, registered by kiln-ui.dll next to kiln.render. The v1 prefix (since 0.2.0-dev.32.2) previews
 * the local character. Optional v2 slots add rotation and equipped client entities.
 * Client only: a dedicated server answers UNAVAILABLE (or has no table). Bound to the current client session/world
 * and local-player incarnation; never rebinds after any of them changes. No engine pointers cross this contract.
 *
 * Table calls are lock-protected on any thread. Rendering runs on the main loop. An optional character's resolved
 * appearance is copied on the equipment program's thread. Sizes are 1..4096 in each dimension. Resize is coalesced
 * (last size wins at the next safe backend tick). Info's width/height are the latest requested size. Frame is the
 * last completed frame, not a promise of gameplay-pose mirroring. Zero previews means zero production work; resources
 * already in flight are drained before retirement. With no backend installed, the local create still returns KILN_OK
 * and an UNAVAILABLE handle whose detail explains why. status.installed describes the local backend. Check
 * ui.character_preview.entity separately for the equipped entity source.
 *
 * image returns a borrowed kiln.ui image handle, drawable with the EXISTING kiln.ui image and kiln.render image calls.
 * It draws nothing before a frame is produced. Do not image_free it: release owns it. Ended/released handles return
 * image 0. release is idempotent (also after owner revocation); info after release is ENDED until owner revocation
 * frees the owner's records. Revoked owners cannot create again. Owner 0 is Kiln's own managed UI.
 *
 * Every table starts with KilnServiceHeader; check header.size through the end of each function slot before calling.
 * Output records require size >= sizeof(the record); short or NULL records, NULL out handles and invalid dimensions
 * return KILN_ERR_INVALID_ARGUMENT. Unknown info/resize/image handles return KILN_ERR_NOT_FOUND; resize of a terminal
 * handle returns KILN_ERR_UNAVAILABLE. Outputs contain values only. */
#ifndef KILN_PREVIEW_H
#define KILN_PREVIEW_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_PREVIEW_SERVICE "kiln.preview"
#define KILN_PREVIEW_VERSION 2u /* check header.size and the function pointer for each optional v2 slot */

enum {
    KILN_PREVIEW_WAITING = 0,
    KILN_PREVIEW_READY = 1,
    KILN_PREVIEW_ENDED = 2,       /* terminal: released, client binding changed or subject lost */
    KILN_PREVIEW_FAILED = 3,      /* terminal: detail explains the failure */
    KILN_PREVIEW_UNAVAILABLE = 4  /* no backend on this build/side */
};
/* KilnPreviewInfo.reason */
enum {
    KILN_PREVIEW_NONE = 0,
    KILN_PREVIEW_NO_BACKEND = 1,
    KILN_PREVIEW_RELEASED = 2,
    KILN_PREVIEW_BINDING_CHANGED = 3,
    KILN_PREVIEW_OWNER_REVOKED = 4,
    KILN_PREVIEW_BACKEND_FAILED = 5
};

typedef struct KilnPreviewInfo {
    uint32_t size;
    uint32_t state;
    uint32_t reason;
    uint32_t width, height;
    uint32_t player;
    uint64_t session;
    uint64_t frame;
    char detail[128];
} KilnPreviewInfo;

typedef struct KilnPreviewStatus {
    uint32_t size;
    uint32_t installed;
    uint32_t live_handles;
    char detail[128];
} KilnPreviewStatus;

/* A caller-owned snapshot of the local player's pose and visible equipment slots. No game pointers.
 * The matrix buffer covers the model format's byte-sized joint indices. Only joint_count entries are used. */
typedef struct KilnPreviewSilhouette {
    uint32_t size, player;
    double position[3];
    float rotation[4], scale[3];
    uint32_t joint_count, model_count;
    uint8_t models[64][16];
    float matrices[256 * 16];
} KilnPreviewSilhouette;

typedef struct KilnPreviewApi {
    KilnServiceHeader header; /* { sizeof(KilnPreviewApi), KILN_PREVIEW_VERSION } */
    KilnResult(KILN_CALL* create)(KilnOwner owner, uint32_t width, uint32_t height, KilnHandle* out);
    KilnResult(KILN_CALL* resize)(KilnHandle handle, uint32_t width, uint32_t height);
    KilnResult(KILN_CALL* info)(KilnHandle handle, KilnPreviewInfo* out);
    KilnResult(KILN_CALL* release)(KilnHandle handle);
    KilnResult(KILN_CALL* image)(KilnHandle handle, KilnHandle* out_ui_image);
    KilnResult(KILN_CALL* status)(KilnPreviewStatus* out);
    /* Queues a yaw rotation in radians (0 = default front view); last value wins on the next frame. v2 (0.2.0-dev.32.30;
     * check header.size >= offsetof(KilnPreviewApi, set_rotation) + sizeof(void*)): keeps READY; rejects non-finite
     * radians with KILN_ERR_INVALID_ARGUMENT, unknown handle with KILN_ERR_NOT_FOUND, terminal handle with
     * KILN_ERR_UNAVAILABLE. Any thread. */
    KilnResult(KILN_CALL* set_rotation)(KilnHandle handle, float radians);
    /* Optional v2 tail (0.2.0-dev.33.7). Check header.version >= 2, header.size through create_entity and a non-NULL
     * slot. Bind to a nonzero client entity id. Missing entity returns KILN_ERR_NOT_FOUND. No equipped character
     * components (including fixed-body-only NPCs), unavailable backend or unverified setup returns KILN_ERR_UNAVAILABLE.
     * On error *out is zero. Wait for this character's resolved gear. An incompatible model skeleton fails the handle.
     * Retirement or reuse of the id, a session/generation/template change or loss of equipment components ends it.
     * A layout change alone can keep it alive. info.player remains the local player. */
    KilnResult(KILN_CALL* create_entity)(KilnOwner owner, KilnEntity subject, uint32_t width, uint32_t height, KilnHandle* out);
    /* Optional v2 tail (1.0). Client tick only. Ask only while drawing a local invisibility outline.
     * NULL stops the request (any thread). NOT_FOUND when visible, or while waiting for a fresh pose. */
    KilnResult(KILN_CALL* local_silhouette)(KilnPreviewSilhouette* out);
} KilnPreviewApi;

#ifdef __cplusplus
static_assert(sizeof(KilnPreviewInfo) == 168 && offsetof(KilnPreviewInfo, session) == 24 &&
              offsetof(KilnPreviewInfo, frame) == 32 && offsetof(KilnPreviewInfo, detail) == 40, "KilnPreviewInfo: 168 bytes");
static_assert(sizeof(KilnPreviewStatus) == 140 && offsetof(KilnPreviewStatus, detail) == 12, "KilnPreviewStatus: 140 bytes");
static_assert(offsetof(KilnPreviewApi, create) == 8 && offsetof(KilnPreviewApi, image) == 40 &&
              offsetof(KilnPreviewApi, status) == 48 && offsetof(KilnPreviewApi, set_rotation) == 56 &&
              offsetof(KilnPreviewApi, create_entity) == 64 && offsetof(KilnPreviewApi, local_silhouette) == 72 && sizeof(KilnPreviewApi) == 80, "kiln.preview v2 entity tail");
} /* extern C */
#endif
#endif /* KILN_PREVIEW_H */

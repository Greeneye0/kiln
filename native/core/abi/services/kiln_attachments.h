/* SPDX-License-Identifier: MIT
 * Server-world entity attachments. Calls run on the server tick, outside ECS programs.
 * Capture both endpoints for the current world. Player sessions are checked independently of entity generation.
 * Accepted mutations may need a subsequent simulation step. Query or watch for the verified result.
 */
#ifndef KILN_ATTACHMENTS_H
#define KILN_ATTACHMENTS_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_ATTACHMENTS_SERVICE "kiln.attachments"
#define KILN_ATTACHMENTS_VERSION 1u
#define KILN_ATTACHMENT_POINTS_SERVICE "kiln.attachment_points"
#define KILN_ATTACHMENT_POINTS_VERSION 1u

enum {
    KILN_ATTACH_TARGET_ROOT = 1,
    KILN_ATTACH_TARGET_POINT = 2, /* server animation slot, offset in metres, unit child scale */
    KILN_ATTACH_INHERIT_SCALE = 1u << 0
};

enum {
    KILN_ATTACH_PENDING = 1,
    KILN_ATTACH_ACTIVE = 2,
    KILN_ATTACH_ENDING = 3,
    KILN_ATTACH_ENDED = 4
};

enum {
    KILN_ATTACH_NONE = 0,
    KILN_ATTACH_VOLUNTARY = 1,
    KILN_ATTACH_REPLACED = 2,
    KILN_ATTACH_PARENT_GONE = 3,
    KILN_ATTACH_CHILD_GONE = 4,
    KILN_ATTACH_PARENT_DIED = 5,
    KILN_ATTACH_CHILD_DIED = 6,
    KILN_ATTACH_DISCONNECTED = 7,
    KILN_ATTACH_OWNER_UNLOADED = 8,
    KILN_ATTACH_WORLD_ENDED = 9,
    KILN_ATTACH_CAPABILITY_LOST = 10,
    KILN_ATTACH_ENGINE_CONFLICT = 11,
    KILN_ATTACH_VETOED = 12,
    KILN_ATTACH_BUSY = 13,
    KILN_ATTACH_STALE = 14,
    KILN_ATTACH_CYCLE = 15,
    KILN_ATTACH_GUARD_UNAVAILABLE = 16,
    KILN_ATTACH_POINT_UNAVAILABLE = 17,
    KILN_ATTACH_INVALID = 18,
    KILN_ATTACH_NOT_OWNER = 19,
    KILN_ATTACH_WORLD_MISMATCH = 20,
    KILN_ATTACH_FORCED = 21
};

/* How end_as ends a relation (since 0.2.0-dev.33.28). */
enum {
    KILN_ATTACH_EXIT_NORMAL = 0,    /* as end */
    KILN_ATTACH_EXIT_SAFE_FALL = 1, /* a rider lets go where they are and falls at the game's speed, no fall damage */
                                    /* (off a creature in the air, one inside a wall or a deck is placed first) */
    KILN_ATTACH_EXIT_LET_GO = 2,    /* a rider lets go and Kiln does nothing more for them */
};

enum {
    KILN_ATTACH_BEFORE_END = 1,
    KILN_ATTACH_BEFORE_ATTACH = 2,
    KILN_ATTACH_ATTACHED = 3,
    KILN_ATTACH_UPDATED = 4,
    KILN_ATTACH_FINAL_END = 5
};

typedef struct KilnAttachmentKey {
    KilnEntity entity;
    uint32_t generation;
    uint64_t world;
    uint64_t player_session;
} KilnAttachmentKey;

typedef struct KilnAttachmentOffset {
    float position[3];    /* metres in the target's frame */
    float orientation[4]; /* x, y, z, w; unit quaternion */
} KilnAttachmentOffset;

typedef struct KilnAttachmentRequest {
    uint32_t size;
    uint32_t target;
    uint32_t flags;
    uint32_t point; /* zero for root */
    KilnAttachmentKey parent;
    KilnAttachmentKey child;
    KilnAttachmentOffset offset;
    uint32_t reserved;
} KilnAttachmentRequest;

typedef struct KilnAttachmentState {
    uint32_t size;
    uint32_t state;
    uint32_t reason;
    uint32_t reserved;
    KilnHandle handle;
    KilnOwner owner;
    KilnAttachmentRequest relation;
} KilnAttachmentState;

/* Current verified server point. Revision advances after a confirmed update; a replacement gets a new handle. */
typedef struct KilnAttachmentPointObservation {
    uint32_t size;
    uint32_t slot;
    KilnAttachmentKey parent;
    KilnAttachmentKey child;
    KilnAttachmentOffset offset;
    uint32_t reserved;
    KilnHandle handle;
    uint64_t revision;
} KilnAttachmentPointObservation;

/* Only BEFORE_END and BEFORE_ATTACH can veto: return false to decline. During callbacks mutating calls from other
 * watches are permitted. The service rechecks the proposal and its endpoints before accepting it.
 * FINAL_END is emitted once, even for mandatory cleanup. A retiring watch never runs again. */
typedef bool(KILN_CALL* KilnAttachmentWatchFn)(uint32_t phase, const KilnAttachmentState* state, void* user);

typedef struct KilnAttachmentsApi {
    KilnServiceHeader header;
    KilnResult(KILN_CALL* open)(KilnOwner owner, KilnEntity entity, KilnAttachmentKey* out);
    /* Creates or replaces a relation owned by owner. Other owners' relations and engine relations are refused.
     * On a normal refusal, handle is zero and reason explains it. Replacement always issues a new handle. */
    KilnResult(KILN_CALL* attach)(KilnOwner owner, const KilnAttachmentRequest* request, KilnAttachmentState* out);
    KilnResult(KILN_CALL* update)(KilnOwner owner, KilnHandle handle, const KilnAttachmentOffset* offset,
                                KilnAttachmentState* out);
    /* Exact owned receipt. After owner retirement, only terminal and expired receipts are readable. */
    KilnResult(KILN_CALL* query)(KilnOwner owner, KilnHandle handle, KilnAttachmentState* out);
    KilnResult(KILN_CALL* end)(KilnOwner owner, KilnHandle handle, KilnAttachmentState* out);
    KilnResult(KILN_CALL* watch)(KilnOwner owner, KilnAttachmentWatchFn callback, void* user, KilnHandle* out);
    KilnResult(KILN_CALL* unwatch)(KilnOwner owner, KilnHandle handle);
    /* Optional tail. Ends this owner's exact relation through mandatory recovery, without allowing a veto. */
    KilnResult(KILN_CALL* force_end)(KilnOwner owner, KilnHandle handle, KilnAttachmentState* out);
    /* Optional tail, since 0.2.0-dev.33.28. Ends this owner's relation in a chosen way (KILN_ATTACH_EXIT_*). Watches can veto it, as
     * with end. */
    KilnResult(KILN_CALL* end_as)(KilnOwner owner, KilnHandle handle, uint32_t exit, KilnAttachmentState* out);
} KilnAttachmentsApi;

typedef struct KilnAttachmentPointsApi {
    KilnServiceHeader header;
    /* Read-only, tick thread. Ends cease to be observable as soon as they start. */
    KilnResult(KILN_CALL* observe_point)(KilnEntity child, KilnAttachmentPointObservation* out);
} KilnAttachmentPointsApi;

#ifdef __cplusplus
}
static_assert(sizeof(KilnAttachmentKey) == 24 && sizeof(KilnAttachmentOffset) == 28 &&
              sizeof(KilnAttachmentRequest) == 96 && sizeof(KilnAttachmentState) == 128);
static_assert(offsetof(KilnAttachmentRequest, offset) == 64 && offsetof(KilnAttachmentState, relation) == 32);
static_assert(sizeof(KilnAttachmentPointObservation) == 104);
static_assert(offsetof(KilnAttachmentsApi, open) == 8 && offsetof(KilnAttachmentsApi, force_end) == 64 &&
              offsetof(KilnAttachmentsApi, end_as) == 72 && sizeof(KilnAttachmentsApi) == 80);
static_assert(offsetof(KilnAttachmentPointsApi, observe_point) == 8 && sizeof(KilnAttachmentPointsApi) == 16);
#endif
#endif

/* SPDX-License-Identifier: MIT
 * kiln.internal.bone_layer v1 (since 0.2.0-dev.33.34): the player character's own bones on this PC: the clips mods play on
 * them, the bones mods turn by code, and each bone's length and thickness. Registered by the kiln.visuals plugin
 * (native/services/visuals/bone_layer.cpp). Kiln-internal: shared only by Kiln services and Kiln.Visuals of the same
 * build; mods use the managed CharacterBones / CharacterBody API.
 *
 * Everything here changes what this PC draws and nothing else: the server keeps the game's pose, and no row is saved or
 * sent. Client only. Joint numbers are those of the player character's skeleton (0 to 101).
 *
 * Every call takes the whole list and replaces the last one (clips: of all clips; playing, turns, proportions: of that
 * character). Count 0 takes it away. A character's rows belong to the owner that set them last and leave with it.
 * Any thread. All or nothing.
 *
 * Order, each frame, on top of the game's finished pose: clips by `order` (rows of one order: as given), then turns by
 * code by `order`, then the bones a clip says keep their direction, then lengths (in the pose) and thickness (in the
 * pose's matrices).
 *
 * Capabilities reported by kiln.visuals: visuals.bone_layer (clips, playing, turns, drawn) and visuals.body_proportions
 * (proportions), and since 0.2.0-dev.33.42 visuals.body_preview (preview). Until one is available its calls return KILN_ERR_UNAVAILABLE.
 *
 * Append-only table: check header.size before calling members added after v1.
 */
#ifndef KILN_BONE_LAYER_H
#define KILN_BONE_LAYER_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_BONE_LAYER_SERVICE "kiln.internal.bone_layer" /* Kiln-internal: kiln/services DLLs & Kiln.Visuals only */
#define KILN_BONE_LAYER_VERSION 1u

/* A turn row's flags: which of the three it has, and whether they stand in the game's stead instead of adding to it. */
enum {
    KILN_BONE_TURN = 1u << 0,     /* `turn`, in the bone's own frame */
    KILN_BONE_PLACE = 1u << 1,    /* `offset`, added to the bone's place */
    KILN_BONE_SIZE = 1u << 2,     /* `scale`, times the bone's size */
    KILN_BONE_REPLACES = 1u << 3, /* the three above replace the game's (and the clips') */
};

/* KilnBoneStatus.flags */
enum {
    KILN_BONE_STATUS_LAYER = 1u << 0,       /* visuals.bone_layer is available */
    KILN_BONE_STATUS_PROPORTIONS = 1u << 1, /* visuals.body_proportions is available */
    KILN_BONE_STATUS_TAPPED = 1u << 2,      /* the pose tap is in */
    KILN_BONE_STATUS_HOOKED = 1u << 3,      /* the matrices hook is in */
    KILN_BONE_STATUS_FAULTED = 1u << 4,     /* a read or write in the game faulted: nothing is drawn any more */
    KILN_BONE_STATUS_PREVIEW = 1u << 5,     /* visuals.body_preview is available (since 1.0) */
};

/* One .kbclip file's bytes (tools/modelcook/cook/clips.py; read by native/services/visuals/bone_clip_core.h). */
typedef struct KilnBoneClipFile {
    uint32_t clip; /* FNV-1a 32 of "mod:clip" */
    uint32_t set;  /* its bone set's number, 0: the player's bones only */
    const uint8_t* bytes;
    uint64_t size;
    KilnStr name; /* "mod:clip", for the log; may be empty; read during the call only */
} KilnBoneClipFile;

/* One clip a character plays. Times are milliseconds of this PC's steady clock (std::chrono::steady_clock: the performance
 * counter; not GetTickCount64, which runs apart from it). */
typedef struct KilnBoneClipRow {
    uint32_t clip;
    int32_t order;
    float weight;   /* 0 to 1 */
    float speed;
    float place;    /* 0 to 1: held there. NaN: it runs from start_ms */
    float fade_in;  /* seconds */
    float fade_out; /* seconds */
    uint32_t reserved;
    int64_t start_ms;
    int64_t end_ms; /* when it began to end, 0: it plays */
} KilnBoneClipRow;

typedef struct KilnBoneTurnRow {
    uint32_t set; /* 0: the player's bones. Rows of a mod's own set are not this service's and are left out */
    uint16_t joint;
    uint16_t flags; /* KILN_BONE_TURN.. */
    int32_t order;
    float weight;    /* 0 to 1 */
    float turn[4];   /* x, y, z, w */
    float offset[3]; /* metres */
    float scale[3];
} KilnBoneTurnRow;

/* One bone that isn't the game's size. Length scales where the bone's children sit (along the bone); thickness scales
 * the bone's own two other axes and its children's places across the bone. */
typedef struct KilnBoneSizeRow {
    uint16_t joint; /* 1 to 101 */
    uint16_t reserved;
    float length;    /* over 0, up to 1000; 1: the game's */
    float thickness; /* over 0, up to 1000; 1: the game's */
} KilnBoneSizeRow;

/* Where a bone was drawn last. */
typedef struct KilnBoneDrawn {
    double world[3];         /* metres, in the client's world */
    float rotation[4];       /* in the world, x, y, z, w */
    float local_position[3]; /* relative to its parent */
    float local_rotation[4];
    float local_scale[3];
} KilnBoneDrawn;

typedef struct KilnBoneStatus {
    uint32_t size;  /* set to sizeof(KilnBoneStatus) before calling */
    uint32_t flags; /* KILN_BONE_STATUS_* */
    uint32_t characters; /* characters with any row */
    uint32_t clips;      /* clips read */
    uint64_t poses;      /* poses changed since the process started */
    uint64_t matrices;   /* matrix lists changed since the process started */
} KilnBoneStatus;

typedef struct KilnBoneLayerApi {
    KilnServiceHeader header; /* { sizeof(KilnBoneLayerApi), KILN_BONE_LAYER_VERSION } */
    /* The clips of all loaded mods. A file that isn't a clip Kiln can read is left out and named in the log; the call
     * still succeeds. KILN_ERR_INVALID_ARGUMENT: files NULL with count > 0, row_size smaller than the row, or clip 0. */
    KilnResult (KILN_CALL* clips)(KilnOwner owner, const KilnBoneClipFile* files, uint32_t count, uint32_t row_size);
    /* The clips one character plays. A row whose clip isn't known does nothing until it is. */
    KilnResult (KILN_CALL* playing)(KilnOwner owner, uint32_t entity, const KilnBoneClipRow* rows, uint32_t count,
                                    uint32_t row_size);
    /* The bones turned by code on one character. KILN_ERR_INVALID_ARGUMENT: a number that is none or over 1000 either way. */
    KilnResult (KILN_CALL* turns)(KilnOwner owner, uint32_t entity, const KilnBoneTurnRow* rows, uint32_t count,
                                  uint32_t row_size);
    /* One bone as it was drawn last. KILN_ERR_NOT_FOUND: not drawn (yet): asking keeps the character watched for two
     * seconds, so ask again. */
    KilnResult (KILN_CALL* drawn)(uint32_t entity, uint32_t joint, KilnBoneDrawn* out);
    /* Every bone of one character that isn't the game's size. */
    KilnResult (KILN_CALL* proportions)(KilnOwner owner, uint32_t entity, const KilnBoneSizeRow* rows, uint32_t count,
                                        uint32_t row_size);
    KilnResult (KILN_CALL* status)(KilnBoneStatus* out);
    /* Since 1.0. Client-side local outline only. Copy a watched player's complete render pose.
     * matrices has room for capacity 4x4 matrices. Returns the number copied, zero while waiting.
     * With matrices NULL, stop that watch. Other bone readers are independent. */
    uint32_t (KILN_CALL* silhouette)(uint32_t entity, double* position, float* rotation, float* scale,
                                     float* matrices, uint32_t capacity);
    /* Since 0.2.0-dev.33.42. The shape of the figure in the game's own character preview: the barber's, the character creator's and the
     * inventory's, which are one preview at a time. height: the whole figure's size about its feet, over 0, up to 1000. rows:
     * as for proportions. The last call wins and leaves with its owner; height 1 and count 0 take the shape away, and with
     * it everything Kiln has in that preview. Kiln's own previews are not touched. Needs no world: it works in the main menu. */
    KilnResult (KILN_CALL* preview)(KilnOwner owner, float height, const KilnBoneSizeRow* rows, uint32_t count,
                                    uint32_t row_size);
} KilnBoneLayerApi;

#ifdef __cplusplus
}
static_assert(sizeof(KilnBoneClipFile) == 40 && offsetof(KilnBoneClipFile, bytes) == 8 && offsetof(KilnBoneClipFile, name) == 24,
              "KilnBoneClipFile layout (x64)");
static_assert(sizeof(KilnBoneClipRow) == 48 && offsetof(KilnBoneClipRow, place) == 16 && offsetof(KilnBoneClipRow, start_ms) == 32,
              "KilnBoneClipRow layout (x64)");
static_assert(sizeof(KilnBoneTurnRow) == 56 && offsetof(KilnBoneTurnRow, turn) == 16 && offsetof(KilnBoneTurnRow, scale) == 44,
              "KilnBoneTurnRow layout (x64)");
static_assert(sizeof(KilnBoneSizeRow) == 12 && offsetof(KilnBoneSizeRow, length) == 4, "KilnBoneSizeRow layout (x64)");
static_assert(sizeof(KilnBoneDrawn) == 80 && offsetof(KilnBoneDrawn, rotation) == 24 && offsetof(KilnBoneDrawn, local_scale) == 68,
              "KilnBoneDrawn layout (x64)");
static_assert(sizeof(KilnBoneStatus) == 32 && offsetof(KilnBoneStatus, poses) == 16, "KilnBoneStatus layout (x64)");
static_assert(offsetof(KilnBoneLayerApi, clips) == 8 && offsetof(KilnBoneLayerApi, status) == 48 && offsetof(KilnBoneLayerApi, silhouette) == 56 &&
                  offsetof(KilnBoneLayerApi, preview) == 64 && sizeof(KilnBoneLayerApi) == 72,
              "KilnBoneLayerApi v1 layout (x64)");
#else
_Static_assert(sizeof(KilnBoneClipRow) == 48 && sizeof(KilnBoneTurnRow) == 56 && sizeof(KilnBoneDrawn) == 80,
               "kiln bone layer row layout (x64)");
_Static_assert(offsetof(KilnBoneLayerApi, clips) == 8 && offsetof(KilnBoneLayerApi, silhouette) == 56 &&
                   offsetof(KilnBoneLayerApi, preview) == 64 && sizeof(KilnBoneLayerApi) == 72, "KilnBoneLayerApi v1 layout (x64)");
#endif
#endif /* KILN_BONE_LAYER_H */

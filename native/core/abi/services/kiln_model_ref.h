/* SPDX-License-Identifier: MIT
 * kiln.internal.model_ref v1 (since 0.2.0-dev.33.3, api-geometry): the shared, typed reference to a game model and its private
 * resolver (a Kiln-internal table: published and resolved only through the KilnApi of kiln/services DLLs of the same build).
 * Registered by the kiln.visuals plugin (native/services/visuals/model_ref.cpp). An internal service: Kiln's own services
 * (kiln.build's prop extents, kiln.visuals' creature attachments, kiln.vfx's model particles, kiln.ui's previews and
 * model surfaces) resolve a reference here to an immutable descriptor copy. Mods use the managed Kiln.GameModelRef.
 *
 * Words:
 *  - A *portable* reference names a model by a stable Kiln key, never by memory: an item (its ItemId, the FNV-1a-32 of
 *    the item GUID, selecting its icon model), a template by
 *    its name (a prop key: "Prop_Lantern_01"), or a template by GUID (Kiln-internal; the managed surface has the key).
 *    It may be stored, serialized and sent between peers: each peer resolves it against its own copy of the same build.
 *  - A *live* reference is borrowed from one live visual entity: its id, its verified nonzero incarnation serial
 *    (kiln.world's KilnObjectRef / world.entity_incarnation) and the world session it was captured in. Only a Kiln
 *    service creates one (kiln.visuals' creature attachments); it resolves to the entity's template model while that
 *    exact incarnation lives in that session, and to KILN_MODEL_REASON_STALE afterwards. Never send one to a peer.
 *  - A descriptor is a copy: template and model GUIDs, the model's local bounding box (keen::RenderModel.boundingBox:
 *    model-space metres, +Y up, the model's own origin; exact bounds of all vertices as the game's cooker wrote them),
 *    its mesh, LOD and material counts and the resolver generation it was made in. No pointer, offset, hash of a
 *    game layout or renderer handle is ever part of it.
 *
 * Sources: the model GUID comes from kiln.gamedata (TEMPLATES "ModelResource.model", ITEMS "iconModel"); the box and counts
 * from the game's own resident cooked keen::RenderModel resource (kiln.assets resource_data, kiln.types layout, checked
 * against the resource's size). A process without that resource (the dedicated server: its data has no RenderModel,
 * docs/re/resources.md) answers the GUIDs and KILN_MODEL_REASON_NO_MODEL_DATA, never a guessed box. Nothing here needs
 * a graphics device, a renderer or a client world.
 *
 * Thread: resolve on the tick thread of the world kiln.content serves (kiln.gamedata's rule). LIVE requires
 * the server tick. Status and generation can be read on any thread. KILN_ERR_WRONG_THREAD otherwise.
 * Results of resolve: KILN_OK (*out filled; check flags and reason for the parts that are known), KILN_ERR_INVALID_ARGUMENT
 * (null, short record, unknown kind, empty key, a live reference without serial or of a client world),
 * KILN_ERR_NOT_FOUND (no such item or template), KILN_ERR_UNAVAILABLE (kiln.gamedata is not loaded or not ready:
 * reason says which), KILN_ERR_WRONG_THREAD.
 * A stale live reference is KILN_ERR_NOT_FOUND with out->reason KILN_MODEL_REASON_STALE.
 *
 * Append-only table: check header.size before calling members added after v1.
 */
#ifndef KILN_MODEL_REF_H
#define KILN_MODEL_REF_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_MODEL_REF_SERVICE "kiln.internal.model_ref" /* Kiln-internal: kiln/services DLLs only */
#define KILN_MODEL_REF_VERSION 1u

/* KilnModelRef.kind (numeric values are stable; the managed GameModelRefKind mirrors 0..3 and 5) */
enum {
    KILN_MODEL_REF_NONE = 0,
    KILN_MODEL_REF_ITEM = 1,     /* item_id: the item's iconModel */
    KILN_MODEL_REF_PROP = 2,     /* key: a template name ("prop key"), exact */
    KILN_MODEL_REF_LIVE = 3,     /* entity + serial + session: one live visual incarnation (borrowed) */
    KILN_MODEL_REF_TEMPLATE = 4, /* template_guid: a template by GUID (Kiln-internal) */
    KILN_MODEL_REF_MODEL = 5,    /* template_guid: a model by its GUID (GameModelRef.Model, 0.2.0-dev.33.28) */
};

typedef struct KilnModelRef {
    uint32_t size;             /* sizeof(KilnModelRef) = 184 */
    uint32_t kind;             /* KILN_MODEL_REF_* */
    uint32_t item_id;          /* ITEM */
    uint32_t entity;           /* LIVE: the visual entity */
    uint64_t serial;           /* LIVE: its incarnation serial (nonzero) */
    uint64_t session;          /* LIVE: kiln.world game_world_session of `world_kind` when captured */
    uint32_t world_kind;       /* LIVE: KILN_WORLD_SERVER (0); v1 refuses KILN_WORLD_CLIENT (2) (no client ledger) */
    uint32_t reserved;         /* 0 */
    uint8_t template_guid[16]; /* TEMPLATE: the template; MODEL: the model (game byte order) */
    char key[128];             /* PROP: the template's name, UTF-8, NUL-terminated */
} KilnModelRef;

/* KilnModelDescriptor.flags */
enum {
    KILN_MODEL_HAS_TEMPLATE = 0x01u,  /* template_guid names the template (PROP, TEMPLATE, LIVE) */
    KILN_MODEL_HAS_MODEL = 0x02u,     /* model_guid names a keen::RenderModel */
    KILN_MODEL_NO_MODEL = 0x04u,      /* known: the item or template names no model (its reference is empty) */
    KILN_MODEL_NO_RESOURCE = 0x08u,   /* known: the template has no ModelResource component (its look, if any, comes
                                         from children, VFX or a dynamic model, not from this route) */
    KILN_MODEL_HAS_BOUNDS = 0x10u,    /* local_min / local_max are the model's box */
    KILN_MODEL_HAS_GEOMETRY = 0x20u,  /* known: LOD 0 has at least one mesh with indices (renderable geometry) */
    KILN_MODEL_EMPTY = 0x40u,         /* known: the model has no renderable LOD 0 mesh */
    KILN_MODEL_SKINNED = 0x80u,       /* the model has a skeleton (keen::RenderModel.hierarchy is set) */
    KILN_MODEL_LIVE = 0x100u,         /* resolved through a live reference whose incarnation was verified now */
};

/* KilnModelDescriptor.source */
enum {
    KILN_MODEL_SOURCE_NONE = 0,     /* no model data was read */
    KILN_MODEL_SOURCE_RESOURCE = 1, /* the game's resident cooked keen::RenderModel of this build (or a Kiln override) */
};

/* KilnModelDescriptor.reason: why a part is unknown (0 when everything asked for is known) */
enum {
    KILN_MODEL_REASON_NONE = 0,
    KILN_MODEL_REASON_NO_MODEL_DATA = 1,  /* this process has no RenderModel resources (a dedicated server) */
    KILN_MODEL_REASON_LAYOUT = 2,         /* kiln.types lacks the RenderModel layout Kiln reads, or the bytes disagree */
    KILN_MODEL_REASON_NOT_READY = 3,      /* kiln.gamedata / kiln.assets / kiln.types not loaded or not ready yet */
    KILN_MODEL_REASON_STALE = 4,          /* a live reference whose incarnation or session ended */
    KILN_MODEL_REASON_NOT_FOUND = 5,      /* no such item or template */
    KILN_MODEL_REASON_MODEL_MISSING = 6,  /* the reference names a model GUID that is no resident RenderModel here */
};

typedef struct KilnModelDescriptor {
    uint32_t size;             /* sizeof(KilnModelDescriptor) = 96 */
    uint32_t flags;            /* KILN_MODEL_* */
    uint32_t source;           /* KILN_MODEL_SOURCE_* */
    uint32_t reason;           /* KILN_MODEL_REASON_* */
    uint64_t generation;       /* the resolver generation this copy belongs to (see generation()) */
    uint8_t template_guid[16]; /* HAS_TEMPLATE */
    uint8_t model_guid[16];    /* HAS_MODEL */
    float local_min[3];        /* HAS_BOUNDS: model space, metres */
    float local_max[3];
    uint32_t mesh_count;       /* LOD 0 meshes (HAS_GEOMETRY or EMPTY) */
    uint32_t lod_count;
    uint32_t material_count;
    uint32_t item_id;          /* ITEM: the item */
} KilnModelDescriptor;

typedef struct KilnModelRefStatus {
    uint32_t size;          /* sizeof(KilnModelRefStatus) = 184 */
    uint32_t model_data;    /* 1: this process has resident RenderModel resources; 0: none (dedicated server) or unknown */
    uint32_t layout_ok;     /* 1: kiln.types gave the RenderModel layout */
    uint32_t cached;        /* descriptors in the cache */
    uint64_t generation;
    uint64_t resolves, hits;
    char detail[144];
} KilnModelRefStatus;

typedef struct KilnModelRefApi {
    KilnServiceHeader header; /* { sizeof(KilnModelRefApi), KILN_MODEL_REF_VERSION } */
    KilnResult(KILN_CALL* resolve)(const KilnModelRef* ref, KilnModelDescriptor* out);
    /* Any thread. Changes with observed world sessions, content applications and changes to a previously
     * resolved descriptor. Always resolve again before use. An in-place change to a served resource may be
     * observed only by resolve(), and live references must always recheck their incarnation. */
    uint64_t(KILN_CALL* generation)(void);
    KilnResult(KILN_CALL* status)(KilnModelRefStatus* out);
    /* Since 0.2.0-dev.33.35. Any thread. The facts of a cooked keen::RenderModel's own bytes, for a model the game has not
     * loaded yet (a mod's cooked file at start): flags (HAS_MODEL, HAS_BOUNDS, HAS_GEOMETRY or EMPTY, SKINNED), box and
     * counts, read with this build's layout as resolve reads a loaded one. No GUID and no generation (they are not in the
     * bytes). KILN_ERR_UNAVAILABLE: kiln.types has no layout (yet); reason says which. */
    KilnResult(KILN_CALL* describe)(const void* bytes, size_t len, KilnModelDescriptor* out);
} KilnModelRefApi;

#ifdef __cplusplus
}
static_assert(sizeof(KilnModelRef) == 184 && offsetof(KilnModelRef, template_guid) == 40 &&
                  offsetof(KilnModelRef, key) == 56,
              "KilnModelRef layout (x64)");
static_assert(sizeof(KilnModelDescriptor) == 96 && offsetof(KilnModelDescriptor, template_guid) == 24 &&
                  offsetof(KilnModelDescriptor, local_min) == 56 && offsetof(KilnModelDescriptor, item_id) == 92,
              "KilnModelDescriptor layout (x64)");
static_assert(sizeof(KilnModelRefStatus) == 184, "KilnModelRefStatus layout (x64)");
static_assert(offsetof(KilnModelRefApi, resolve) == 8 && offsetof(KilnModelRefApi, describe) == 32 &&
                  sizeof(KilnModelRefApi) == 40,
              "KilnModelRefApi v1 (x64)");
#else
_Static_assert(sizeof(KilnModelRef) == 184 && offsetof(KilnModelRef, key) == 56, "KilnModelRef layout (x64)");
_Static_assert(sizeof(KilnModelDescriptor) == 96 && offsetof(KilnModelDescriptor, local_min) == 56,
               "KilnModelDescriptor layout (x64)");
_Static_assert(sizeof(KilnModelRefApi) == 40, "KilnModelRefApi v1 (x64)");
#endif
#endif /* KILN_MODEL_REF_H */

/* SPDX-License-Identifier: MIT
 * kiln.world.relevance v1 (since 0.2.0-dev.33.37): per-template horizontal replication visibility range in metres on the server
 * world, published by kiln-world.dll next to kiln.world. Server world only: a dedicated server, or the server world of
 * a game client that hosts; works with older and unmodified game clients without changing the wire format.
 *
 * A mod sets a template's visibility range in metres (via creatures.visibilityRange in the registry or
 * CreatureBlock.VisibilityRange). 0 or unset leaves the template on the game's own rule (100 m normal, 200 m with
 * farCulling, infinite with alwaysRelevant). Kiln imposes no upper limit of its own; large numbers warn once per
 * owner and run as asked (see docs/kiln/modding/limits.md).
 *
 * Hooks (world/ObserverList after, world/RelevanceScalar before+after, world/RelevanceAvx2 before+after) are installed
 * lazily on the first non-zero range; a process where no mod sets a custom visibility range installs no hook and pays
 * zero cost. When installed, both scalar and AVX2 paths recompute only RelMasks.cur_main_inv (never prediction),
 * scaling by each player's adaptive send_state.factor, honouring each player's second streaming point (hot point),
 * keeping +-2 m enter/leave hysteresis, preserving alwaysRelevant templates, isolating hosted worlds to the server
 * storage, and purging destroyed/reused entity IDs before every relevance pass. A failed hook or SEH fault switches
 * only world.relevance_range off with a clear capability reason.
 *
 * Layer precedence per template GUID:
 *   1. Registry layer (set_registry): >= 0 overrides all direct/block layers (0 explicitly restores the game's rule);
 *      < 0 clears the registry layer so the newest direct/block layer or the game's rule applies.
 *   2. Direct/block owner layers (set_template): newest owner wins; 0 removes that owner's layer; retiring an owner
 *      drops every layer of that owner.
 *
 * Threads: set_template, clear_owner, set_registry and get_entity on the server tick thread (KILN_ERR_WRONG_THREAD
 * elsewhere); available, get_template and status on any thread. */
#ifndef KILN_WORLD_RELEVANCE_H
#define KILN_WORLD_RELEVANCE_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_WORLD_RELEVANCE_SERVICE "kiln.world.relevance"
#define KILN_WORLD_RELEVANCE_VERSION 1u

/* Source of a live entity's effective visibility range (KilnWorldRelevanceEntityInfo.source). */
enum {
    KILN_RELEVANCE_SOURCE_NORMAL = 0,          /* game default: 100 m */
    KILN_RELEVANCE_SOURCE_FAR_CULLING = 1,     /* TemplateInfo.farCulling: 200 m */
    KILN_RELEVANCE_SOURCE_ALWAYS_RELEVANT = 2, /* TemplateInfo.alwaysRelevant: infinite (+Inf) */
    KILN_RELEVANCE_SOURCE_CUSTOM = 3,          /* custom visibilityRange in metres */
};

typedef struct KilnWorldRelevanceTemplateInfo {
    uint32_t size;             /* set by caller: sizeof(KilnWorldRelevanceTemplateInfo) */
    uint32_t has_registry;     /* 1 when a registry layer is active on this template */
    float range_meters;        /* effective custom range in metres (> 0), or 0 for the game's own rule */
    float registry_meters;     /* registry layer value (>= 0) when has_registry == 1, else 0 */
    uint32_t owner_layers;     /* number of direct/block owner layers on this template */
    float owner_meters;        /* newest direct/block owner layer in metres (> 0) when owner_layers > 0, else 0 */
} KilnWorldRelevanceTemplateInfo; /* 24 bytes */

typedef struct KilnWorldRelevanceEntityInfo {
    uint32_t size;             /* set by caller: sizeof(KilnWorldRelevanceEntityInfo) */
    uint32_t source;           /* KILN_RELEVANCE_SOURCE_* */
    float effective_meters;    /* effective horizontal range in metres (100, 200, custom, or +Inf) */
    float custom_meters;       /* configured custom visibilityRange (> 0), or 0 when unset */
    uint32_t has_template;     /* 1 when the entity has a TemplateInfo */
    uint32_t hooked;           /* 1 when the relevance hooks are installed */
    uint8_t template_guid[16]; /* TemplateInfo GUID (game byte order), zero when !has_template */
    uint64_t reserved;         /* 0 */
} KilnWorldRelevanceEntityInfo; /* 48 bytes */

typedef struct KilnWorldRelevanceStatus {
    uint32_t size;             /* set by caller: sizeof(KilnWorldRelevanceStatus) */
    uint32_t available;        /* 1 when world.relevance_range resolved and has not faulted */
    uint32_t hooked;           /* 1 when the 3 hooks are installed */
    uint32_t faulted;          /* 1 when a hook failed to install or faulted at run time */
    uint32_t active_templates; /* templates with an effective custom range > 0 */
    uint32_t active_entities;  /* live server entities matched in the last observer pass */
    uint64_t scalar_hits;      /* entities adjusted on the scalar path */
    uint64_t avx2_hits;        /* entities adjusted on the AVX2 path */
    uint64_t observer_scans;   /* server observer passes that refreshed the entity snapshot */
    uint64_t faults;           /* SEH faults caught in the hooks */
    KilnStr detail;            /* static diagnostic text ("" when available and healthy) */
} KilnWorldRelevanceStatus;    /* 72 bytes */

typedef struct KilnWorldRelevanceApi {
    KilnServiceHeader header; /* { sizeof(KilnWorldRelevanceApi), KILN_WORLD_RELEVANCE_VERSION } */
    /* 1 when world.relevance_range resolved on this build and has not faulted. Any thread. */
    uint32_t(KILN_CALL* available)(void);
    /* Sets or clears an owner's direct/block visibility range for a template GUID (game byte order).
     * range_meters == 0 removes this owner's layer for guid; > 0 sets it and lazily installs hooks.
     * Negative, NaN or non-finite -> KILN_ERR_INVALID_ARGUMENT. Off tick thread -> KILN_ERR_WRONG_THREAD.
     * Unavailable or faulted -> KILN_ERR_UNAVAILABLE. */
    KilnResult(KILN_CALL* set_template)(KilnOwner owner, const uint8_t guid[16], float range_meters);
    /* Drops every direct/block template layer held by owner (safe on unload / hot reload). Tick thread. */
    KilnResult(KILN_CALL* clear_owner)(KilnOwner owner);
    /* Registry back-end setter for creatures.visibilityRange: range_meters < 0 clears the registry layer
     * (falling back to any direct/block layer or the game's rule); 0 restores the game's rule; > 0 sets
     * custom metres and lazily installs hooks. NaN/Inf -> KILN_ERR_INVALID_ARGUMENT. Tick thread. */
    KilnResult(KILN_CALL* set_registry)(const uint8_t guid[16], float range_meters, KilnOwner owner);
    /* Reads the current custom visibilityRange configuration for a template GUID. Any thread. */
    KilnResult(KILN_CALL* get_template)(const uint8_t guid[16], KilnWorldRelevanceTemplateInfo* out);
    /* Reads the live effective visibility range of an entity in the active server world.
     * KILN_ERR_NOT_FOUND when no live server world or entity is absent. Tick thread. */
    KilnResult(KILN_CALL* get_entity)(KilnEntity entity, KilnWorldRelevanceEntityInfo* out);
    /* Diagnostics snapshot. Any thread. */
    KilnResult(KILN_CALL* status)(KilnWorldRelevanceStatus* out);
} KilnWorldRelevanceApi;

#ifdef __cplusplus
}
static_assert(sizeof(KilnWorldRelevanceTemplateInfo) == 24 && sizeof(KilnWorldRelevanceEntityInfo) == 48 &&
                  sizeof(KilnWorldRelevanceStatus) == 72,
              "kiln.world.relevance records");
#endif
#endif /* KILN_WORLD_RELEVANCE_H */

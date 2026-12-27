/* SPDX-License-Identifier: MIT
 * kiln.internal.hit_shapes v1: internal native lookup from kiln.combat into kiln.creatures' custom hit-shape registry.
 * Published by kiln.creatures when it loads; consumed by kiln.combat in on_ready so incoming hits on child hit-shape
 * collider entities apply their per-shape damage factor and report shape name + factor on EntityHurtEvent,
 * EntityKnockbackEvent, and EntityDamagedEvent, and by kiln.content before it takes a creature's own combat colliders away.
 *
 * Thread safety: lookup_part is safe from any thread (including physics/combat worker threads inside
 * impact_hit_conclusion and applyHitToEntity, and the tick thread inside Pre). */
#ifndef KILN_HIT_SHAPES_INTERNAL_H
#define KILN_HIT_SHAPES_INTERNAL_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_HIT_SHAPES_INTERNAL_SERVICE "kiln.internal.hit_shapes"
#define KILN_HIT_SHAPES_INTERNAL_VERSION 1u

typedef struct KilnHitShapeHitInfo {
    uint32_t size;          /* set to sizeof(KilnHitShapeHitInfo) before calling */
    KilnEntity parent;      /* parent creature entity */
    float damage_factor;    /* finite >= 0 (1.0 default) */
    uint8_t found;          /* 1 if part_entity is a registered custom hit-shape entity, 0 otherwise */
    uint8_t reserved[3];
    char name[64];          /* NUL-terminated UTF-8 name, empty string if unnamed */
} KilnHitShapeHitInfo;

typedef struct KilnHitShapesInternalApi {
    KilnServiceHeader header;
    /* Any thread. Returns 1 and fills *out (setting out->found = 1) when `part_entity` is a registered hit-shape
     * child entity of a live creature; returns 0 (with out->found = 0) otherwise. */
    uint8_t(KILN_CALL* lookup_part)(KilnEntity part_entity, KilnHitShapeHitInfo* out);
    /* Any thread. Lock-free fast check: returns 1 if at least one creature currently has bound hit shapes, 0 otherwise. */
    uint8_t(KILN_CALL* any_active)(void);
    /* Any thread, after on_ready. 1 while the program that moves the shapes can run: kiln.world took it, and it waits for
     * a world or runs in one. 0: no shape will follow a body, so a creature has to keep its own colliders. */
    uint8_t(KILN_CALL* can_run)(void);
} KilnHitShapesInternalApi;

#ifdef __cplusplus
}
#include <cstddef>
static_assert(sizeof(KilnHitShapeHitInfo) == 80 && offsetof(KilnHitShapeHitInfo, damage_factor) == 8 &&
                  offsetof(KilnHitShapeHitInfo, found) == 12 && offsetof(KilnHitShapeHitInfo, name) == 16,
              "KilnHitShapeHitInfo layout");
#endif
#endif

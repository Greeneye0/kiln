/* SPDX-License-Identifier: MIT
 * kiln.internal.body_physics v1 (since 0.2.0-dev.33.18, char-1b2-body): per-entity body physics and camera factors
 * (colliders, step height, camera), separate from kiln.visuals' drawn-size row (KilnVisualsBodyShape).
 * Registered by the kiln.visuals plugin (native/services/visuals/body_physics.cpp). Kiln-internal: shared only by
 * Kiln services and Kiln.Visuals of the same build; mods use the managed CharacterBody / BodyShape API.
 *
 * Scopes:
 *  - KILN_BODY_PHYSICS_SERVER (0): authoritative server-world rows (AppearanceRuntime). Drives server Jolt collider
 *    scaling (body/ShapeBuilder, never writing CurrentTransform.scale so vanilla players stay untouched) and server
 *    MovementColliderConfig scaling (rules/ResolveActorCollider: width/height by colliders, step heights by step).
 *  - KILN_BODY_PHYSICS_CLIENT (1): local client-world rows (BodyShapeSync from kiln:bodies or host local mirror).
 *    Drives client-prediction MovementColliderConfig scaling (rules/ResolveActorCollider) and the local player's 3C
 *    camera profile scaling (body/CameraEvaluateProfile: pivot world Y, local offset XYZ, boom distance by camera).
 *    Client rows never touch server Jolt colliders.
 *
 * Rows whose factors are all 1 remove that entity from the caller's map in that scope. KILN_BODY_PHYSICS_REPLACE drops
 * every row the caller set in that scope before applying the batch (count 0 with it clears the caller in that scope).
 * clear_owner and owner retirement drop the owner's rows in both scopes. Any thread. All or nothing.
 *
 * Capabilities reported by kiln.visuals:
 *  - visuals.body_colliders (server & client, idle on joined clients)
 *  - visuals.body_step (server & client)
 *  - visuals.body_camera (client only; WRONG_SIDE on dedicated servers)
 *
 * Append-only table: check header.size before calling members added after v1.
 */
#ifndef KILN_BODY_PHYSICS_H
#define KILN_BODY_PHYSICS_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_BODY_PHYSICS_SERVICE "kiln.internal.body_physics" /* Kiln-internal: kiln/services DLLs & Kiln.Visuals only */
#define KILN_BODY_PHYSICS_VERSION 1u

/* set_shapes flags */
enum {
    KILN_BODY_PHYSICS_REPLACE = 1u << 0, /* drop this owner's previous rows in `scope` before applying `rows` */
};

/* set_shapes scope */
enum {
    KILN_BODY_PHYSICS_SERVER = 0u, /* server-world colliders and movement collider config */
    KILN_BODY_PHYSICS_CLIENT = 1u, /* client-world prediction movement collider config and local camera */
};

/* Per-entity physics and camera factors. Every factor must be finite and > 0; 1 = the game's own value. */
typedef struct KilnBodyPhysicsShape {
    KilnEntity entity; /* non-zero entity id */
    float colliders;   /* server Jolt collider scale & MovementColliderConfig width/height */
    float step;        /* MovementColliderConfig maxStepHeightVoxels & maxStepHeightProps */
    float camera;      /* local client 3C camera pivot Y, local offset XYZ & boom distance */
} KilnBodyPhysicsShape;

typedef struct KilnBodyPhysicsApi {
    KilnServiceHeader header; /* { sizeof(KilnBodyPhysicsApi), KILN_BODY_PHYSICS_VERSION } */
    /* Sets this owner's body physics rows for `scope` (KILN_BODY_PHYSICS_SERVER or KILN_BODY_PHYSICS_CLIENT).
     * All or nothing. KILN_ERR_INVALID_ARGUMENT: unknown scope, unknown flags, rows NULL with count > 0, row_size
     * smaller than sizeof(KilnBodyPhysicsShape), entity 0, non-finite or <= 0 factor, or more than 1024 active
     * entities in that scope across all owners. KILN_ERR_UNAVAILABLE before the service has started. */
    KilnResult (KILN_CALL* set_shapes)(KilnOwner owner, uint32_t scope, const KilnBodyPhysicsShape* rows,
                                       uint32_t count, uint32_t row_size, uint32_t flags);
    /* Removes every row owned by `owner` in both scopes. */
    KilnResult (KILN_CALL* clear_owner)(KilnOwner owner);
} KilnBodyPhysicsApi;

#ifdef __cplusplus
}
static_assert(sizeof(KilnBodyPhysicsShape) == 16 && offsetof(KilnBodyPhysicsShape, entity) == 0 &&
                  offsetof(KilnBodyPhysicsShape, colliders) == 4 && offsetof(KilnBodyPhysicsShape, step) == 8 &&
                  offsetof(KilnBodyPhysicsShape, camera) == 12,
              "KilnBodyPhysicsShape layout (x64)");
static_assert(offsetof(KilnBodyPhysicsApi, set_shapes) == 8 && offsetof(KilnBodyPhysicsApi, clear_owner) == 16 &&
                  sizeof(KilnBodyPhysicsApi) == 24,
              "KilnBodyPhysicsApi v1 layout (x64)");
#else
_Static_assert(sizeof(KilnBodyPhysicsShape) == 16 && offsetof(KilnBodyPhysicsShape, camera) == 12,
               "KilnBodyPhysicsShape layout (x64)");
_Static_assert(offsetof(KilnBodyPhysicsApi, set_shapes) == 8 && sizeof(KilnBodyPhysicsApi) == 24,
               "KilnBodyPhysicsApi v1 layout (x64)");
#endif
#endif /* KILN_BODY_PHYSICS_H */

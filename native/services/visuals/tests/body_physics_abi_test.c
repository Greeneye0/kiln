/* SPDX-License-Identifier: MIT
 * kiln.internal.body_physics v1 C11 ABI layout check (kiln_body_physics.h). */
#include <stddef.h>
#include <stdio.h>

#include "services/kiln_body_physics.h"

_Static_assert(KILN_BODY_PHYSICS_VERSION == 1u, "version");
_Static_assert(KILN_BODY_PHYSICS_REPLACE == 1u, "replace flag");
_Static_assert(KILN_BODY_PHYSICS_SERVER == 0u && KILN_BODY_PHYSICS_CLIENT == 1u, "scopes");
_Static_assert(sizeof(KilnBodyPhysicsShape) == 16, "shape size");
_Static_assert(offsetof(KilnBodyPhysicsShape, entity) == 0, "entity");
_Static_assert(offsetof(KilnBodyPhysicsShape, colliders) == 4, "colliders");
_Static_assert(offsetof(KilnBodyPhysicsShape, step) == 8, "step");
_Static_assert(offsetof(KilnBodyPhysicsShape, camera) == 12, "camera");
_Static_assert(sizeof(KilnBodyPhysicsApi) == 24, "table size");
_Static_assert(offsetof(KilnBodyPhysicsApi, set_shapes) == 8, "set_shapes");
_Static_assert(offsetof(KilnBodyPhysicsApi, clear_owner) == 16, "clear_owner");

int main(void) {
    printf("body-physics-abi: PASS (%s v%u, table %zu B, row %zu B)\n",
           KILN_BODY_PHYSICS_SERVICE, KILN_BODY_PHYSICS_VERSION,
           sizeof(KilnBodyPhysicsApi), sizeof(KilnBodyPhysicsShape));
    return 0;
}

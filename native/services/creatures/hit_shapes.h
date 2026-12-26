// SPDX-License-Identifier: MIT
// Joint-attached creature hit shapes runtime (native/services/creatures/hit_shapes.cpp).
#pragma once
#include "kiln_api.h"
#include "services/kiln_creatures.h"

namespace kcr {

void hit_shapes_resolve();
void hit_shapes_publish_internal(const KilnApi* api, KilnOwner owner);
void hit_shapes_init(const void* world_api);
void hit_shapes_pre();
void hit_shapes_release_owner(KilnOwner owner);
void hit_shapes_unload();

KilnResult KILN_CALL hit_shapes_bind_api(KilnOwner owner, KilnEntity parent, const KilnHitShapePartDesc* parts, uint32_t count);
KilnResult KILN_CALL hit_shapes_unbind_api(KilnEntity parent);
KilnResult KILN_CALL hit_shapes_set_enabled_api(KilnEntity parent, KilnStr name, uint8_t enabled, uint32_t* out_matched);
KilnResult KILN_CALL hit_shapes_get_api(KilnEntity parent, KilnHitShapePartState* out, uint32_t capacity, uint32_t* out_count);
KilnResult KILN_CALL hit_shapes_status_api(KilnHitShapesStatus* out);

}  // namespace kcr

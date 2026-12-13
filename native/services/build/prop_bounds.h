// SPDX-License-Identifier: MIT
// kiln.build prop extents (33.x, api-geometry): the table members prop_geometry and props_overlapping (props.cpp) and
// their kiln.caps rows. The pure geometry is prop_bounds_core.h.
#pragma once
#include "services/kiln_build.h"

namespace kb {

KilnResult prop_geometry(KilnEntity e, KilnBuildPropGeometry* out);
KilnResult props_overlapping(const KilnBuildOverlapQuery* q, KilnBuildPropGeometry* out, size_t capacity,
                             KilnBuildOverlapResult* result);
// build.prop_model_bounds, build.prop_collider_bounds, build.props_overlap: from props_scale_caps (on_ready, then every
// Pre until each is decided; cheap once decided).
void props_geometry_caps();

}  // namespace kb

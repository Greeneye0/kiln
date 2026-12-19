// SPDX-License-Identifier: MIT
// kiln.internal.body_physics (char-1b2-body): server colliders, server/client step height & movement collider config,
// and local client 3C camera scaling. Registered alongside kiln.visuals by kiln-visuals.dll.
#pragma once
#include "kiln_api.h"
#include "services/kiln_body_physics.h"
#include "services/kiln_caps.h"
#include "services/kiln_world.h"

namespace kbp {
void physics_init(const KilnApi* api, KilnOwner owner);
KilnResult physics_register(const KilnApi* api, KilnOwner owner);
void physics_ready(const KilnCapsApi* caps, const KilnWorldApi* world);
void physics_unload();
void physics_retire(KilnOwner owner);
}  // namespace kbp

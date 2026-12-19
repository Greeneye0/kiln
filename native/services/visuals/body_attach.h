// SPDX-License-Identifier: MIT
// kiln.visuals held items on an unevenly scaled body (body-width-attach): capability row visuals.body_attach.
#pragma once
#include "kiln_api.h"
#include "services/kiln_caps.h"
#include "services/kiln_world.h"

namespace kba {
void attach_init(const KilnApi* api, KilnOwner owner);                 // kiln_plugin_main
void attach_ready(const KilnCapsApi* caps, const KilnWorldApi* world);  // on_ready: the row, the client Pre, the scan
void attach_unload();                                                   // on_unload
}  // namespace kba

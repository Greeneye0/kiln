// SPDX-License-Identifier: MIT
// kiln.visuals body shapes (char-1b-body): a client's drawn body size per entity (KilnVisualsApi.body_shapes).
#pragma once
#include "kiln_api.h"
#include "services/kiln_caps.h"
#include "services/kiln_visuals.h"
#include "services/kiln_world.h"

namespace kbs {
void body_init(const KilnApi* api, KilnOwner owner);                 // kiln_plugin_main
void body_ready(const KilnCapsApi* caps, const KilnWorldApi* world);  // on_ready: rows, the client Pre, the label program
void body_unload();                                                   // on_unload
void body_retire(KilnOwner owner);                                    // owner retirement and clear_owner
KilnResult KILN_CALL body_shapes(KilnOwner owner, const KilnVisualsBodyShape* rows, uint32_t count, uint32_t row_size,
                                 uint32_t flags);
}  // namespace kbs

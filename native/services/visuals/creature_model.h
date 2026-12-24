// SPDX-License-Identifier: MIT
// The model a living creature is drawn with (creature_model.cpp): registered next to kiln.visuals by its plugin main.
#pragma once
#include "kiln_api.h"
#include "services/kiln_caps.h"
#include "services/kiln_visuals.h"

namespace kcm {
using CurrentEntity = bool (*)(const void* context, uint32_t* id, void* user);

void creatures_init(const KilnApi* api, KilnOwner owner, CurrentEntity current);  // kiln_plugin_main
void creatures_ready(const KilnCapsApi* caps);                                    // on_ready: what cannot change later
void creatures_update();                                                          // then, and when world.ecs_read changes
void creatures_retire(KilnOwner owner);                                           // a mod is stopping
void creatures_unload();                                                          // on_unload

KilnResult KILN_CALL creature_models(KilnOwner owner, const KilnVisualsCreatureModel* rows, uint32_t count,
                                     uint32_t row_size, uint32_t flags);
KilnResult KILN_CALL creature_model_state(uint32_t entity_id, KilnVisualsCreatureModelState* out);
KilnResult KILN_CALL model_guid(uint32_t item_id, KilnStr template_name, uint8_t out_guid[16]);
}  // namespace kcm

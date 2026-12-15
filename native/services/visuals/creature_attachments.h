// SPDX-License-Identifier: MIT
// Read-only enumeration and incarnation checks for existing creature attachments.
#pragma once
#include "kiln_api.h"
#include "services/kiln_caps.h"
#include "services/kiln_visuals.h"

namespace kav {
void attachments_init(const KilnApi* api, KilnOwner owner);  // kiln_plugin_main
void attachments_ready(const KilnCapsApi* caps);              // on_ready: report the enumeration row
void attachments_unload();                                    // on_unload
KilnResult KILN_CALL creature_attachments(KilnEntity creature, KilnVisualsAttachment* out, uint32_t capacity,
                                          KilnVisualsAttachmentList* result);
KilnResult KILN_CALL creature_drawables(KilnEntity creature, KilnVisualsAttachment* out, uint32_t capacity,
                                       KilnVisualsAttachmentList* result);
KilnResult KILN_CALL attachment_current(const KilnVisualsAttachment* row);
bool bind_draw_readers();
bool draw_ecs_ready();
uint64_t draw_world(uint32_t client);
bool draw_matches(uint32_t client, uint64_t world, const KilnVisualsAttachment& row);
}  // namespace kav

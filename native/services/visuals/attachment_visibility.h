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
KilnResult KILN_CALL attachment_check(const KilnVisualsAttachment* attachment, KilnVisualsAttachmentState* out);
}  // namespace kav

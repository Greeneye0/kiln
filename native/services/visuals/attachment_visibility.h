// SPDX-License-Identifier: MIT
// kiln.visuals' creature attachments (attachment_visibility.cpp): the table members creature_attachments and
// attachment_check, the tracked-write declaration of Hide under "kiln.visuals" and the rows visuals.creature_attachments
// and visuals.attachment_visibility.
#pragma once
#include "kiln_api.h"
#include "services/kiln_caps.h"
#include "services/kiln_visuals.h"

namespace kav {
void attachments_init(const KilnApi* api, KilnOwner owner);  // kiln_plugin_main
void attachments_ready(const KilnCapsApi* caps);              // on_ready: declare Hide, report both rows
void attachments_unload();                                    // on_unload
KilnResult KILN_CALL creature_attachments(KilnEntity creature, KilnVisualsAttachment* out, uint32_t capacity,
                                          KilnVisualsAttachmentList* result);
KilnResult KILN_CALL attachment_check(const KilnVisualsAttachment* attachment, KilnVisualsAttachmentState* out);
}  // namespace kav

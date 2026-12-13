// SPDX-License-Identifier: MIT
// kiln.internal.model_ref's plugin hooks (model_ref.cpp): registered next to kiln.visuals by its plugin main.
#pragma once
#include "kiln_api.h"
#include "services/kiln_caps.h"

namespace kmr {
KilnResult model_ref_register(const KilnApi* api, KilnOwner owner);  // kiln_plugin_main
void model_ref_report(const KilnCapsApi* caps);                       // on_ready: the row visuals.model_ref
void model_ref_unload();                                              // on_unload
}  // namespace kmr

// SPDX-License-Identifier: MIT
#pragma once
#include "kiln_api.h"
#include "services/kiln_caps.h"
#include "services/kiln_tools.h"
#include "services/kiln_ui_ammo.h"
const KilnUiAmmoApi* kiln_tools_ammo_api();
KilnResult KILN_CALL kiln_tools_define_family(KilnOwner owner,const KilnToolFamilyDef* definition,KilnHandle* out);
KilnResult KILN_CALL kiln_tools_remove_family(KilnOwner owner,KilnHandle handle);
KilnResult KILN_CALL kiln_tools_material_snapshot(KilnEntity actor,uint32_t tool,KilnToolMaterialSnapshot* out);
KilnResult KILN_CALL kiln_tools_presentation_status(KilnToolPresentationStatus* out);
// kiln.tools' hotbar_slot (since 0.2.0-dev.33.23): the held-item observer's selected bar slot (kiln_tools.h).
KilnResult KILN_CALL kiln_tools_hotbar_slot(uint32_t* out_slot);
// Private native test seam. A provider returns an owned scalar observation, never a game view. It is sampled
// once per selector/brush invocation. Production publishes it from client Post and validates session/generation.
using KilnToolHeldItemProvider=uint32_t(KILN_CALL*)();
void kiln_tools_presentation_set_held_provider(KilnToolHeldItemProvider provider);
// kiln.ui.ammo's pick trace (ammo_trace.h), on or off before install: tools.cpp reads its switch once at the start.
void kiln_tools_presentation_set_ammo_trace(bool on);
void kiln_tools_presentation_install(const KilnApi* api,KilnOwner parent,bool lifecycle);
void kiln_tools_presentation_uninstall();
// Per-player material observations for material_snapshot (material_runtime.inl, the end of hooks/presentation.cpp).
// world: the tools service's server-world Pre passes the server world, and 0 on a server world event (tick thread).
void kiln_tools_material_world(uintptr_t world);
// start/stop: the presentation adapter's install (after its child owner exists) and teardown. read: material_snapshot's
// body (out checked and cleared by the caller). report: the tools.material_snapshot row of report_caps.
void kiln_tools_material_client(bool stopping);
void kiln_tools_material_start(bool lifecycle);
void kiln_tools_material_stop();
KilnResult kiln_tools_material_read(KilnEntity actor,uint32_t tool,KilnToolMaterialSnapshot* out);
void kiln_tools_material_report(const KilnCapsApi* caps,KilnOwner owner,bool online,bool enabled,bool pres_qualified);

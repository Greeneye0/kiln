// SPDX-License-Identifier: MIT
// kiln.internal.model_ref's plugin hooks (model_ref.cpp): registered next to kiln.visuals by its plugin main.
#pragma once
#include "kiln_api.h"
#include "services/kiln_caps.h"
#include "services/kiln_model_ref.h"
#include "services/kiln_visuals.h"

namespace kmr {
KilnResult KILN_CALL model_bounds(uint32_t item_id, KilnStr template_name, KilnVisualsModelBox* out);
KilnResult model_ref_register(const KilnApi* api, KilnOwner owner);  // kiln_plugin_main
void model_ref_report(const KilnCapsApi* caps);                       // on_ready: the row visuals.model_ref
void model_ref_unload();                                              // on_unload
// The resolver for this plugin (creature_model.cpp): kiln.internal.model_ref's resolve.
KilnResult resolve(const KilnModelRef* ref, KilnModelDescriptor* out);
// The model a template names, without reading the model itself. KILN_ERR_NOT_FOUND: no such template, or it names none.
KilnResult template_own_model(const uint8_t template_guid[16], uint8_t out[16]);
// A resident model's skeleton (RenderModel.hierarchy; all zero: a rigid model). KILN_ERR_NOT_FOUND: no such model in
// this game. KILN_ERR_UNAVAILABLE: this process can't tell (no model data, or not ready).
KilnResult skeleton(const uint8_t model_guid[16], uint8_t out[16]);
// The world this thread steps the mods for: the server world's while this game has one, else the client world's (a
// player who joined a server: on_tick_thread() knows only server worlds, and keeps the last one's thread after it
// ended). KILN_WORLD_KINDS: another thread.
uint32_t mods_world(const KilnApi* api);
}  // namespace kmr

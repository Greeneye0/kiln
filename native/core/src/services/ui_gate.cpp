// SPDX-License-Identifier: MIT
// kiln.ui.values' client-owned kinds on the Gate (lane G15; DESIGN 2.6, owner decision 12), in kiln-core:
//  - localUi (schema/registry/localUi.json): the game's own UI as mods change it through kiln.ui.values and its siblings
//    (values, scales, tooltip lines, tints, chest buttons, slot and change observers; the Gem Forge's grid; Kiln's details
//    window). Views: live providers, whether the details window is open. Every provider a mod registers is recorded with
//    its owner when it registers (provider), the Gem Forge's grid when a mod sets it (gemForge); closeDetails is an
//    action for Kiln.Gate too, and so are a mod's Gem Forge sockets (gemForge) and the removal of its own live provider
//    through Kiln.Ui's Dispose (provider; v1-gate-local, ui_gate_actions.h);
//  - localMap (schema/registry/localMap.json): kiln.map's view of the game's world map, read on any thread.
// Both exist only in a game client's own Gate (kiln.ui.values is client only): nothing of them is sent or saved. The
// registration waits for the Gate's tables (an in-core service of its own, maybe initialised after this one) and is tried
// again at each provider until it took. No game memory here: ui_values*.cpp and ui_map.cpp touch it.
#include <atomic>
#include <mutex>
#include <string>

#include "../gate_schema.g.h"
#include "../log.h"
#include "client_gate.h"
#include "gate_host.h"
#include "service.h"
#include "ui_gate_actions.h"
#include "services/kiln_map.h"
#include "ui_values_internal.h"

namespace kiln::uivalues {
namespace {

namespace cg = kiln::clientgate;
namespace gs = kiln::gate::schema;

KilnOwner g_gate_owner = 0;
std::atomic<bool> g_tried_late{false};

KilnResult KILN_CALL ui_read(void*, uint32_t field, const KilnGateKey&, KilnContentValue* out) {
    switch (field) {
    case 0: *out = cg::vint(live_providers()); return KILN_OK;  // providers
    case 1: *out = cg::vbool(details_open()); return KILN_OK;   // detailsOpen
    default: return KILN_ERR_INVALID_ARGUMENT;
    }
}
KilnResult KILN_CALL map_read(void*, uint32_t field, const KilnGateKey&, KilnContentValue* out) {
    const KilnMapApi* m = map_table();
    KilnMapView v{};
    v.size = sizeof v;
    if (!m || !m->view || m->view(&v) != KILN_OK) return KILN_ERR_UNAVAILABLE;
    const bool open = (v.flags & KILN_MAP_VIEW_OPEN) != 0;
    switch (field) {
    case 0: *out = cg::vbool(open); return KILN_OK;                                       // open
    case 1: *out = cg::vflt(open ? v.zoom : 0.0); return KILN_OK;                         // zoom
    case 2: *out = cg::vflt(open && (v.flags & KILN_MAP_VIEW_CURSOR) ? v.cursor_x : 0.0); return KILN_OK;  // cursor.x
    case 3: *out = cg::vflt(open && (v.flags & KILN_MAP_VIEW_CURSOR) ? v.cursor_z : 0.0); return KILN_OK;  // cursor.z
    case 4: *out = cg::vint(open ? v.hud_screen : 0); return KILN_OK;                     // screen
    default: return KILN_ERR_INVALID_ARGUMENT;
    }
}

cg::Kind& ui_kind() {
    static cg::Kind k = [] {
        cg::Callbacks cb;
        cb.read = &ui_read;
        return cg::Kind(gs::kLocalUiRegistry, gs::kLocalUiFields, gs::kLocalUiFieldCount, gs::kLocalUiActions, gs::kLocalUiActionCount,
                        gs::kLocalUiKey, KILN_WORLD_CLIENT, gs::kLocalUiSide, cb, KILN_GATE_KIND_NO_SAVE | KILN_GATE_KIND_READ_ANY_THREAD);
    }();
    return k;
}
cg::Kind& map_kind() {
    static cg::Kind k = [] {
        cg::Callbacks cb;
        cb.read = &map_read;
        return cg::Kind(gs::kLocalMapRegistry, gs::kLocalMapFields, gs::kLocalMapFieldCount, nullptr, 0, gs::kLocalMapKey,
                        KILN_WORLD_CLIENT, gs::kLocalMapSide, cb, KILN_GATE_KIND_NO_SAVE | KILN_GATE_KIND_READ_ANY_THREAD);
    }();
    return k;
}

gateact::Service g_actions{&sockets_set, &sockets_effective, &remove_for_gate};  // v1-gate-local

void close_details(void*, kiln::gate::actions::Call& c) {
    const KilnResult rc = tooltip_close(c.w.owner);
    if (rc != KILN_OK) return c.refuse(rc == KILN_ERR_REVOKED ? "gate:revoked: the owner is gone" : "gate:unavailable: kiln.ui.values is off here");
    c.applied(cg::receipt("closed", true));
}

bool attach_now() {
    if (ui_kind().attached() && map_kind().attached()) return true;
    const KilnGateInternalApi* gate = kiln::gate::table_internal();
    if (!gate || !g_gate_owner) return false;  // the Gate's service has not started yet: tried again later
    const auto* acts = static_cast<const KilnGateActionsInternalApi*>(svc::find(KILN_GATE_ACTIONS_INTERNAL_SERVICE, KILN_GATE_ACTIONS_INTERNAL_VERSION));
    ui_kind().table().on(gs::kLocalUiActCloseDetails, &close_details, nullptr);
    ui_kind().table().on(gs::kLocalUiActGemForge, &gateact::gem_forge, &g_actions);
    ui_kind().table().on(gs::kLocalUiActProvider, &gateact::remove_provider, &g_actions);
    std::string a, b;
    const bool ok = ui_kind().attach(gate, acts, g_gate_owner, &a) && map_kind().attach(gate, nullptr, g_gate_owner, &b);
    if (ok) KLOG_I("ui.values: localUi and localMap are client-owned kinds of the Gate");
    else KLOG_W("ui.values: not on the Gate (%s%s%s)", a.c_str(), a.empty() || b.empty() ? "" : "; ", b.c_str());
    return ok;
}

}  // namespace

void gate_start(KilnOwner service) {
    g_gate_owner = service;
    attach_now();
}

void gate_noted(KilnOwner owner, uint32_t action, const char* source) {
    if (!ui_kind().attached() && !attach_now()) return;
    ui_kind().noted(owner, action, cg::world_key(), source ? source : "kiln.ui.values");
}

}  // namespace kiln::uivalues
